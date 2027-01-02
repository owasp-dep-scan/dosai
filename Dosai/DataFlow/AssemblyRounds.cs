using System.Reflection.Metadata;

namespace Depscan.DataFlow;

// The two parts of the IL pass that come back to a method: its summary, when a callee's summary
// changed, and its body, when a field it read became tainted.
public static partial class DataFlowAnalyzer
{
    private readonly record struct AnalyzedMethod(AnalyzedAssembly Assembly, MethodDefinitionHandle Handle);

    private static List<AnalyzedMethod> MethodsWithBodies(IEnumerable<AnalyzedAssembly> assemblies) =>
    [
        .. from assembly in assemblies
        from handle in assembly.Reader.MethodDefinitions
        where assembly.Analyzes(handle) &&
              assembly.Reader.GetMethodDefinition(handle).RelativeVirtualAddress != 0
        select new AnalyzedMethod(assembly, handle)
    ];

    /// <summary>
    ///     Every assembly's method summaries, before any body is analyzed: a caller analyzed before its
    ///     callee's assembly saw no summary for it, so a flow into another assembly depended on the order
    ///     the files were listed in. Assemblies come in the order of <see cref="CalleesFirst" />, and a
    ///     method is summarized again when a summary it asked for was added or changed.
    /// </summary>
    private static void CollectMethodSummaries(List<AnalyzedAssembly> assemblies, AssemblyDataFlowContext context,
        Dictionary<string, AssemblyMethodSummary> summaries, AssemblySummaryLookup lookup)
    {
        var methods = MethodsWithBodies(CalleesFirst(assemblies).Select(index => assemblies[index]));
        var queue = new RevisitQueue<string>("Assembly method summaries", RevisitLimit.MaxAssemblyWork);
        lookup.Asked = queue.Read;
        for (var index = 0; index < methods.Count; index++)
        {
            queue.Begin(index);
            Summarize(methods[index]);
            queue.End(context.TakeWork());
        }

        while (queue.TryBeginNext(out var index))
        {
            Summarize(methods[index]);
            queue.End(context.TakeWork());
        }

        lookup.Asked = null;
        if (queue.Diagnostic is { } diagnostic) context.RecordDiagnostic(diagnostic);

        void Summarize(AnalyzedMethod method)
        {
            if (GrownSummary(method, context, summaries, lookup) is { } symbol)
            {
                queue.Changed(AssemblySummaryLookup.QuestionFor(symbol));
            }
        }
    }

    /// <summary>Summarizes a method; its symbol when that changed what the summaries say of it, else null.</summary>
    private static string? GrownSummary(AnalyzedMethod target, AssemblyDataFlowContext context,
        Dictionary<string, AssemblyMethodSummary> summaries, AssemblySummaryLookup lookup)
    {
        var assembly = target.Assembly;
        try
        {
            var method = assembly.Reader.GetMethodDefinition(target.Handle);
            var summary = BuildAssemblyMethodSummary(assembly.PeReader, assembly.Reader, target.Handle, method,
                assembly.Path, assembly.SourceMap, context, lookup);
            // A summary is kept under its declaring assembly and its symbol (issue #128): every compiler
            // generates a `<>f__AnonymousType0`2.get_X` shape, so a symbol alone names one method in every
            // assembly of the tree. The lookup resolves the call's own assembly first.
            var key = $"{OwnAssemblyName(assembly.Reader)}\u001f{summary.Method}";
            if (!summaries.TryGetValue(key, out var existing))
            {
                lookup.Set(key, summary);
                return summary.Method;
            }

            return existing.Merge(summary) ? summary.Method : null;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidOperationException
            or ArgumentOutOfRangeException)
        {
            // The analysis of the body reports what is wrong with it.
            return null;
        }
    }

    /// <summary>
    ///     Analyzes every method body in assembly and metadata order, and again when a field it read became
    ///     tainted since. The nodes, edges and slices of a body de-duplicate by key.
    /// </summary>
    private static void AnalyzeBodies(List<AnalyzedAssembly> assemblies, AssemblyDataFlowContext context,
        AssemblySummaryLookup lookup)
    {
        var methods = new List<AnalyzedMethod>();
        var queue = context.FieldReaders;
        foreach (var assembly in assemblies)
        {
            PreseedAssemblyFieldTaints(assembly, context, lookup);
            foreach (var method in MethodsWithBodies([assembly]))
            {
                queue.Begin(methods.Count);
                methods.Add(method);
                AnalyzeMethodBody(method, context, lookup);
                queue.End(context.TakeWork());
            }
        }

        while (queue.TryBeginNext(out var index))
        {
            AnalyzeMethodBody(methods[index], context, lookup);
            queue.End(context.TakeWork());
        }

        if (queue.Diagnostic is { } diagnostic) context.RecordDiagnostic(diagnostic);
    }

    private static void AnalyzeMethodBody(AnalyzedMethod target, AssemblyDataFlowContext context,
        AssemblySummaryLookup summaries)
    {
        var (assembly, handle) = target;
        var method = assembly.Reader.GetMethodDefinition(handle);
        try
        {
            AnalyzeAssemblyMethod(assembly.PeReader, assembly.Reader, handle, method, assembly.Path, context,
                assembly.SourceMap, summaries);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidOperationException
                                       or ArgumentOutOfRangeException)
        {
            var name = DescribeMethod(assembly.Reader, handle, method);
            context.RecordDiagnostic($"Could not analyze IL body {name} in {assembly.Path}: {ex.Message}");
        }
    }
}
