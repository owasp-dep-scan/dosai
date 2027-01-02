using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Depscan.Assemblies;
using Depscan.CallGraphs;
using Depscan.Infrastructure;
using Depscan.Model;
using Depscan.Projects;
using Depscan.References;
using Depscan.Reports;

namespace Depscan.DataFlow;

public static partial class DataFlowAnalyzer
{
    private const int MaxSwitchTargets = 4096;

    private static readonly Dictionary<short, OpCode> SingleByteOpCodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.GetValue(null) is OpCode { Size: 1 })
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(opCode => unchecked((short)(ushort)opCode.Value));

    private static readonly Dictionary<short, OpCode> MultiByteOpCodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.GetValue(null) is OpCode { Size: 2 })
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(opCode => unchecked((short)(ushort)opCode.Value));

    private static int AnalyzeAssemblyDataFlows(string path, DataFlowPatternSet patterns, DataFlowResult result, bool includeBuildArtifacts, PackageUrlResolver? purlResolver = null)
    {
        var assemblyPaths = GetAssemblyFiles(path, includeBuildArtifacts, result.Diagnostics);
        if (assemblyPaths.Count == 0)
        {
            return 0;
        }

        // A built tree holds a copy of each referenced project's (and, in test and executable
        // outputs, each package's) assembly in the output of every project that references it.
        // Each distinct file is analyzed once, so a flow is reported once, not once per copy
        // (issue #83); the copies are classified with it and named in a diagnostic.
        var copies = AssemblyCopies.Collapse(path, assemblyPaths);
        if (copies.Diagnostic(path, "each flow through them is reported once") is { } copiesDiagnostic)
        {
            result.Diagnostics.Add(copiesDiagnostic);
        }

        using var context = new AssemblyDataFlowContext(result, patterns, path, purlResolver);
        context.TreatAsOneAssembly(copies);
        var summaries = new Dictionary<string, AssemblyMethodSummary>(StringComparer.Ordinal);
        // A call to a closed generic (`Cache<int>.Get<string>`) names the instantiated shape;
        // the summary is keyed by the open definition's symbol. The lookup opens both sides
        // when the exact key misses (issue #158).
        var summaryLookup = new AssemblySummaryLookup(summaries);

        // Each distinct file once (issue #83), and nothing taken from an earlier copy's pass: a
        // second copy used to act as an accidental second pass, seeing the summaries and field
        // taints the first had recorded. The pass now reaches those flows on purpose, and the
        // same flows in every analysis order: every assembly's summaries before any body, and
        // methods re-analyzed when a field they read gains taint after they read it.
        var assemblies = new List<AnalyzedAssembly>();
        try
        {
            var opened = new List<string>();
            foreach (var assemblyPath in copies.Distinct)
            {
                if (OpenAnalyzedAssembly(assemblyPath, result) is { } assembly)
                {
                    assemblies.Add(assembly);
                    context.AddAnalyzedDirectory(assemblyPath);
                    opened.Add(assemblyPath);
                }
            }

            // Controller actions and minimal-API handlers of an assembly-only input: their
            // parameters are request input, attributed to the route. The handler list needs the
            // whole set at once: an action may be declared by a base of another file (issue
            // #142's M2).
            context.ReadServedPackages(assemblies);
            var servedActions = new List<AssemblyEndpointAnalyzer.Handler>();
            foreach (var handler in AssemblyEndpointAnalyzer.Handlers(path, opened))
            {
                context.RegisterHandler(handler.AssemblyPath, handler);
                if (context.IsServedPackageAction(handler))
                {
                    servedActions.Add(handler);
                    result.EntryPoints.Add(handler.EntryPoint);
                }
            }

            // The forwarders of every analyzed assembly, before any summary or body: a call
            // whose parent type was forwarded meets the implementing assembly's summaries and
            // stored field taints (a facade swap put a forwarding copy beside the app).
            foreach (var assembly in assemblies)
            {
                summaryLookup.RegisterTypeForwarders(assembly.Reader);
            }

            var dependencyFlows = DependencyFlowScope.For(assemblyOnlyInput: includeBuildArtifacts);
            MarkReachedDependencyMethods(assemblies, context, result, servedActions, dependencyFlows);
            context.RecordCalledMethods(assemblies);
            CollectMethodSummaries(assemblies, context, summaries, summaryLookup);
            AnalyzeBodies(assemblies, context, summaryLookup);
        }
        finally
        {
            foreach (var assembly in assemblies)
            {
                assembly.Dispose();
            }
        }

        foreach (var summary in summaries.Values.Where(summary => summary.ReturnParameterIndexes.Any(index => index >= 0) || summary.SinkParameterIndexes.Any(index => index >= 0)))
        {
            if (result.MethodSummaries.Any(existing => string.Equals(existing.Method, summary.Method, StringComparison.Ordinal)))
            {
                continue;
            }

            var identityParts = ParseAssemblyMethodSymbol(summary.Method);
            result.MethodSummaries.Add(new DataFlowMethodSummary
            {
                Method = summary.Method,
                // The receiver index is internal to the IL pass: the published indexes stay parameter positions.
                ReturnParameterIndexes = [.. summary.ReturnParameterIndexes.Where(index => index >= 0)],
                SinkParameterIndexes = [.. summary.SinkParameterIndexes.Where(index => index >= 0)],
                SinkCategories = [.. summary.SinkCategories],
                SummaryKind = "AssemblyIL",
                EvidenceKind = AnalysisEvidenceKind.AssemblyIlSummary,
                Identity = MethodIdentityFactory.FromParts(summary.Method, null, summary.Method, summary.Method, null, null, identityParts.Namespace, identityParts.ClassName, identityParts.MethodName, 0, null, AnalysisEvidenceKind.AssemblyIlSummary),
                Evidence =
                [
                    new AnalysisEvidence
                    {
                        Kind = AnalysisEvidenceKind.AssemblyIlSummary,
                        Source = "assembly-il",
                        Description = "Method summary inferred from assembly IL body."
                    }
                ]
            });
        }

        return assemblies.Count;
    }

    private static AssemblyMethodSymbolParts ParseAssemblyMethodSymbol(string methodSymbol)
    {
        var parameterStart = methodSymbol.IndexOf('(', StringComparison.Ordinal);
        var memberPrefix = parameterStart >= 0 ? methodSymbol[..parameterStart] : methodSymbol;
        var separatorIndex = FindMethodSeparator(memberPrefix);
        if (separatorIndex < 0)
        {
            return new AssemblyMethodSymbolParts(string.Empty, string.Empty, memberPrefix);
        }

        var containingType = memberPrefix[..separatorIndex];
        var methodName = memberPrefix[(separatorIndex + 1)..];
        return new AssemblyMethodSymbolParts(GetNamespace(containingType), GetSimpleTypeName(containingType), methodName);
    }

    private static int FindMethodSeparator(string memberPrefix)
    {
        var depth = 0;
        for (var index = memberPrefix.Length - 1; index >= 0; index--)
        {
            var current = memberPrefix[index];
            if (current == '>')
            {
                depth++;
                continue;
            }
            if (current == '<')
            {
                depth = Math.Max(0, depth - 1);
                continue;
            }
            if (current == '.' && depth == 0)
            {
                return index > 0 && memberPrefix[index - 1] == '.' ? index - 1 : index;
            }
        }
        return -1;
    }

    private static string GetSimpleTypeName(string typeName)
    {
        var genericIndex = typeName.IndexOf('<', StringComparison.Ordinal);
        var plainType = genericIndex >= 0 ? typeName[..genericIndex] : typeName;
        var index = plainType.LastIndexOf('.');
        return index < 0 ? plainType : plainType[(index + 1)..];
    }

    /// <summary>The summary interpreter's state budget per method.</summary>
    private const int SummaryBudget = 10000;

    /// <summary>The state budget of a summary that tracks the receiver; past it the method is summarized without one.</summary>
    private const int ReceiverSummaryBudget = 2000;

    /// <summary>One analyzed file, open for the whole pass: its readers and source map are read once.</summary>
    private sealed class AnalyzedAssembly(string path, Stream stream, PEReader peReader, MetadataReader reader, AssemblySourceMap sourceMap) : IDisposable
    {
        public string Path { get; } = path;
        public PEReader PeReader { get; } = peReader;
        public MetadataReader Reader { get; } = reader;
        public AssemblySourceMap SourceMap { get; } = sourceMap;

        /// <summary>
        ///     Metadata tokens of the methods the pass analyzes, or null for all of them. A
        ///     dependency assembly (issue #107) is analyzed only as far as application code reaches.
        /// </summary>
        public HashSet<int>? ReachableMethods { get; set; }

        /// <summary>
        ///     Metadata tokens of a dependency assembly's methods that a call chain from
        ///     application code leads to, whether or not the pass is limited to them.
        /// </summary>
        public HashSet<int> CalledMethods { get; set; } = [];

        public bool Analyzes(MethodDefinitionHandle handle) => ReachableMethods is null || ReachableMethods.Contains(MetadataTokens.GetToken(handle));

        public void Dispose()
        {
            PeReader.Dispose();
            stream.Dispose();
        }
    }

    /// <summary>The file opened for the pass, or null (with the diagnostic the loop always gave) when it cannot be.</summary>
    private static AnalyzedAssembly? OpenAnalyzedAssembly(string assemblyPath, DataFlowResult result)
    {
        Stream? stream = null;
        PEReader? peReader = null;
        try
        {
            stream = SafeFileRead.OpenRead(assemblyPath);
            peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                peReader.Dispose();
                stream.Dispose();
                return null;
            }

            var reader = peReader.GetMetadataReader();
            return new AnalyzedAssembly(assemblyPath, stream, peReader, reader, LoadPortablePdbSourceMap(assemblyPath, result.Diagnostics));
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            peReader?.Dispose();
            stream?.Dispose();
            result.Diagnostics.Add($"Could not inspect assembly {assemblyPath}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    ///     With <see cref="DependencyFlowMode.Reachable" />, a dependency assembly's methods are
    ///     interpreted only when application code reaches them (issue #107). A build output
    ///     carries every package whole (hundreds of assemblies and thousands of methods nothing
    ///     calls), and the interpreter's cost is per method: on a minimal API with MailKit,
    ///     analyzing all of it took over a minute and wrote 140 MB of flows that stay inside
    ///     dependency code.
    ///     <para>
    ///         The walk starts at every method of the application's own assemblies and
    ///         over-approximates what a run can execute, so that every method whose summary or
    ///         stored field taint an analyzed body uses is analyzed too. A call, <c>newobj</c> or
    ///         <c>ldftn</c> reaches each definition of the same member, matched by declaring
    ///         type's full nesting chain (issue #128) and by name with generic arguments and
    ///         arity removed and by parameter count, so a call to <c>M&lt;int&gt;</c> or
    ///         through a constructed type reaches the open definition. Reaching a type's member
    ///         reaches its static constructor, and reading a field reaches every method that
    ///         stores it. <c>callvirt</c> and <c>ldvirtftn</c> additionally reach the
    ///         implementations held by types reached code instantiates (issue #120): a rapid
    ///         type analysis whose evidence is <c>newobj</c>, <c>box</c>, <c>ldtoken</c> and
    ///         the generic arguments and signature types of called members, counted in
    ///         reached bodies only, fired in both directions against a memoized inheritance
    ///         table built from every analyzed assembly (bodyless interfaces included), and
    ///         matching explicit interface implementations by their dotted metadata name.
    ///         There is no class-hierarchy fallback: it kept three quarters of MailKit's
    ///         bodies and admitted implementations nothing constructs, exactly the dead
    ///         formatters the original report was about. The interpreter still takes a call's
    ///         summary from the member the call names, so dispatch following decides which
    ///         bodies are interpreted, not which summary a call site uses; a flow needing
    ///         value propagation through an interface call's return can therefore still
    ///         differ from <see cref="DependencyFlowMode.All" />. Reachability is a property
    ///         of the metadata alone, so it does not depend on the order of the files.
    ///     </para>
    ///     <para>
    ///         Every mode walks the calls, which tells a package that application code reaches
    ///         through another package from one it only ships
    ///         (<see cref="AnalyzedAssembly.CalledMethods" />). The types that a source node only
    ///         names are left out of that answer: naming a type calls none of its methods.
    ///     </para>
    /// </summary>
    private static void MarkReachedDependencyMethods(
        List<AnalyzedAssembly> assemblies,
        AssemblyDataFlowContext context,
        DataFlowResult result,
        List<AssemblyEndpointAnalyzer.Handler> servedActions,
        DependencyFlowMode mode)
    {
        var isDependency = assemblies.Select(assembly => context.IsDependency(assembly.Path)).ToList();
        if (!isDependency.Contains(true))
        {
            return;
        }

        // The walk starts from the application's code (issue #183): every method of an
        // application assembly among the files, the members the source calls or reads, and the
        // methods of the dependency types the source pass's nodes name (a `new DbString` in an
        // unbuilt program is application code reaching the package, although no application
        // assembly exists to start from). With none of them — every file a package, and nothing
        // in the source reaching one — there is nothing to measure reachability from: every
        // dependency method stays in, and the report says so instead of silently matching
        // `--dependency-flows all`.
        var hasApplicationAssembly = isDependency.Contains(false);

        var reach = new DependencyReachIndex();
        var total = 0;
        for (var index = 0; index < assemblies.Count; index++)
        {
            if (isDependency[index])
            {
                total += reach.AddDefinitions(index, assemblies[index].Reader, assemblies[index].PeReader);
            }
        }

        // The inheritance table covers every analyzed assembly (application types and bodyless
        // interfaces included: the table names what other types implement, issue #120).
        for (var index = 0; index < assemblies.Count; index++)
        {
            reach.AddTypeHierarchy(index, assemblies[index].Reader, isDependency[index]);
        }

        // The secondary legacy index is decided over the complete definition set: which legacy
        // keys are unique is a property of the metadata alone (issue #128).
        reach.FinalizeLegacyKeys();

        var reachable = new HashSet<int>[assemblies.Count];
        var queue = new Queue<(int Assembly, MethodDefinitionHandle Method)>();
        void Reach(IEnumerable<(int Assembly, MethodDefinitionHandle Method)> methods)
        {
            foreach (var (assemblyIndex, method) in methods)
            {
                if (reachable[assemblyIndex].Add(MetadataTokens.GetToken(method)))
                {
                    queue.Enqueue((assemblyIndex, method));
                    // A type's static constructor runs before any of its members is used.
                    Reach(reach.StaticConstructorsOf(assemblyIndex, method));
                }
            }
        }

        // A reached async or iterator stub runs in its state machine (issue #158): the compiler
        // moved the body into MoveNext and the enumerator members of the type the stub's
        // attribute names, and no instruction in the assembly names them. One map per
        // dependency assembly, built when its first reached method asks.
        var stateMachineMembersByAssembly = new Dictionary<int, Dictionary<int, List<MethodDefinitionHandle>>>();
        List<MethodDefinitionHandle> StateMachineMembersOf(int assemblyIndex, MetadataReader reader, int token)
        {
            if (!isDependency[assemblyIndex])
            {
                return [];
            }

            if (!stateMachineMembersByAssembly.TryGetValue(assemblyIndex, out var membersByStub))
            {
                membersByStub = StateMachineMembers(reader);
                stateMachineMembersByAssembly[assemblyIndex] = membersByStub;
            }

            return membersByStub.TryGetValue(token, out var members) ? members : [];
        }

        for (var index = 0; index < assemblies.Count; index++)
        {
            if (isDependency[index])
            {
                reachable[index] = [];
                continue;
            }

            foreach (var handle in assemblies[index].Reader.MethodDefinitions)
            {
                queue.Enqueue((index, handle));
            }
        }

        for (var index = 0; index < assemblies.Count; index++)
        {
            if (isDependency[index])
            {
                Reach(ServedActionMethods(assemblies[index], servedActions).Select(method => (index, method)));
            }
        }

        if (result.ReachSeeds is { } seeds)
        {
            foreach (var typeName in seeds.InstantiatedTypes)
            {
                Reach(reach.Admit(typeName));
            }

            foreach (var (type, field) in seeds.ReadFields)
            {
                Reach(reach.StoresOf(type, field));
            }

            foreach (var (type, member, parameterCount, isVirtual) in seeds.Calls)
            {
                Reach(reach.DefinitionsOf(type, member, parameterCount));
                Reach(reach.RecordDispatchKey(type, type, member, parameterCount, isVirtual));
            }
        }

        var startedFromCalls = queue.Count > 0;
        var scanned = new HashSet<(int, int)>();
        var targets = new Dictionary<(int Assembly, int Token), AssemblyMemberInfo?>();
        var qualifiedTypes = new Dictionary<(int Assembly, int Token), string?>();
        FollowCalls();
        for (var index = 0; index < assemblies.Count; index++)
        {
            if (isDependency[index])
            {
                assemblies[index].CalledMethods = [.. reachable[index]];
            }
        }

        if (mode != DependencyFlowMode.Reachable)
        {
            return;
        }

        var seedTypes = SourceDependencyTypeNames(result);
        if (seedTypes.Count > 0)
        {
            for (var index = 0; index < assemblies.Count; index++)
            {
                if (!isDependency[index])
                {
                    continue;
                }

                var reader = assemblies[index].Reader;
                foreach (var handle in reader.MethodDefinitions)
                {
                    if (DeclaringTypeFullName(reader, handle) is { } typeName && seedTypes.Contains(CanonicalSeedName(typeName)))
                    {
                        Reach([(index, handle)]);
                    }
                }
            }
        }

        if (!hasApplicationAssembly && !startedFromCalls && queue.Count == 0)
        {
            result.Diagnostics.Add("--dependency-flows reachable found no application code to start from (no application assembly among the analyzed files, and nothing in the source reaches a dependency method), so every method body in dependency assemblies was analyzed; for dependency code this report matches --dependency-flows all.");
            return;
        }

        FollowCalls();
        var kept = 0;
        for (var index = 0; index < assemblies.Count; index++)
        {
            if (isDependency[index])
            {
                assemblies[index].ReachableMethods = reachable[index];
                kept += reachable[index].Count;
            }
        }

        if (kept < total)
        {
            result.Diagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{total - kept} of {total} method bodies in dependency assemblies were not analyzed because no application code reaches them ({(DependencyFlowScope.Requested is null ? "the default for an assembly-only input; --dependency-flows all analyzes them" : "--dependency-flows reachable")}); flows that start or pass inside them are not reported."));
        }

        void FollowCalls()
        {
            while (queue.Count > 0)
            {
                var (assemblyIndex, handle) = queue.Dequeue();
                var assembly = assemblies[assemblyIndex];
                var method = assembly.Reader.GetMethodDefinition(handle);
                var methodToken = MetadataTokens.GetToken(handle);
                if (method.RelativeVirtualAddress == 0 || !scanned.Add((assemblyIndex, methodToken)))
                {
                    continue;
                }

                var machineMembers = StateMachineMembersOf(assemblyIndex, assembly.Reader, methodToken);
                if (machineMembers.Count > 0)
                {
                    Reach(machineMembers.Select(member => (assemblyIndex, member)));
                }

                try
                {
                    var constrainedPending = false;

                    if (IlMethodBody.Read(assembly.PeReader, method) is not { } body)
                    {
                        continue;
                    }

                    foreach (var instruction in DecodeInstructions(body.GetILReader()))
                    {
                        // A prefix that applies to the next instruction only.
                        var constrained = constrainedPending;
                        constrainedPending = instruction.OpCode == OpCodes.Constrained;
                        try
                        {
                            if (instruction.Operand is not int token)
                            {
                                continue;
                            }

                            var kind = DependencyReachIndex.KindOf(instruction.OpCode);
                            AssemblyMemberInfo? member = null;
                            string? qualifiedType = null;
                            if (kind is not null)
                            {
                                if (!targets.TryGetValue((assemblyIndex, token), out member))
                                {
                                    member = ResolveReachTarget(assembly.Reader, token);
                                    targets[(assemblyIndex, token)] = member;
                                    // Memoized beside the member: the qualified chain is walked once per
                                    // referenced token, not once per call site (issue #128).
                                    qualifiedTypes[(assemblyIndex, token)] = member is null ? null : DependencyReachIndex.QualifiedContainingType(assembly.Reader, token);
                                }

                                qualifiedType = qualifiedTypes[(assemblyIndex, token)];
                            }

                            if (member is not null && kind is { } reachKind)
                            {
                                Reach(reach.Targets(member, reachKind, qualifiedType));
                                if (reachKind == DependencyReachIndex.ReachKind.Call)
                                {
                                    // The signature types of a called member are instantiation evidence
                                    // too: a call through a parameter of the interface's type reaches
                                    // what implements it, when reached code instantiates that (issue #120).
                                    foreach (var parameterType in member.RenderedParameterTypes)
                                    {
                                        Reach(reach.AdmitRendered(DependencyReachIndex.OpenTypeName(parameterType)));
                                    }
                                }

                                if (instruction.OpCode == OpCodes.Callvirt || instruction.OpCode == OpCodes.Ldvirtftn)
                                {
                                    Reach(reach.RecordDispatchKey(qualifiedType, member.ContainingType, member.Name, member.ParameterCount, true));
                                }
                                else if (instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Ldftn)
                                {
                                    // A call to an interface member (a static abstract one, through a
                                    // constrained type parameter) dispatches to the implementing type.
                                    Reach(reach.RecordDispatchKey(qualifiedType, member.ContainingType, member.Name, member.ParameterCount, constrained));
                                }

                                foreach (var typeName in reach.MethodSpecTypeNames(assembly.Reader, token))
                                {
                                    Reach(reach.Admit(typeName));
                                }
                            }

                            if (instruction.OpCode == OpCodes.Newobj || instruction.OpCode == OpCodes.Box || instruction.OpCode == OpCodes.Ldtoken || instruction.OpCode == OpCodes.Constrained || instruction.OpCode == OpCodes.Initobj)
                            {
                                foreach (var typeName in reach.InstantiatedTypeNames(assembly.Reader, token))
                                {
                                    Reach(reach.Admit(typeName));
                                }
                            }
                        }
                        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentOutOfRangeException or KeyNotFoundException)
                        {
                            // One malformed operand (a type specification that does not decode)
                            // names nothing; the rest of the body is still read.
                        }
                    }
                }
                catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentOutOfRangeException)
                {
                    // A body that cannot be decoded names no callee; the analysis pass reports it.
                }
            }
        }
    }

    /// <summary>The package's controller actions the application serves, and the constructors that make their controllers.</summary>
    private static IEnumerable<MethodDefinitionHandle> ServedActionMethods(
        AnalyzedAssembly assembly,
        List<AssemblyEndpointAnalyzer.Handler> servedActions)
    {
        var path = Path.GetFullPath(assembly.Path);
        foreach (var action in servedActions.Where(action =>
            string.Equals(Path.GetFullPath(action.AssemblyPath), path, SafeFileRead.PathComparison)))
        {
            var handle = MetadataTokens.MethodDefinitionHandle(action.MetadataToken & 0xFFFFFF);
            yield return handle;
            var controller = assembly.Reader.GetTypeDefinition(assembly.Reader.GetMethodDefinition(handle).GetDeclaringType());
            foreach (var method in controller.GetMethods())
            {
                if (assembly.Reader.StringComparer.Equals(assembly.Reader.GetMethodDefinition(method).Name, ".ctor"))
                {
                    yield return method;
                }
            }
        }
    }

    /// <summary>
    ///     The dependency types the source pass named, as full names: the declared type of
    ///     its nodes (<c>Dapper.DbString</c> on the assignment a program makes) and the
    ///     declaring type of its symbols (<c>System.Diagnostics.Process</c> of a
    ///     <c>Process.Start</c> sink). These seed the reachable walk for an unbuilt program,
    ///     which has no application assembly to start from (issue #183).
    /// </summary>
    private static HashSet<string> SourceDependencyTypeNames(DataFlowResult result)
    {
        var seedTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in result.Nodes)
        {
            if (!node.Evidence.Any(evidence => evidence.Kind.ToString().StartsWith("SourceRoslyn", StringComparison.Ordinal)))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(node.Type))
            {
                seedTypes.Add(CanonicalSeedName(node.Type));
            }

            var symbol = node.Symbol;
            if (!string.IsNullOrWhiteSpace(symbol))
            {
                var openParen = symbol.IndexOf('(');
                var head = openParen >= 0 ? symbol[..openParen] : symbol;
                var lastDot = head.LastIndexOf('.');
                if (lastDot > 0)
                {
                    seedTypes.Add(CanonicalSeedName(head[..lastDot]));
                }
            }
        }

        return seedTypes;
    }

    private static string NormalizeTypeName(string typeName) =>
        typeName.Trim().Replace("global::", string.Empty, StringComparison.Ordinal).Replace('+', '.');

    /// <summary>
    ///     A seed/declaring type name with the spellings made alike: generic instantiations
    ///     and arity markers dropped (<c>Lib.Box&lt;int&gt;</c> and <c>Lib.Box`1</c> are one
    ///     seed type), so a generic package type the source constructs seeds its bodies
    ///     instead of being pruned as unreachable (the review's seeding gap).
    /// </summary>
    private static string CanonicalSeedName(string typeName)
    {
        var builder = new System.Text.StringBuilder();
        var depth = 0;
        var normalized = NormalizeTypeName(typeName);
        for (var index = 0; index < normalized.Length; index++)
        {
            var c = normalized[index];
            if (c == '<')
            {
                depth++;
            }
            else if (c == '>' && depth > 0)
            {
                depth--;
            }
            else if (depth == 0 && c != '[')
            {
                if (c == '`')
                {
                    // Skip the arity marker and its digits, keeping what follows it
                    // (a nested type of a generic outer type still seeds).
                    while (index + 1 < normalized.Length && char.IsAsciiDigit(normalized[index + 1]))
                    {
                        index++;
                    }

                    continue;
                }

                builder.Append(c);
            }
        }

        return string.Join('.', builder.ToString().TrimEnd('.').Split('.').Select(GraphIdNormalizer.WithoutArityMarker));
    }

    /// <summary>The full name of the type declaring a method definition (<c>Ns.Outer.Inner</c> for a nested type), or null when it declares none.</summary>
    private static string? DeclaringTypeFullName(MetadataReader reader, MethodDefinitionHandle handle)
    {
        var typeHandle = reader.GetMethodDefinition(handle).GetDeclaringType();
        if (typeHandle.IsNil)
        {
            return null;
        }

        // Inspected metadata is untrusted: a nesting cycle must not walk forever (the same
        // bound the IL call graph's QualifiedTypeName keeps).
        var parts = new List<string>();
        var ns = string.Empty;
        for (var current = typeHandle; !current.IsNil && parts.Count <= 64;)
        {
            var type = reader.GetTypeDefinition(current);
            parts.Add(reader.GetString(type.Name));
            ns = reader.GetString(type.Namespace);
            current = type.GetDeclaringType();
        }

        if (parts.Count > 64)
        {
            return null;
        }

        parts.Reverse();
        return (string.IsNullOrEmpty(ns) ? string.Empty : ns + ".") + string.Join('.', parts);
    }

    /// <summary>A call or field target as the reach walk keys it: a method specification by its generic method.</summary>
    private static AssemblyMemberInfo? ResolveReachTarget(MetadataReader reader, int token)
    {
        var handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            var method = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
            return method.Kind is HandleKind.MemberReference or HandleKind.MethodDefinition ? ResolveMember(reader, MetadataTokens.GetToken(method)) : null;
        }

        return ResolveMember(reader, token);
    }

    /// <summary>
    ///     The one member a method's ldftn instructions load, when they agree and the delegate
    ///     shape matches (issue #158); null when the method loads none, several, or shapes that
    ///     no single Invoke binding can stand for.
    /// </summary>
    private static AssemblyMemberInfo? SingleFunctionPointerTarget(IReadOnlyList<AssemblyInstruction> instructions, MetadataReader reader)
    {
        AssemblyMemberInfo? single = null;
        foreach (var instruction in instructions)
        {
            if ((instruction.OpCode == OpCodes.Ldftn || instruction.OpCode == OpCodes.Ldvirtftn) && instruction.Operand is int token)
            {
                var target = ResolveMember(reader, token);
                if (target is null || (single is not null && single.Symbol != target.Symbol))
                {
                    return null;
                }

                single = target;
            }
        }

        return single;
    }

    /// <summary>
    ///     A delegate a summarized method builds and invokes itself (issue #158). When the method
    ///     ldftns exactly one target, Invoke on a delegate it constructed over that pointer is a
    ///     call to the target, and the summary carries the target's stores, sinks and returns for
    ///     every caller. A delegate read from a field, or one derived from a parameter, is a
    ///     caller's callback and keeps the plain Invoke: the rewrite binds only where the receiver
    ///     is the object a delegate construction in this method produced, which the state tracks
    ///     by construction site (<see cref="AssemblySummaryState.DelegateCtorSites" />).
    /// </summary>
    private sealed class SummaryOwnDelegate(AssemblyMemberInfo target, HashSet<int> pointerSites)
    {
        /// <summary>The method's own delegate target, or null when it loads no function pointer or more than one target.</summary>
        public static SummaryOwnDelegate? For(IReadOnlyList<AssemblyInstruction> instructions, MetadataReader reader)
        {
            if (SingleFunctionPointerTarget(instructions, reader) is not { } target)
            {
                return null;
            }

            var sites = new HashSet<int>();
            foreach (var instruction in instructions)
            {
                if (instruction.OpCode == OpCodes.Ldftn || instruction.OpCode == OpCodes.Ldvirtftn)
                {
                    sites.Add(instruction.Offset);
                }
            }

            return new SummaryOwnDelegate(target, sites);
        }

        /// <summary>
        ///     Marks a <c>newobj</c> whose last argument this method's ldftn loaded. The constructed
        ///     type must be a delegate: the site alone would stand for any constructor whose last
        ///     argument a function pointer fed.
        /// </summary>
        public void MarkConstruction(MetadataReader reader, int token, int offset, List<int?> argumentOrigins, AssemblySummaryState state)
        {
            if (argumentOrigins.Count > 0 && argumentOrigins[^1] is { } pointerOrigin && pointerSites.Contains(pointerOrigin) && IsDelegateConstructor(reader, token))
            {
                state.DelegateCtorSites.Add(offset);
            }
        }

        /// <summary>The target an Invoke on a delegate this method built calls, or null for any other call.</summary>
        public AssemblyMemberInfo? Rewrites(AssemblyMemberInfo member, OpCode opCode, int? receiverOrigin, AssemblySummaryState state) =>
            member.HasThis && (opCode == OpCodes.Call || opCode == OpCodes.Callvirt) && member.Name == "Invoke" &&
            target.ParameterCount == member.ParameterCount && receiverOrigin is { } site && state.DelegateCtorSites.Contains(site)
                ? target
                : null;
    }

    /// <summary>The state machine members a reached async or iterator method runs in (issue #158).</summary>
    private static Dictionary<int, List<MethodDefinitionHandle>> StateMachineMembers(MetadataReader reader)
    {
        var result = new Dictionary<int, List<MethodDefinitionHandle>>();
        // The machine type is resolved inside the assembly that declares the stub, by its
        // nested qualified name: a simple-name alias would join two classes' <Run>d__0 and
        // reach the wrong bodies. The attribute's name carries no arity, so the index also
        // holds the open form of each qualified name; the exact name is tried first.
        var exactByName = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
        var openByName = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var qualified = DependencyReachIndex.QualifiedDefinitionTypeName(reader, typeHandle);
            AddStateMachineTypeAlias(exactByName, qualified, typeHandle);
            AddStateMachineTypeAlias(openByName, DependencyReachIndex.OpenTypeName(qualified), typeHandle);
        }

        foreach (var methodHandle in reader.MethodDefinitions)
        {
            // One damaged row names no machine (the metadata of an inspected assembly is
            // untrusted): skip the method, read the rest of the assembly.
            try
            {
                var method = reader.GetMethodDefinition(methodHandle);
                foreach (var attributeHandle in method.GetCustomAttributes())
                {
                    var attribute = reader.GetCustomAttribute(attributeHandle);
                    var kind = AssemblyCallGraphAnalyzer.StateMachineKindOf(reader, attribute);
                    if (kind == AssemblyCallGraphAnalyzer.StateMachineKind.None ||
                        !AssemblyCallGraphAnalyzer.TryReadStateMachineTypeName(reader, attribute, out var typeName) ||
                        !TryResolveStateMachineType(exactByName, openByName, AssemblyCallGraphAnalyzer.NormalizeStateMachineTypeName(typeName), out var machineHandle))
                    {
                        continue;
                    }

                    var memberNames = kind switch
                    {
                        AssemblyCallGraphAnalyzer.StateMachineKind.Iterator => (string[])["GetEnumerator", "MoveNext", "get_Current", "Dispose"],
                        AssemblyCallGraphAnalyzer.StateMachineKind.AsyncIterator => ["GetAsyncEnumerator", "MoveNextAsync", "MoveNext", "DisposeAsync"],
                        _ => ["MoveNext"]
                    };
                    var members = new List<MethodDefinitionHandle>();
                    foreach (var generatedHandle in reader.GetTypeDefinition(machineHandle).GetMethods())
                    {
                        // The compiler names the interface members of a state machine as explicit
                        // implementations (`System.Collections.Generic.IEnumerable<T>.GetEnumerator`,
                        // `System.IDisposable.Dispose`), so the simple name is the part after the last dot.
                        var generatedName = reader.GetString(reader.GetMethodDefinition(generatedHandle).Name);
                        if (memberNames.Contains(generatedName[(generatedName.LastIndexOf('.') + 1)..]))
                        {
                            members.Add(generatedHandle);
                        }
                    }

                    if (members.Count > 0)
                    {
                        result[MetadataTokens.GetToken(methodHandle)] = members;
                    }

                    break;
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentOutOfRangeException or KeyNotFoundException)
            {
            }
        }

        return result;
    }

    private static void AddStateMachineTypeAlias(Dictionary<string, TypeDefinitionHandle> index, string typeName, TypeDefinitionHandle handle)
    {
        if (!string.IsNullOrWhiteSpace(typeName))
        {
            index.TryAdd(typeName, handle);
        }
    }

    private static bool TryResolveStateMachineType(Dictionary<string, TypeDefinitionHandle> exactByName, Dictionary<string, TypeDefinitionHandle> openByName, string normalized, out TypeDefinitionHandle handle) =>
        exactByName.TryGetValue(normalized, out handle) || openByName.TryGetValue(normalized, out handle);

    /// <summary>
    ///     The dependency members the reach walk can name, keyed without generic arguments or
    ///     arity so that a call through a constructed type or a method instantiation meets its
    ///     open definition. The key's type part is the declaring type's full nesting chain under
    ///     the outermost type's namespace (issue #128): a namespace-less nested type name such
    ///     as <c>&lt;&gt;c</c> or a user-written <c>Cache</c> is one string across all
    ///     assemblies, so the unqualified key joined same-named members of packages nothing
    ///     calls. Every definition also sits in a secondary index under its legacy unqualified
    ///     key; <see cref="FinalizeLegacyKeys" /> keeps that entry only where the whole
    ///     definition set holds exactly one member of that key, so a lookup that could not
    ///     build a qualified chain degrades to today's reach instead of pruning silently. Keys
    ///     over-approximate (overloads with the same parameter count share one), which can only
    ///     keep more methods in.
    /// </summary>
    internal sealed class DependencyReachIndex
    {
        internal enum ReachKind
        {
            Call,
            FieldRead
        }

        /// <summary>Nesting levels the chain walks follow, matching the call graph's bound: inspected metadata is untrusted and a cycle must not loop the walk.</summary>
        internal const int MaxNestingDepth = 64;

        private readonly Dictionary<string, List<(int, MethodDefinitionHandle)>> _methods = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(int, MethodDefinitionHandle)>> _storesByField = new(StringComparer.Ordinal);
        // The legacy secondary index lives beside the qualified one, never inside it: a
        // top-level type's qualified and legacy keys are the same string, and overloads share
        // a key by design, so pruning a collided legacy key out of the main index would prune
        // the method itself.
        private readonly Dictionary<string, List<(int, MethodDefinitionHandle)>> _methodsByLegacyKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(int, MethodDefinitionHandle)>> _storesByLegacyFieldKey = new(StringComparer.Ordinal);
        private readonly Dictionary<(int, TypeDefinitionHandle), List<(int, MethodDefinitionHandle)>> _staticConstructors = [];
        private readonly Dictionary<(int, int), TypeDefinitionHandle> _declaringType = [];
        private readonly Dictionary<string, int> _methodLegacyKeyCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _fieldLegacyKeyCounts = new(StringComparer.Ordinal);

        // Rapid type analysis (issue #120): instantiation evidence, dispatch keys and the
        // inheritance table. Every set only grows and every fire is checked against both, so
        // the closure is unique and the result does not depend on dequeue order.
        // Type keys keep the metadata arity marker (<c>Box`1</c>), so Box and Box&lt;T&gt; are two
        // types; rendered names without arity reach them through _keysByOpenName.
        private readonly Dictionary<string, TypeInfo> _typesByName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _keysByOpenName = new(StringComparer.Ordinal);
        // Type keys by the last segment of their open name, for rendered nested types (`Inner`).
        private readonly Dictionary<string, List<string>> _keysByLeafName = new(StringComparer.Ordinal);
        // Definitions keyed by the arity-bearing qualified declaring type, for the chain walk:
        // `Circle` and an unrelated `Circle<T>` never share an entry. `_methods` keeps the open
        // name, for call targets that arrive without arity.
        private readonly Dictionary<string, List<(int, MethodDefinitionHandle)>> _methodsByArityKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _closureByType = new(StringComparer.Ordinal);
        private readonly HashSet<string> _instantiated = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _instantiatedByAncestor = new(StringComparer.Ordinal);
        // MethodImpl rows of dependency types: implementing type, then (declaring type, member, parameters).
        private readonly Dictionary<string, List<(string Declaring, string Member, int Parameters, (int, MethodDefinitionHandle) Body)>> _methodImpls = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<(string Member, int Parameters)>> _dispatchKeysByDeclaring = new(StringComparer.Ordinal);

        private sealed record TypeInfo(bool Sealed, bool Abstract, bool Interface, string? BaseType, List<string> Interfaces);

        /// <summary>A type or member name without generic arguments or arity, as the walk's sets hold them.</summary>
        internal static string OpenTypeName(string name) => OpenName(name);

        /// <summary>A method symbol opened the same way, so a closed-generic call site meets the definition its summary is keyed by (issue #158).</summary>
        internal static string OpenMethodSymbol(string symbol) => OpenName(symbol);

        /// <summary>
        ///     A call-site symbol's open key for the summary lookup: the generic argument lists of
        ///     the containing types and the method come off; the arity markers, the parameter list
        ///     and the return type stay. <c>Cache`1&lt;int&gt;.Get&lt;string&gt;(List`1&lt;int&gt;)</c> opens
        ///     to <c>Cache`1.Get(List`1&lt;int&gt;)</c>, which an open definition meets when its own
        ///     parameter types are closed. The arity marker keeps <c>Box`1.Open(string)</c> and
        ///     <c>Box`2.Open(string)</c> apart (they would claim one key, which answers nothing),
        ///     and the closed parameter types keep <c>Over2(Tuple`1&lt;object&gt;)</c> from meeting
        ///     <c>Over2(Tuple`1&lt;string&gt;)</c>.
        /// </summary>
        internal static string OpenCallSymbol(string symbol)
        {
            var parameterStart = symbol.IndexOf('(', StringComparison.Ordinal);
            return parameterStart < 0
                ? WithoutArgumentLists(symbol)
                : WithoutArgumentLists(symbol[..parameterStart]) + symbol[parameterStart..];
        }

        /// <summary>A name without its generic argument lists; arity markers and compiler-generated names stay.</summary>
        private static string WithoutArgumentLists(string name)
        {
            if (name.IndexOf('<', StringComparison.Ordinal) < 0)
            {
                return name;
            }

            var builder = new System.Text.StringBuilder(name.Length);
            var depth = 0;
            for (var position = 0; position < name.Length; position++)
            {
                var character = name[position];
                if (character == '<' && (depth > 0 || !IsCompilerGeneratedNameStart(name, position)))
                {
                    depth++;
                }
                else if (character == '>' && depth > 0)
                {
                    depth--;
                }
                else if (depth == 0)
                {
                    builder.Append(character);
                }
            }

            return builder.ToString();
        }

        public static ReachKind? KindOf(OpCode opCode)
        {
            if (opCode == OpCodes.Call || opCode == OpCodes.Callvirt || opCode == OpCodes.Newobj || opCode == OpCodes.Ldftn || opCode == OpCodes.Ldvirtftn)
            {
                return ReachKind.Call;
            }

            return opCode == OpCodes.Ldfld || opCode == OpCodes.Ldsfld || opCode == OpCodes.Ldflda || opCode == OpCodes.Ldsflda ? ReachKind.FieldRead : null;
        }

        /// <summary>Indexes one dependency assembly's methods; returns how many have a body.</summary>
        public int AddDefinitions(int index, MetadataReader reader, PEReader peReader)
        {
            var bodies = 0;
            foreach (var handle in reader.MethodDefinitions)
            {
                var definition = reader.GetMethodDefinition(handle);
                var declaringType = definition.GetDeclaringType();
                _declaringType[(index, MetadataTokens.GetToken(handle))] = declaringType;
                if (definition.RelativeVirtualAddress == 0)
                {
                    continue;
                }

                bodies++;
                if (ResolveMember(reader, MetadataTokens.GetToken(handle)) is not { } member)
                {
                    continue;
                }

                var qualifiedType = QualifiedContainingType(reader, MetadataTokens.GetToken(handle));
                AddBoth(_methods, _methodsByLegacyKey, _methodLegacyKeyCounts, MethodKeys(member, qualifiedType), (index, handle));
                Add(_methodsByArityKey, MethodKeyText(qualifiedType ?? member.ContainingType, member.Name, member.ParameterCount), (index, handle));

                if (member.Name == ".cctor")
                {
                    if (!_staticConstructors.TryGetValue((index, declaringType), out var constructors))
                    {
                        _staticConstructors[(index, declaringType)] = constructors = [];
                    }

                    constructors.Add((index, handle));
                }

                IndexFieldStores(index, reader, peReader, handle, definition);
            }

            return bodies;
        }

        public IEnumerable<(int, MethodDefinitionHandle)> Targets(AssemblyMemberInfo member, ReachKind kind, string? qualifiedContainingType)
        {
            var (index, legacyIndex) = kind == ReachKind.FieldRead ? (_storesByField, _storesByLegacyFieldKey) : (_methods, _methodsByLegacyKey);
            var (qualified, legacy) = kind == ReachKind.FieldRead ? FieldKeys(member, qualifiedContainingType) : MethodKeys(member, qualifiedContainingType);
            if (index.TryGetValue(qualified, out var members))
            {
                return members;
            }

            // A qualified chain that was built and missed is a real miss: an app's nested
            // Program.Cache must not meet the one dependency that happens to declare an
            // Outer.Cache of the same short name through the legacy key. Only a call whose
            // chain could not be built (a TypeSpecification whose head does not decode, a
            // reference whose scope chain stops at depth or at a cycle) degrades to the legacy
            // key unique over the whole definition set, today's reach and never below it.
            if (qualifiedContainingType is not null)
            {
                return [];
            }

            return legacyIndex.TryGetValue(legacy, out var legacyMembers) ? legacyMembers : [];
        }

        /// <summary>The definitions of a member named by its declaring type's full nesting chain, as <see cref="Targets" /> finds an instruction's.</summary>
        public IEnumerable<(int, MethodDefinitionHandle)> DefinitionsOf(string qualifiedType, string member, int parameters) =>
            _methods.TryGetValue(MethodKeyText(OpenName(qualifiedType), member, parameters), out var members) ? members : [];

        /// <summary>The methods that store a field, named as <see cref="DefinitionsOf" /> names a member.</summary>
        public IEnumerable<(int, MethodDefinitionHandle)> StoresOf(string qualifiedType, string field) =>
            _storesByField.TryGetValue($"{OpenName(qualifiedType)}\u001f{field}", out var methods) ? methods : [];

        /// <summary>
        ///     Collects one assembly's types into the inheritance table: every analyzed
        ///     assembly contributes, application assemblies and bodyless interfaces included
        ///     (an interface no method has a body for still names what other types implement).
        ///     Dependency assemblies' types also become names instantiation evidence can admit.
        /// </summary>
        public void AddTypeHierarchy(int index, MetadataReader reader, bool isDependency)
        {
            foreach (var handle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(handle);
                var name = QualifiedDefinitionTypeName(reader, handle);
                if (OpenName(name).Length == 0)
                {
                    continue;
                }

                // A second copy of a type (the same full name in another assembly of the tree)
                // keeps the first copy's flags and base, and contributes its interfaces and
                // MethodImpl rows to the one entry.
                var known = _typesByName.TryGetValue(name, out var existing);
                string? baseType = null;
                var interfaces = new List<string>();
                try
                {
                    var baseHandle = type.BaseType;
                    if (baseHandle.Kind is HandleKind.TypeReference or HandleKind.TypeDefinition or HandleKind.TypeSpecification)
                    {
                        baseType = QualifiedContainingTypeOfParent(reader, baseHandle);
                        if (string.IsNullOrEmpty(baseType)) baseType = null;
                    }

                    foreach (var implementation in type.GetInterfaceImplementations())
                    {
                        var implemented = reader.GetInterfaceImplementation(implementation).Interface;
                        if (implemented.Kind is HandleKind.TypeReference or HandleKind.TypeDefinition or HandleKind.TypeSpecification
                            && QualifiedContainingTypeOfParent(reader, implemented) is { Length: > 0 } interfaceName)
                        {
                            interfaces.Add(interfaceName);
                        }
                    }

                    if (isDependency)
                    {
                        foreach (var implementationHandle in type.GetMethodImplementations())
                        {
                            AddMethodImpl(index, reader, name, reader.GetMethodImplementation(implementationHandle));
                        }
                    }
                }
                catch (BadImageFormatException)
                {
                    // Untrusted metadata: the type keeps what was read.
                }

                if (known)
                {
                    foreach (var interfaceName in interfaces)
                    {
                        if (!existing!.Interfaces.Contains(interfaceName, StringComparer.Ordinal))
                        {
                            existing.Interfaces.Add(interfaceName);
                        }
                    }

                    continue;
                }

                var attributes = type.Attributes;
                _typesByName[name] = new TypeInfo(
                    (attributes & TypeAttributes.Sealed) != 0,
                    (attributes & TypeAttributes.Abstract) != 0,
                    (attributes & TypeAttributes.Interface) != 0,
                    baseType,
                    interfaces);
                var open = OpenName(name);
                if (!_keysByOpenName.TryGetValue(open, out var keys))
                {
                    _keysByOpenName[open] = keys = [];
                }

                keys.Add(name);
                var leaf = open[(open.LastIndexOf('.') + 1)..];
                if (!_keysByLeafName.TryGetValue(leaf, out var leafKeys))
                {
                    _keysByLeafName[leaf] = leafKeys = [];
                }

                leafKeys.Add(name);
            }
        }

        /// <summary>A MethodImpl row (an <c>.override</c>, a VB <c>Implements</c>) names the member a differently named method implements.</summary>
        private void AddMethodImpl(int index, MetadataReader reader, string implementingType, MethodImplementation row)
        {
            if (row.MethodBody.Kind != HandleKind.MethodDefinition
                || row.MethodDeclaration.Kind is not (HandleKind.MethodDefinition or HandleKind.MemberReference)
                || ResolveMember(reader, MetadataTokens.GetToken(row.MethodDeclaration)) is not { } declared
                || QualifiedContainingType(reader, MetadataTokens.GetToken(row.MethodDeclaration)) is not { } declaring)
            {
                return;
            }

            if (!_methodImpls.TryGetValue(implementingType, out var list))
            {
                _methodImpls[implementingType] = list = [];
            }

            list.Add((declaring, OpenName(declared.Name), declared.ParameterCount, (index, (MethodDefinitionHandle)row.MethodBody)));
        }

        /// <summary>
        ///     The names instantiation evidence can carry from one operand: a <c>newobj</c>'s
        ///     constructed type (the parent of the constructor member, generic arguments
        ///     included), or the <c>box</c>/<c>ldtoken</c> type token itself.
        /// </summary>
        public IEnumerable<string> InstantiatedTypeNames(MetadataReader reader, int token)
        {
            var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(token);
            var parent = handle.Kind switch
            {
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType(),
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)handle).Parent,
                HandleKind.FieldDefinition => reader.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType(),
                _ => handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification ? handle : default
            };

            var names = new List<string>();
            CollectTypeNames(reader, parent, names, 0);
            return names;
        }

        private void CollectTypeNames(MetadataReader reader, EntityHandle handle, List<string> names, int depth)
        {
            if (depth >= MaxNestingDepth)
            {
                return;
            }

            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    AddName(names, QualifiedDefinitionTypeName(reader, (TypeDefinitionHandle)handle));
                    break;
                case HandleKind.TypeReference:
                    if (QualifiedReferenceTypeName(reader, (TypeReferenceHandle)handle) is { } reference)
                    {
                        AddName(names, reference);
                    }

                    break;
                case HandleKind.TypeSpecification:
                    // A generic instance: the head and every generic argument (a newobj on
                    // Cache<Gadget> admits both).
                    try
                    {
                        var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                        CollectSignatureTypeNames(ref blob, names, reader, depth);
                    }
                    catch (BadImageFormatException)
                    {
                        // Untrusted metadata names nothing.
                    }

                    break;
            }

            static void AddName(List<string> names, string qualified)
            {
                if (OpenName(qualified).Length > 0)
                {
                    names.Add(qualified);
                }
            }
        }

        /// <summary>
        ///     Collects the type names of one signature type; returns false when the blob holds
        ///     a shape this decode does not follow, so a caller reading a list of types stops
        ///     instead of reading whatever follows desynchronized.
        /// </summary>
        private bool CollectSignatureTypeNames(ref BlobReader blob, List<string> names, MetadataReader reader, int depth)
        {
            if (depth >= MaxNestingDepth || blob.RemainingBytes <= 0)
            {
                return false;
            }

            // 0x15 GENERICINST (kind, TypeDefOrRef coded head, argument count, arguments),
            // 0x11/0x12 VALUETYPE/CLASS with a coded index, 0x1d SZARRAY / 0x0f PTR / 0x10
            // BYREF with an element type, 0x13/0x1e VAR/MVAR with a position.
            var code = blob.ReadByte();
            switch (code)
            {
                case 0x15:
                    if (blob.RemainingBytes <= 1)
                    {
                        return false;
                    }

                    _ = blob.ReadByte();
                    CollectCodedType(reader, blob.ReadCompressedInteger(), names);
                    var arguments = blob.RemainingBytes > 0 ? blob.ReadCompressedInteger() : 0;
                    for (var i = 0; i < arguments && blob.RemainingBytes > 0; i++)
                    {
                        if (!CollectSignatureTypeNames(ref blob, names, reader, depth + 1))
                        {
                            return false;
                        }
                    }

                    return true;
                case 0x11 or 0x12:
                    if (blob.RemainingBytes > 0)
                    {
                        CollectCodedType(reader, blob.ReadCompressedInteger(), names);
                        return true;
                    }

                    return false;
                case 0x1d or 0x0f or 0x10:
                    return CollectSignatureTypeNames(ref blob, names, reader, depth + 1);
                case 0x13 or 0x1e:
                    if (blob.RemainingBytes > 0)
                    {
                        _ = blob.ReadCompressedInteger();
                        return true;
                    }

                    return false;
                case >= 0x01 and <= 0x0e or 0x18 or 0x19 or 0x1c:
                    // A primitive, native int/uint or object: one byte, no name.
                    return true;
                default:
                    // Arrays with bounds, function pointers, modifiers: admission is evidence,
                    // and a desynced blob would misread whatever follows.
                    return false;
            }
        }

        /// <summary>The instantiation arguments of a method specification (<c>Make&lt;FileSink&gt;</c>), as admission evidence.</summary>
        public IEnumerable<string> MethodSpecTypeNames(MetadataReader reader, int token)
        {
            var handle = MetadataTokens.EntityHandle(token);
            var names = new List<string>();
            if (handle.Kind != HandleKind.MethodSpecification)
            {
                return names;
            }

            try
            {
                var blob = reader.GetBlobReader(reader.GetMethodSpecification((MethodSpecificationHandle)handle).Signature);
                if (blob.RemainingBytes < 2 || blob.ReadByte() != 0x0a)
                {
                    return names;
                }

                var count = blob.ReadCompressedInteger();
                for (var i = 0; i < count && blob.RemainingBytes > 0; i++)
                {
                    if (!CollectSignatureTypeNames(ref blob, names, reader, 0))
                    {
                        break;
                    }
                }
            }
            catch (BadImageFormatException)
            {
                // Untrusted metadata names nothing.
            }

            return names;
        }

        private void CollectCodedType(MetadataReader reader, int codedIndex, List<string> names)
        {
            var tag = codedIndex & 0x3;
            var row = codedIndex >> 2;
            if (tag == 0 && row > 0)
            {
                CollectTypeNames(reader, MetadataTokens.TypeDefinitionHandle(row), names, MaxNestingDepth - 1);
            }
            else if (tag == 1 && row > 0)
            {
                CollectTypeNames(reader, MetadataTokens.TypeReferenceHandle(row), names, MaxNestingDepth - 1);
            }
        }

        /// <summary>
        ///     Admits a rendered type name (no arity): array, by-ref and pointer suffixes are
        ///     stripped, and every known type of that open name is admitted. A nested type is
        ///     rendered as its last segment alone, so a name that matches no type exactly is
        ///     looked up by that segment.
        /// </summary>
        public IEnumerable<(int, MethodDefinitionHandle)> AdmitRendered(string openTypeName)
        {
            var name = openTypeName.TrimEnd('&', '*', ']', '[', ',');
            if (!_keysByOpenName.TryGetValue(name, out var keys)
                && !_keysByLeafName.TryGetValue(name[(name.LastIndexOf('.') + 1)..], out keys))
            {
                return [];
            }

            var fired = new List<(int, MethodDefinitionHandle)>();
            foreach (var key in keys.ToArray())
            {
                fired.AddRange(Admit(key));
            }

            return fired;
        }

        /// <summary>
        ///     Admits a type reached code instantiates and fires every recorded dispatch key
        ///     whose declaring type is in its closure. Returns the methods the firing reached.
        ///     Application types are admitted too: one that derives from a dependency type
        ///     reaches that type's members through base dispatch.
        /// </summary>
        public IEnumerable<(int, MethodDefinitionHandle)> Admit(string typeKey)
        {
            if (typeKey.Length == 0 || !_typesByName.ContainsKey(typeKey) || !_instantiated.Add(typeKey))
            {
                return [];
            }

            var fired = new List<(int, MethodDefinitionHandle)>();
            foreach (var ancestor in ClosureOf(typeKey))
            {
                if (!_instantiatedByAncestor.TryGetValue(ancestor, out var instantiated))
                {
                    _instantiatedByAncestor[ancestor] = instantiated = [];
                }

                instantiated.Add(typeKey);
                if (_dispatchKeysByDeclaring.TryGetValue(ancestor, out var keys))
                {
                    foreach (var (member, parameters) in keys)
                    {
                        fired.AddRange(MatchAlongBaseChain(typeKey, ancestor, member, parameters));
                    }
                }
            }

            return fired;
        }

        /// <summary>
        ///     Records a dispatch site (callvirt, ldvirtftn, or a call to an interface member,
        ///     static abstract ones included) and fires it against every type admitted so far
        ///     whose closure contains its declaring type. The key is skipped when the declaring
        ///     type is a sealed concrete type: the call runs exactly the bound method, which
        ///     the plain call reach already indexed. <paramref name="qualifiedType" /> is the
        ///     metadata chain of the declaring type; without it the rendered type reaches every
        ///     known type of that open name.
        /// </summary>
        public IEnumerable<(int, MethodDefinitionHandle)> RecordDispatchKey(string? qualifiedType, string renderedType, string member, int parameters, bool isVirtualCall)
        {
            if (qualifiedType is null)
            {
                var open = OpenName(renderedType);
                var fired = new List<(int, MethodDefinitionHandle)>();
                if (_keysByOpenName.TryGetValue(open, out var candidates))
                {
                    foreach (var candidate in candidates)
                    {
                        fired.AddRange(RecordDispatchKey(candidate, renderedType, member, parameters, isVirtualCall));
                    }

                    return fired;
                }

                return RecordDispatchKey(open, renderedType, member, parameters, isVirtualCall);
            }

            if (qualifiedType.Length == 0)
            {
                return [];
            }

            if (_typesByName.TryGetValue(qualifiedType, out var info))
            {
                if (info.Sealed && !info.Abstract && !info.Interface)
                {
                    return [];
                }

                if (!isVirtualCall && !info.Interface)
                {
                    return [];
                }
            }
            else if (!isVirtualCall)
            {
                return [];
            }

            if (!_dispatchKeysByDeclaring.TryGetValue(qualifiedType, out var keys))
            {
                _dispatchKeysByDeclaring[qualifiedType] = keys = new HashSet<(string, int)>();
            }

            if (!keys.Add((member, parameters)))
            {
                return [];
            }

            var reached = new List<(int, MethodDefinitionHandle)>();
            if (_instantiatedByAncestor.TryGetValue(qualifiedType, out var instantiatedTypes))
            {
                foreach (var instantiatedType in instantiatedTypes.ToArray())
                {
                    reached.AddRange(MatchAlongBaseChain(instantiatedType, qualifiedType, member, parameters));
                }
            }

            return reached;
        }

        /// <summary>
        ///     The methods a fired key reaches: walking the instantiated type's base chain (each
        ///     type once: metadata can name a type as its own base), the first declaration
        ///     matching the member name and parameter count, plus explicit interface
        ///     implementations and MethodImpl rows anywhere on the chain, and then, when no
        ///     class declares the member, the explicit overrides of the interfaces the type
        ///     implements (a default interface method overridden in a derived interface).
        ///     An explicit implementation's metadata name is the dotted form of the interface
        ///     member (<c>OpenName(D).M</c>).
        /// </summary>
        private IEnumerable<(int, MethodDefinitionHandle)> MatchAlongBaseChain(string instantiatedType, string declaringType, string member, int parameters)
        {
            var dotted = $"{OpenName(declaringType)}.{member}";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var hit = false;
            var results = new List<(int, MethodDefinitionHandle)>();
            for (var current = instantiatedType; current is not null && current.Length > 0 && seen.Add(current);)
            {
                if (_methodsByArityKey.TryGetValue(MethodKeyText(current, member, parameters), out var methods))
                {
                    hit = true;
                    results.AddRange(methods);
                }

                if (_methodsByArityKey.TryGetValue(MethodKeyText(current, dotted, parameters), out var explicitMethods))
                {
                    hit = true;
                    results.AddRange(explicitMethods);
                }

                if (_methodImpls.TryGetValue(current, out var impls))
                {
                    foreach (var impl in impls)
                    {
                        if (impl.Declaring == declaringType && impl.Parameters == parameters && string.Equals(impl.Member, OpenName(member), StringComparison.Ordinal))
                        {
                            hit = true;
                            results.Add(impl.Body);
                        }
                    }
                }

                // The walk continues past a hit: a derived class that adds an overload must not
                // hide the base override, and over-approximating is the documented contract.
                current = _typesByName.TryGetValue(current, out var info) ? info.BaseType : null;
            }

            if (hit)
            {
                return results;
            }

            foreach (var type in ClosureOf(instantiatedType))
            {
                if (_typesByName.TryGetValue(type, out var info) && info.Interface && !string.Equals(type, declaringType, StringComparison.Ordinal))
                {
                    if (_methodsByArityKey.TryGetValue(MethodKeyText(type, dotted, parameters), out var overrides))
                    {
                        results.AddRange(overrides);
                    }

                    if (_methodImpls.TryGetValue(type, out var interfaceImpls))
                    {
                        foreach (var impl in interfaceImpls)
                        {
                            if (impl.Declaring == declaringType && impl.Parameters == parameters && string.Equals(impl.Member, OpenName(member), StringComparison.Ordinal))
                            {
                                results.Add(impl.Body);
                            }
                        }
                    }
                }
            }

            return results;
        }

        private static string MethodKeyText(string containingType, string member, int parameters) =>
            string.Create(CultureInfo.InvariantCulture, $"{containingType}\u001f{OpenName(member)}\u001f{parameters}");

        /// <summary>
        ///     The type and every base and interface the table holds, transitively, breadth
        ///     first with a visited set: a cycle in untrusted metadata ends the walk, and the
        ///     answer for a type depends only on the table, never on which type was asked first.
        /// </summary>
        private string[] ClosureOf(string type)
        {
            if (_closureByType.TryGetValue(type, out var cached))
            {
                return cached;
            }

            var closure = new List<string> { type };
            var seen = new HashSet<string>(StringComparer.Ordinal) { type };
            for (var position = 0; position < closure.Count; position++)
            {
                if (!_typesByName.TryGetValue(closure[position], out var info))
                {
                    continue;
                }

                if (info.BaseType is { } baseType && seen.Add(baseType))
                {
                    closure.Add(baseType);
                }

                foreach (var implemented in info.Interfaces)
                {
                    if (seen.Add(implemented))
                    {
                        closure.Add(implemented);
                    }
                }
            }

            return _closureByType[type] = closure.ToArray();
        }

        /// <summary>
        ///     Keeps a legacy-key entry only where the complete definition set holds exactly one
        ///     member of that key: LibP's and LibQ's <c>Cache.Local</c> share one, so neither
        ///     keeps a secondary entry and the collision this issue fixes cannot return through
        ///     the back door. Call once, after every dependency assembly is indexed.
        /// </summary>
        internal void FinalizeLegacyKeys()
        {
            PruneNonUnique(_methodsByLegacyKey, _methodLegacyKeyCounts);
            PruneNonUnique(_storesByLegacyFieldKey, _fieldLegacyKeyCounts);
            _methodLegacyKeyCounts.Clear();
            _fieldLegacyKeyCounts.Clear();

            static void PruneNonUnique(Dictionary<string, List<(int, MethodDefinitionHandle)>> index, Dictionary<string, int> counts)
            {
                foreach (var (key, count) in counts)
                {
                    if (count > 1)
                    {
                        index.Remove(key);
                    }
                }
            }
        }

        public IEnumerable<(int, MethodDefinitionHandle)> StaticConstructorsOf(int index, MethodDefinitionHandle method) =>
            _declaringType.TryGetValue((index, MetadataTokens.GetToken(method)), out var type) && _staticConstructors.TryGetValue((index, type), out var constructors)
                ? constructors
                : [];

        private void IndexFieldStores(int index, MetadataReader reader, PEReader peReader, MethodDefinitionHandle handle, MethodDefinition definition)
        {
            try
            {
                if (IlMethodBody.Read(peReader, definition) is not { } body)
                {
                    return;
                }

                foreach (var instruction in DecodeInstructions(body.GetILReader()))
                {
                    if ((instruction.OpCode == OpCodes.Stfld || instruction.OpCode == OpCodes.Stsfld) && instruction.Operand is int token && ResolveMember(reader, token) is { } field)
                    {
                        var (qualified, legacy) = FieldKeys(field, QualifiedContainingType(reader, token));
                        AddBoth(_storesByField, _storesByLegacyFieldKey, _fieldLegacyKeyCounts, (qualified, legacy), (index, handle));
                    }
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentOutOfRangeException)
            {
                // A body that cannot be decoded stores nothing the walk can follow.
            }
        }

        private static void Add(Dictionary<string, List<(int, MethodDefinitionHandle)>> index, string key, (int, MethodDefinitionHandle) method)
        {
            if (!index.TryGetValue(key, out var list))
            {
                index[key] = list = [];
            }

            list.Add(method);
        }

        /// <summary>Indexes a definition under its qualified key and in the legacy secondary index, counting the latter's multiplicity.</summary>
        private static void AddBoth(Dictionary<string, List<(int, MethodDefinitionHandle)>> index, Dictionary<string, List<(int, MethodDefinitionHandle)>> legacyIndex, Dictionary<string, int> legacyCounts, (string Qualified, string Legacy) keys, (int, MethodDefinitionHandle) method)
        {
            Add(index, keys.Qualified, method);
            Add(legacyIndex, keys.Legacy, method);
            legacyCounts[keys.Legacy] = legacyCounts.TryGetValue(keys.Legacy, out var count) ? count + 1 : 1;
        }

        private static (string Qualified, string Legacy) MethodKeys(AssemblyMemberInfo member, string? qualifiedContainingType) => (
            string.Create(CultureInfo.InvariantCulture, $"{OpenName(qualifiedContainingType ?? member.ContainingType)}\u001f{OpenName(member.Name)}\u001f{member.ParameterCount}"),
            string.Create(CultureInfo.InvariantCulture, $"{OpenName(member.ContainingType)}\u001f{OpenName(member.Name)}\u001f{member.ParameterCount}"));

        private static (string Qualified, string Legacy) FieldKeys(AssemblyMemberInfo member, string? qualifiedContainingType) => (
            $"{OpenName(qualifiedContainingType ?? member.ContainingType)}\u001f{member.Name}",
            $"{OpenName(member.ContainingType)}\u001f{member.Name}");

        /// <summary>
        ///     The declaring type of a referenced member as a full nesting chain under the
        ///     outermost type's namespace, both sides of the walk (a definition's declaring type
        ///     or a reference's parent): the call graph qualifies its ids the same way, for the
        ///     same collision (issue #128). Both chain walks are bounded and cycle-guarded, so
        ///     malformed metadata cannot loop the walk; a chain that cannot be rendered returns
        ///     null and the caller falls back to the legacy key.
        /// </summary>
        internal static string? QualifiedContainingType(MetadataReader reader, int token)
        {
            var handle = MetadataTokens.EntityHandle(token);
            if (handle.Kind == HandleKind.MethodSpecification)
            {
                var method = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
                return method.Kind is HandleKind.MemberReference or HandleKind.MethodDefinition ? QualifiedContainingType(reader, MetadataTokens.GetToken(method)) : null;
            }

            var parent = handle.Kind switch
            {
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType(),
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)handle).Parent,
                HandleKind.FieldDefinition => reader.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType(),
                _ => default
            };

            return QualifiedContainingTypeOfParent(reader, parent);
        }

        /// <summary>The qualified chain of a member parent handle: a definition, a reference, or a TypeSpecification whose generic head decodes.</summary>
        private static string? QualifiedContainingTypeOfParent(MetadataReader reader, EntityHandle parent)
        {
            for (var depth = 0; depth < MaxNestingDepth; depth++)
            {
                switch (parent.Kind)
                {
                    case HandleKind.TypeDefinition:
                        return QualifiedDefinitionTypeName(reader, (TypeDefinitionHandle)parent);
                    case HandleKind.TypeSpecification:
                        // A generic instance: the chain of the generic type it instantiates.
                        var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                        if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                        {
                            return null;
                        }

                        blob.ReadSignatureTypeCode();
                        parent = blob.ReadTypeHandle();
                        continue;
                    case HandleKind.TypeReference:
                        return QualifiedReferenceTypeName(reader, (TypeReferenceHandle)parent);
                    default:
                        return null;
                }
            }

            return null;
        }

        internal static string QualifiedDefinitionTypeName(MetadataReader reader, TypeDefinitionHandle typeHandle)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            var parts = new List<string> { reader.GetString(type.Name) };
            var seen = new HashSet<TypeDefinitionHandle> { typeHandle };
            var outermost = type;
            for (var declaring = type.GetDeclaringType(); !declaring.IsNil && parts.Count < MaxNestingDepth && seen.Add(declaring); declaring = outermost.GetDeclaringType())
            {
                outermost = reader.GetTypeDefinition(declaring);
                parts.Add(reader.GetString(outermost.Name));
            }

            parts.Reverse();
            var ns = reader.GetString(outermost.Namespace);
            var name = string.Join('.', parts);
            return string.IsNullOrWhiteSpace(ns) ? name : $"{ns}.{name}";
        }

        private static string? QualifiedReferenceTypeName(MetadataReader reader, TypeReferenceHandle start)
        {
            var parts = new List<string>();
            var seen = new HashSet<TypeReferenceHandle>();
            var current = start;
            while (parts.Count < MaxNestingDepth)
            {
                if (!seen.Add(current))
                {
                    return null;
                }

                var reference = reader.GetTypeReference(current);
                parts.Add(reader.GetString(reference.Name));
                if (reference.ResolutionScope.Kind != HandleKind.TypeReference)
                {
                    var ns = reader.GetString(reference.Namespace);
                    parts.Reverse();
                    var name = string.Join('.', parts);
                    return string.IsNullOrWhiteSpace(ns) ? name : $"{ns}.{name}";
                }

                current = (TypeReferenceHandle)reference.ResolutionScope;
            }

            return null;
        }

        /// <summary>A type or member name without generic argument lists or arity suffixes: <c>List`1</c> and <c>List&lt;int&gt;</c> are both <c>List</c>.</summary>
        private static string OpenName(string name)
        {
            if (name.IndexOfAny(['<', '`']) < 0)
            {
                return name;
            }

            var builder = new System.Text.StringBuilder(name.Length);
            var depth = 0;
            for (var position = 0; position < name.Length; position++)
            {
                var character = name[position];
                if (character == '<' && !IsCompilerGeneratedNameStart(name, position))
                {
                    depth++;
                }
                else if (character == '>' && depth > 0)
                {
                    depth--;
                }
                else if (depth == 0 && character == '`')
                {
                    while (position + 1 < name.Length && char.IsAsciiDigit(name[position + 1]))
                    {
                        position++;
                    }
                }
                else if (depth == 0)
                {
                    builder.Append(character);
                }
            }

            return builder.ToString();
        }

        // Compiler-generated names (<Main>$, <>c, <M>d__1) open with '<' at the start of a name
        // segment; those angle brackets are part of the name, not a generic argument list.
        private static bool IsCompilerGeneratedNameStart(string name, int position) =>
            position == 0 || name[position - 1] is '.' or '+' or '/';
    }

    /// <summary>
    ///     The assemblies in an order where each comes after the ones it references (by simple
    ///     name; every analyzed file of a name counts), ties and cycles broken by the input order.
    ///     Depends on the files' metadata alone.
    /// </summary>
    private static List<int> CalleesFirst(List<AnalyzedAssembly> assemblies)
    {
        var byName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < assemblies.Count; index++)
        {
            var reader = assemblies[index].Reader;
            var name = reader.IsAssembly ? reader.GetString(reader.GetAssemblyDefinition().Name) : Path.GetFileNameWithoutExtension(assemblies[index].Path);
            ref var named = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(byName, name, out _);
            (named ??= []).Add(index);
        }

        var references = new List<int>[assemblies.Count];
        for (var index = 0; index < assemblies.Count; index++)
        {
            var reader = assemblies[index].Reader;
            var callees = new SortedSet<int>();
            foreach (var handle in reader.AssemblyReferences)
            {
                if (byName.TryGetValue(reader.GetString(reader.GetAssemblyReference(handle).Name), out var named))
                {
                    callees.UnionWith(named.Where(callee => callee != index));
                }
            }

            references[index] = [.. callees];
        }

        // Depth-first post-order from each assembly in input order: callees are emitted before
        // their callers, and a cycle is cut where the walk meets an assembly already on its path.
        var order = new List<int>(assemblies.Count);
        var state = new byte[assemblies.Count];
        var stack = new Stack<(int Index, int Next)>();
        for (var root = 0; root < assemblies.Count; root++)
        {
            if (state[root] != 0)
            {
                continue;
            }

            state[root] = 1;
            stack.Push((root, 0));
            while (stack.Count > 0)
            {
                var (index, next) = stack.Pop();
                if (next < references[index].Count)
                {
                    stack.Push((index, next + 1));
                    var callee = references[index][next];
                    if (state[callee] == 0)
                    {
                        state[callee] = 1;
                        stack.Push((callee, 0));
                    }

                    continue;
                }

                state[index] = 2;
                order.Add(index);
            }
        }

        return order;
    }

    private static void PreseedAssemblyFieldTaints(AnalyzedAssembly assembly, AssemblyDataFlowContext context, AssemblySummaryLookup summaries)
    {
        var (peReader, reader, sourceMap, assemblyPath) = (assembly.PeReader, assembly.Reader, assembly.SourceMap, assembly.Path);
        foreach (var methodHandle in reader.MethodDefinitions)
        {
            if (!assembly.Analyzes(methodHandle)) continue;
            var method = reader.GetMethodDefinition(methodHandle);
            if (method.RelativeVirtualAddress == 0) continue;
            try
            {
                var methodInfo = BuildMethodInfo(reader, methodHandle, method, assemblyPath, sourceMap);
                var isStatic = (method.Attributes & MethodAttributes.Static) != 0;
                var argumentTaints = SeedAssemblyParameters(reader, method, methodInfo, isStatic, context);
                if (argumentTaints.Count == 0) continue;
                if (IlMethodBody.Read(peReader, method) is not { } body)
                {
                    continue;
                }

                var stack = new List<AssemblyTaint?>();
                foreach (var instruction in DecodeInstructions(body.GetILReader()))
                {
                    if (TryGetLdargIndex(instruction.OpCode, instruction.Operand, out var argIndex))
                    {
                        stack.Add(argumentTaints.TryGetValue(argIndex, out var taint) ? taint : null);
                        continue;
                    }

                    if (IsTaintPreservingConversion(instruction.OpCode))
                    {
                        // Re-packages the same value; the taint already on top of the stack stays.
                        continue;
                    }

                    if (IsTaintCombiningArithmetic(instruction.OpCode) && stack.Count >= 2)
                    {
                        var right = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                        var left = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                        var operands = new[] { left, right }.Where(taint => taint is { IsAddress: false }).Cast<AssemblyTaint>().ToList();
                        stack.Add(CombineAssemblyTaints(operands));
                        continue;
                    }

                    if (instruction.OpCode == OpCodes.Stfld || instruction.OpCode == OpCodes.Stsfld)
                    {
                        var valueTaint = stack.Count == 0 ? null : stack[^1];
                        if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                        if (instruction.OpCode == OpCodes.Stfld && stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                        if (valueTaint is not null && instruction.Operand is int fieldToken && ResolveMember(reader, fieldToken) is { } field)
                        {
                            context.RecordFieldTaint(FieldTaintKey(reader, fieldToken, field.Symbol, summaries), valueTaint);
                        }
                        continue;
                    }

                    ApplyDefaultListStackBehaviour(reader, instruction, stack);
                }
            }
            catch
            {
                // Best-effort field preseed only.
            }
        }
    }

    private static void AnalyzeAssemblyMethod(PEReader peReader, MetadataReader reader, MethodDefinitionHandle methodHandle, MethodDefinition method, string assemblyPath, AssemblyDataFlowContext context, AssemblySourceMap sourceMap, AssemblySummaryLookup summaries)
    {
        if (IlMethodBody.Read(peReader, method) is not { } body)
        {
            return;
        }

        var methodInfo = BuildMethodInfo(reader, methodHandle, method, assemblyPath, sourceMap);
        var il = body.GetILReader();
        var instructions = DecodeInstructions(il).ToList();
        if (instructions.Count == 0)
        {
            return;
        }

        var instructionIndexByOffset = instructions.Select((instruction, index) => (instruction.Offset, index))
            .GroupBy(item => item.Offset)
            .ToDictionary(group => group.Key, group => group.First().index);
        var exceptionRegions = body.ExceptionRegions.ToList();
        var origins = new OperandOrigins(reader, method, body, instructions, instructionIndexByOffset);
        // A delegate built in this body wraps the member its ldftn loaded (issue #158): the
        // pointer is the argument a delegate constructor stores, and Invoke on the delegate is
        // a call to the member. Kept to this method; a delegate passed on is not followed. A
        // token that resolves to no member (a damaged or crafted assembly) loads no target, and
        // an Invoke on the delegate it built stays a plain Invoke.
        var functionPointerTargets = new Dictionary<int, AssemblyMemberInfo>();
        foreach (var instruction in instructions)
        {
            if ((instruction.OpCode == OpCodes.Ldftn || instruction.OpCode == OpCodes.Ldvirtftn) && instruction.Operand is int targetToken &&
                ResolveMember(reader, targetToken) is { } pointerTarget)
            {
                functionPointerTargets[instruction.Offset] = pointerTarget;
            }
        }
        var isStatic = (method.Attributes & MethodAttributes.Static) != 0;
        var initialState = new AssemblyMethodState([], [], SeedAssemblyParameters(reader, method, methodInfo, isStatic, context));
        var byRefArguments = ByRefArguments(reader, method);
        SeedByRefOrigins(initialState.ArgumentOrigins, byRefArguments);
        Func<AssemblyTaint?, AssemblyTaint?, AssemblyTaint?>? keep =
            byRefArguments.Count > 0 && RetainsReferences(reader, instructions) ? JoinTaint : null;
        var flow = new IlControlFlow<AssemblyMethodState, AssemblyTaint>(instructions, instructionIndexByOffset, exceptionRegions);
        var worklist = new IlWorklist<AssemblyMethodState, AssemblyTaint>(
            () => IlJoinPoints(instructions, instructionIndexByOffset, exceptionRegions), context.Spend);
        var visitCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var taintKeys = new TaintKeys();
        worklist.Enqueue((0, initialState.Clone()));

        while (worklist.TryDequeue(out var instructionIndex, out var state))
        {
            if (instructionIndex < 0 || instructionIndex >= instructions.Count)
            {
                continue;
            }

            var visitKey = worklist.IsJoining
                ? string.Empty
                : $"{instructionIndex}:{state.Signature(taintKeys)}";
            visitCounts.TryGetValue(visitKey, out var visitCount);
            // A method with more states than the budget is finished with joined states (IlStateJoin.cs).
            // The per-state 2-visit limit is by-design loop convergence, not a budget.
            if (!worklist.IsJoining && visitCounts.Count > 20000)
            {
                worklist.JoinFrom(initialState);
                continue;
            }

            if (!worklist.IsJoining)
            {
                if (visitCount >= 2)
                {
                    continue;
                }

                visitCounts[visitKey] = visitCount + 1;
            }

            // No copy: the queued state is this step's alone (see IlControlFlow.Enqueue).
            var instruction = instructions[instructionIndex];
            var opCode = instruction.OpCode;
            if (opCode == OpCodes.Nop)
            {
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Throw || opCode == OpCodes.Rethrow)
            {
                var (thrownTaint, thrownOrigin) = opCode == OpCodes.Throw
                    ? state.PopWithOrigin()
                    : (flow.Rethrown(instructionIndex, state), null);
                FlushInstance(state, context, thrownOrigin);
                flow.Enqueue(instructionIndex, state, worklist, thrownTaint);
                continue;
            }

            if (TryGetLdargIndex(opCode, instruction.Operand, out var ldargIndex))
            {
                state.Push(state.Arguments.TryGetValue(ldargIndex, out var taint) ? taint : null,
                    state.ArgumentOrigins.TryGetValue(ldargIndex, out var argumentOrigin) ? argumentOrigin : null);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (TryGetStargIndex(opCode, instruction.Operand, out var stargIndex))
            {
                var (storedArgument, storedOrigin) = state.PopWithOrigin();
                state.Arguments[stargIndex] = storedArgument;
                SetOrigin(state.ArgumentOrigins, stargIndex, storedOrigin);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (TryGetLdlocIndex(opCode, instruction.Operand, out var ldlocIndex))
            {
                state.Push(state.Locals.TryGetValue(ldlocIndex, out var taint) ? taint : null, state.LocalOrigins.TryGetValue(ldlocIndex, out var localOrigin) ? localOrigin : null);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (TryGetStlocIndex(opCode, instruction.Operand, out var stlocIndex))
            {
                var (localTaint, localOrigin) = state.PopWithOrigin();
                SetOrigin(state.LocalOrigins, stlocIndex, localOrigin);
                // A joined run visits an instruction again and again, and a node for each assignment
                // it passes would lengthen every taint. The flow keeps its source and sink.
                if (localTaint is { IsAddress: false } && !worklist.IsJoining)
                {
                    var localName = sourceMap.GetLocalName(methodInfo.MetadataToken, stlocIndex, instruction.Offset) ?? $"local_{stlocIndex}";
                    var assignmentNode = context.AddNode("Assignment", localName, methodInfo, assemblyPath, isSource: false, isSink: false, [], null, $"{methodInfo.Symbol}.{localName}", null, localName, instruction.Offset);
                    context.AddEdges(localTaint.LastSteps, assignmentNode.Id, "AssemblyLocalAssignment", methodInfo, assemblyPath, instruction.Offset, localName);
                    localTaint = localTaint.Append(assignmentNode.Id);
                }
                state.Locals[stlocIndex] = localTaint;
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Ldstr && instruction.Operand is int userStringToken)
            {
                var value = reader.GetUserString(MetadataTokens.UserStringHandle(userStringToken));
                var matched = context.MatchSourceCode(value).ToList();
                if (matched.Count > 0)
                {
                    var node = context.AddNode("Source", "string", methodInfo, assemblyPath, isSource: true, isSink: false, matched, matched.FirstOrDefault()?.Category, "System.String", "System.String", value, instruction.Offset);
                    state.Push(new AssemblyTaint([node.Id], ToTaintKinds(matched), []));
                }
                else
                {
                    state.Push(null);
                }
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Ldfld || opCode == OpCodes.Ldsfld)
            {
                var (instanceTaint, instanceOrigin) = opCode == OpCodes.Ldfld ? state.PopWithOrigin() : (null, null);
                instanceOrigin = ObjectOrigin(instanceOrigin);
                var fieldToken = instruction.Operand is int token ? token : 0;
                var member = fieldToken != 0 ? ResolveMember(reader, fieldToken) : null;
                var fieldTaint = member is not null && instanceOrigin is { } readOrigin && state.InstanceFields.TryGetValue((readOrigin, member.Symbol), out var instanceField)
                    ? instanceField.Taint
                    : member is not null && state.Fields.TryGetValue(member.Symbol, out var taint)
                    ? taint
                    : member is not null && context.TryGetFieldTaint(FieldTaintKey(reader, fieldToken, member.Symbol, summaries), out var storedTaint)
                        ? storedTaint
                        : instanceTaint;
                state.Push(fieldTaint);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Stfld || opCode == OpCodes.Stsfld)
            {
                var (valueTaint, valueOrigin) = state.PopWithOrigin();
                var (ownerTaint, ownerOrigin) = opCode == OpCodes.Stfld ? state.PopWithOrigin() : (null, null);
                ownerOrigin = ObjectOrigin(ownerOrigin);
                // The stored object escapes into the heap: its members join the stored field taints.
                FlushInstance(state, context, valueOrigin);
                if (instruction.Operand is int ownedToken && ownerOrigin is { } owner && ResolveMember(reader, ownedToken) is { } ownedMember)
                {
                    // A member of an object this method created: that object's state alone.
                    var ownedKey = FieldTaintKey(reader, ownedToken, ownedMember.Symbol, summaries);
                    state.StoreInstanceField(owner, ownedMember.Symbol, ownedKey, valueTaint, hidesTaint: valueTaint is null && (ownerTaint is not null || state.Fields.GetValueOrDefault(ownedMember.Symbol) is not null || context.TryGetFieldTaint(ownedKey, out _)));
                }
                else if (instruction.Operand is int fieldToken && ResolveMember(reader, fieldToken) is { } member)
                {
                    var fieldKey = FieldTaintKey(reader, fieldToken, member.Symbol, summaries);
                    state.StoreField(member.Symbol, valueTaint, hidesTaint: valueTaint is null && (ownerTaint is not null || context.TryGetFieldTaint(fieldKey, out _)));
                    if (valueTaint is not null)
                    {
                        context.RecordFieldTaint(fieldKey, valueTaint);
                    }
                }
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (IsArrayElementLoad(opCode))
            {
                _ = state.Pop(); // index
                state.Push(state.Pop()); // array/reference
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (IsArrayElementStore(opCode))
            {
                FlushInstance(state, context, state.PopWithOrigin().Origin); // value
                _ = state.Pop(); // index
                _ = state.Pop(); // array
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Call || opCode == OpCodes.Callvirt || opCode == OpCodes.Newobj)
            {
                // Sanitizer-guard reasoning. `call Validator(x); brtrue.s L`, the true edge of a
                // conditional branch on a sanitizer's result is the validated path; the values
                // that fed the validator are suppressed along that edge only - by the slots they
                // were loaded from and by identity (a Release build validates a value it keeps on
                // the stack, `dup`ed, never stored). An early exit (`if (!Valid(x)) return;`) is
                // the same edge seen from the other side: everything after it is the validated
                // path. Debug builds negate (`ldc.i4.0; ceq`) and forward the result through a
                // local before branching; both are read through. A validator scoped by
                // SanitizesCategories marks the values sanitized for its categories instead.
                var guardBranch = FindSanitizerGuardBranch(instructions, instructionIndex);
                var guard = guardBranch is not null ? TryDetectSanitizerGuard(reader, instruction, instructions, instructionIndex, context, state) : null;
                // Read before the call pops its operands.
                var raised = flow.Covers(instructionIndex)
                    ? HandedToHandlers(reader, instruction, state, context, origins, instructionIndex)
                    : null;
                ProcessAssemblyCall(reader, instruction, opCode, methodInfo, origins, assemblyPath, context, state, summaries, instructions, instructionIndex, functionPointerTargets);

                if (guard is not null && guardBranch is var (branchIndex, inverted))
                {
                    flow.Raise(instructionIndex, state, worklist, raised);
                    _ = state.Pop(); // the validator's result feeds the branch (directly or via a local)
                    var branchInstruction = instructions[branchIndex];
                    var branchOnTrue = branchInstruction.OpCode == OpCodes.Brtrue || branchInstruction.OpCode == OpCodes.Brtrue_S;
                    if (inverted)
                    {
                        branchOnTrue = !branchOnTrue;
                    }

                    flow.Enqueue(branchIndex, state, worklist, refine: (successor, successorState) =>
                    {
                        var fallsThrough = successor == branchIndex + 1;
                        if (branchOnTrue ? !fallsThrough : fallsThrough)
                        {
                            guard.Apply(successorState);
                        }
                    });
                    continue;
                }

                flow.Enqueue(instructionIndex, state, worklist, raised);
                continue;
            }

            if (TryGetLdlocaIndex(opCode, instruction.Operand, out var ldlocaIndex))
            {
                state.Push(AssemblyTaint.LocalAddress(ldlocaIndex));
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (TryGetLdargaIndex(opCode, instruction.Operand, out var ldargaIndex))
            {
                state.Push(AssemblyTaint.ArgumentAddress(ldargaIndex));
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            // Reads and writes through a managed pointer, the other half of the address markers
            // above and of a by-reference parameter: `ldind`/`ldobj` load the pointee's taint,
            // `stind`/`stobj`/`cpobj`/`initobj` replace it on this path.
            if (IsIndirectLoad(opCode))
            {
                var (address, addressOrigin) = state.PopWithOrigin();
                var pointee = ByRefSlot.FromOrigin(addressOrigin) is { } slot
                    ? slot.Read(state)
                    : ResolveAddressTaint(address, state);
                state.Push(pointee);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (TryWriteThroughReference(opCode, state, TargetOf, keep))
            {
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Dup)
            {
                state.Push(state.Stack.Count > 0 ? state.Stack[^1] : null, state.TopOrigin);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Ldftn || opCode == OpCodes.Ldvirtftn)
            {
                // The pointer carries its load site as the origin, so the delegate constructor
                // that takes it can name the wrapped member. ldvirtftn consumes the object whose
                // virtual slot it reads.
                if (opCode == OpCodes.Ldvirtftn)
                {
                    _ = state.Pop();
                }

                state.Push(null, instruction.Offset);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Pop)
            {
                _ = state.Pop();
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Ret)
            {
                var (returned, returnedOrigin) = state.Stack.Count > 0 ? state.PopWithOrigin() : (null, null);
                FlushInstance(state, context, returnedOrigin);
                if (returned is { } returnTaint)
                {
                    var node = context.AddNode("Return", "return", methodInfo, assemblyPath, isSource: false, isSink: false, [], null, methodInfo.Symbol, methodInfo.ReturnType, "ret", instruction.Offset);
                    context.AddEdges(returnTaint.LastSteps, node.Id, "AssemblyReturn", methodInfo, assemblyPath, instruction.Offset, "returned value");
                }
                continue;
            }

            if (IsTaintPreservingConversion(opCode))
            {
                state.Push(state.Pop());
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (IsTaintCombiningArithmetic(opCode))
            {
                var right = state.Pop();
                var left = state.Pop();
                var operands = new[] { left, right }.Where(taint => taint is { IsAddress: false }).Cast<AssemblyTaint>().ToList();
                state.Push(CombineAssemblyTaints(operands));
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            var handed = opCode == OpCodes.Calli && flow.Covers(instructionIndex)
                ? HandedToHandlers(reader, instruction, state, context, origins, instructionIndex)
                : null;
            ApplyDefaultStackBehaviour(reader, instruction, state);
            flow.Enqueue(instructionIndex, state, worklist, handed);
        }

        context.RecordJoinLosses("IL interpreter", methodInfo.Symbol, worklist.IsCutShort, worklist.LostPlaces);
    }

    /// <summary>The taint a call may put into an exception it raises, read before the call pops its operands.</summary>
    private static AssemblyTaint? HandedToHandlers(MetadataReader reader, AssemblyInstruction instruction,
        AssemblyMethodState state, AssemblyDataFlowContext context, OperandOrigins origins, int instructionIndex) =>
        CombineAssemblyTaints(HandedOperands(reader, instruction, state.Stack,
            taint => ResolveAddressTaint(taint, state), context, origins, instructionIndex));

    /// <summary>What a call hands to its handlers, for the summary interpreter.</summary>
    private static AssemblySummaryTaint? HandedToHandlers(MetadataReader reader, AssemblyInstruction instruction,
        AssemblySummaryState state, AssemblyDataFlowContext context, OperandOrigins origins, int instructionIndex) =>
        CombineSummaryTaints(HandedOperands(reader, instruction, ReferredValues(state), taint => taint, context,
            origins, instructionIndex));

    /// <summary>
    ///     One-to-one opcodes that re-package the same value on the evaluation stack: downcasts
    ///     (<c>castclass</c>), pattern type tests (<c>isinst</c>), boxing/unboxing, array length
    ///     (<c>ldlen</c>, whose result derives from the array), numeric conversions
    ///     (<c>conv.*</c>), and the unary <c>neg</c>/<c>not</c>. Every opcode here must pop
    ///     exactly one value and push exactly one: the interpreters implement this class as
    ///     pop-then-push, and a two-operand opcode listed here (or vice versa) misaligns the
    ///     abstract stack for the rest of the basic block. Dropping the operand's taint on these
    ///     erased every object-typed dispatch from compiled-code flows - C# 15 union matching,
    ///     closed-hierarchy switches, and <c>is</c>-pattern bindings all lower to
    ///     <c>isinst</c> before reading the case payload, and `args.Length` arithmetic starts
    ///     at <c>ldlen</c>.
    /// </summary>
    private static bool IsTaintPreservingConversion(OpCode opCode) =>
        opCode == OpCodes.Castclass || opCode == OpCodes.Isinst || opCode == OpCodes.Box || opCode == OpCodes.Unbox || opCode == OpCodes.Unbox_Any ||
        opCode == OpCodes.Ldlen ||
        opCode == OpCodes.Neg || opCode == OpCodes.Not ||
        opCode == OpCodes.Conv_I1 || opCode == OpCodes.Conv_I2 || opCode == OpCodes.Conv_I4 || opCode == OpCodes.Conv_I8 ||
        opCode == OpCodes.Conv_U1 || opCode == OpCodes.Conv_U2 || opCode == OpCodes.Conv_U4 || opCode == OpCodes.Conv_U8 ||
        opCode == OpCodes.Conv_R4 || opCode == OpCodes.Conv_R8 || opCode == OpCodes.Conv_R_Un || opCode == OpCodes.Conv_I || opCode == OpCodes.Conv_U ||
        opCode == OpCodes.Conv_Ovf_I1 || opCode == OpCodes.Conv_Ovf_I2 || opCode == OpCodes.Conv_Ovf_I4 || opCode == OpCodes.Conv_Ovf_I8 ||
        opCode == OpCodes.Conv_Ovf_U1 || opCode == OpCodes.Conv_Ovf_U2 || opCode == OpCodes.Conv_Ovf_U4 || opCode == OpCodes.Conv_Ovf_U8 ||
        opCode == OpCodes.Conv_Ovf_I || opCode == OpCodes.Conv_Ovf_U ||
        opCode == OpCodes.Conv_Ovf_I1_Un || opCode == OpCodes.Conv_Ovf_I2_Un || opCode == OpCodes.Conv_Ovf_I4_Un || opCode == OpCodes.Conv_Ovf_I8_Un ||
        opCode == OpCodes.Conv_Ovf_U1_Un || opCode == OpCodes.Conv_Ovf_U2_Un || opCode == OpCodes.Conv_Ovf_U4_Un || opCode == OpCodes.Conv_Ovf_U8_Un ||
        opCode == OpCodes.Conv_Ovf_I_Un || opCode == OpCodes.Conv_Ovf_U_Un;

    /// <summary>
    ///     Two-operand arithmetic and bitwise opcodes: the result derives from both operands, so
    ///     the source walker's behavior (taint survives binary operators like `args.Length + 1`)
    ///     must be matched in IL, where `add`-family opcodes would otherwise pop both taints and
    ///     push null. Comparisons are excluded: their bool result does not carry the operand
    ///     value; unary operators live in <see cref="IsTaintPreservingConversion" />.
    /// </summary>
    private static bool IsTaintCombiningArithmetic(OpCode opCode) =>
        opCode == OpCodes.Add || opCode == OpCodes.Add_Ovf || opCode == OpCodes.Add_Ovf_Un ||
        opCode == OpCodes.Sub || opCode == OpCodes.Sub_Ovf || opCode == OpCodes.Sub_Ovf_Un ||
        opCode == OpCodes.Mul || opCode == OpCodes.Mul_Ovf || opCode == OpCodes.Mul_Ovf_Un ||
        opCode == OpCodes.Div || opCode == OpCodes.Div_Un || opCode == OpCodes.Rem || opCode == OpCodes.Rem_Un ||
        opCode == OpCodes.And || opCode == OpCodes.Or || opCode == OpCodes.Xor ||
        opCode == OpCodes.Shl || opCode == OpCodes.Shr || opCode == OpCodes.Shr_Un;

    /// <summary>
    ///     Array element loads, all of which pop (array, index) and push one value whose taint is
    ///     the array's. <c>ldelema</c> belongs here rather than with <c>ldloca</c>/<c>ldarga</c>:
    ///     it pushes the address of an element, but an element has no local or argument slot to
    ///     write back into, so the array's taint is forwarded as a value instead. A callee that
    ///     writes through it (`Deconstruct` on `items[i]`, `ref items[i]`) therefore still reads
    ///     the array's taint for that position.
    /// </summary>
    private static bool IsArrayElementLoad(OpCode opCode) =>
        opCode == OpCodes.Ldelem || opCode == OpCodes.Ldelem_I || opCode == OpCodes.Ldelem_I1 || opCode == OpCodes.Ldelem_I2 ||
        opCode == OpCodes.Ldelem_I4 || opCode == OpCodes.Ldelem_I8 || opCode == OpCodes.Ldelem_R4 || opCode == OpCodes.Ldelem_R8 ||
        opCode == OpCodes.Ldelem_Ref || opCode == OpCodes.Ldelem_U1 || opCode == OpCodes.Ldelem_U2 || opCode == OpCodes.Ldelem_U4 ||
        opCode == OpCodes.Ldelema;

    /// <summary>Array element stores, all of which pop (array, index, value) and push nothing.</summary>
    private static bool IsArrayElementStore(OpCode opCode) =>
        opCode == OpCodes.Stelem || opCode == OpCodes.Stelem_I || opCode == OpCodes.Stelem_I1 || opCode == OpCodes.Stelem_I2 ||
        opCode == OpCodes.Stelem_I4 || opCode == OpCodes.Stelem_I8 || opCode == OpCodes.Stelem_R4 || opCode == OpCodes.Stelem_R8 ||
        opCode == OpCodes.Stelem_Ref;

    /// <summary>Loads through a managed pointer: pops one address, pushes the pointee's value.</summary>
    private static bool IsIndirectLoad(OpCode opCode) =>
        opCode == OpCodes.Ldind_I || opCode == OpCodes.Ldind_I1 || opCode == OpCodes.Ldind_I2 || opCode == OpCodes.Ldind_I4 ||
        opCode == OpCodes.Ldind_I8 || opCode == OpCodes.Ldind_U1 || opCode == OpCodes.Ldind_U2 || opCode == OpCodes.Ldind_U4 ||
        opCode == OpCodes.Ldind_R4 || opCode == OpCodes.Ldind_R8 || opCode == OpCodes.Ldind_Ref || opCode == OpCodes.Ldobj;

    /// <summary>Stores through a managed pointer: pops (address, value) and writes the pointee.</summary>
    private static bool IsIndirectStore(OpCode opCode) =>
        opCode == OpCodes.Stind_I || opCode == OpCodes.Stind_I1 || opCode == OpCodes.Stind_I2 || opCode == OpCodes.Stind_I4 ||
        opCode == OpCodes.Stind_I8 || opCode == OpCodes.Stind_R4 || opCode == OpCodes.Stind_R8 || opCode == OpCodes.Stind_Ref ||
        opCode == OpCodes.Stobj;

    /// <summary>
    ///     Address markers only say where a by-ref callee reads or writes; for taint purposes the
    ///     value is the one currently in the referenced slot (`count.ToString()` receives
    ///     `ldloca count`, whose pointee carries the arithmetic taint). Non-markers pass through.
    /// </summary>
    private static AssemblyTaint? ResolveAddressTaint(AssemblyTaint? taint, AssemblyMethodState state) => taint switch
    {
        { IsAddress: true, LocalSlot: { } slot } => state.Locals.TryGetValue(slot, out var localTaint) ? localTaint : null,
        { IsAddress: true, ArgumentSlot: { } slot } => state.Arguments.TryGetValue(slot, out var argumentTaint) ? argumentTaint : null,
        _ => taint
    };

    private static void ProcessAssemblyCall(MetadataReader reader, AssemblyInstruction instruction, OpCode opCode, AssemblyMethodInfo currentMethod, OperandOrigins origins, string assemblyPath, AssemblyDataFlowContext context, AssemblyMethodState state, AssemblySummaryLookup summaries, IReadOnlyList<AssemblyInstruction> instructions, int instructionIndex, Dictionary<int, AssemblyMemberInfo>? functionPointerTargets = null)
    {
        if (instruction.Operand is not int token || ResolveMember(reader, token) is not { } member)
        {
            ApplyDefaultStackBehaviour(reader, instruction, state);
            return;
        }


        var argumentTaints = new List<AssemblyTaint?>();
        var argumentOrigins = new List<int?>();
        var targets = new List<ByRefSlot?>();
        for (var i = 0; i < member.ParameterCount; i++)
        {
            var (argument, argumentOrigin, target) = PopOperand<AssemblyTaint>(state, TargetOf);
            targets.Add(target);
            argumentTaints.Add(argument);
            argumentOrigins.Add(argumentOrigin);
        }
        argumentTaints.Reverse();
        argumentOrigins.Reverse();
        targets.Reverse();
        var (receiverTaint, receiverOrigin, receiverTarget) = member.HasThis && opCode != OpCodes.Newobj
            ? PopOperand<AssemblyTaint>(state, TargetOf)
            : (null, null, null);
        // A constructed object is a new identity (its newobj site); the constructor's stores are its state.
        if (opCode == OpCodes.Newobj)
        {
            receiverOrigin = instruction.Offset;
            foreach (var key in state.InstanceFields.Keys.Where(key => key.Origin == instruction.Offset).ToList())
            {
                state.InstanceFields.Remove(key);
            }

            // `newobj SomeDelegate(this, ldftn target)`: the wrapper is a call to the target
            // (issue #158), whose argument slots the Invoke site binds. The bound receiver
            // rides along: an instance target's `this` is the display class or object the
            // delegate was built over (the first argument), whose members hold the captured
            // state the target's reads and writes go through.
            if (functionPointerTargets is not null && argumentOrigins.Count > 0 &&
                argumentOrigins[^1] is { } pointerOrigin && functionPointerTargets.TryGetValue(pointerOrigin, out var wrapped))
            {
                var boundReceiverTaint = wrapped.HasThis && argumentTaints.Count > 0 ? argumentTaints[0] : null;
                var boundReceiverOrigin = wrapped.HasThis && argumentOrigins.Count > 0 ? argumentOrigins[0] : null;
                state.DelegateTargets[instruction.Offset] = (wrapped, boundReceiverTaint, boundReceiverOrigin);
            }
        }
        else if (member.HasThis && member.Name == "Invoke" && receiverOrigin is { } wrapperOrigin && state.DelegateTargets.TryGetValue(wrapperOrigin, out var bound) &&
                 bound.Target.ParameterCount == member.ParameterCount)
        {
            // Invoke on a delegate whose target this method built: the arguments are the
            // target's arguments, and the call site reads what the target returns. The bound
            // receiver is the target's `this`; the delegate object itself is not.
            member = bound.Target;
            receiverTaint = bound.ReceiverTaint;
            receiverOrigin = bound.ReceiverOrigin;
        }

        // Objects passed to the callee escape: what it may read of them is their stored state.
        foreach (var argumentOrigin in argumentOrigins)
        {
            FlushInstance(state, context, argumentOrigin);
        }

        var resolvedArguments = argumentTaints.Select(taint => ResolveAddressTaint(taint, state)).ToList();
        var resolvedReceiver = ResolveAddressTaint(receiverTaint, state);
        var allTaints = resolvedArguments.Concat([resolvedReceiver]).Where(taint => taint is not null).Cast<AssemblyTaint>().ToList();
        AssemblyTaint? TaintAt(int index) => index == ReceiverIndex ? resolvedReceiver : index >= 0 && index < resolvedArguments.Count ? resolvedArguments[index] : null;

        // A literal forwarded-header read (the dictionary call whose ldstr names the header)
        // outranks the generic sources: the node is proxy-derived and carries the header name.
        // TryGetValue also fills its out slot with the header value.
        if (MatchForwardedHeaderRead(reader, instructions, instructionIndex, member) is { } forwardedPattern)
        {
            var forwardedNode = context.AddNode("Source", member.Name, currentMethod, assemblyPath, isSource: true, isSink: false, [forwardedPattern], ForwardedHeaders.Category, member.Symbol, member.ContainingType, member.Symbol, instruction.Offset, member.ReferencedAssembly);
            forwardedNode.Properties[ForwardedHeaders.HeaderProperty] = ForwardedHeaders.HeaderOf(forwardedPattern)!;
            var forwardedTaint = new AssemblyTaint([forwardedNode.Id], ToTaintKinds([forwardedPattern]), []);
            WriteCallTargets(state, targets, forwardedTaint, JoinTaint);
            state.Push(forwardedTaint);
            return;
        }

        // Sources: a source API, or the getter of a property bound from the request
        // ([BindProperty], [SupplyParameterFromQuery], ...).
        var sourcePatterns = context.MatchSource(member).Concat(context.MatchPropertySource(reader, token, member)).Distinct().ToList();
        if (sourcePatterns.Count > 0)
        {
            var node = context.AddNode("Source", member.Name, currentMethod, assemblyPath, isSource: true, isSink: false, sourcePatterns, sourcePatterns.FirstOrDefault()?.Category, member.Symbol, member.ContainingType, member.Symbol, instruction.Offset, member.ReferencedAssembly);
            var sourceTaint = new AssemblyTaint([node.Id], ToTaintKinds(sourcePatterns), []);
            if (!member.ReturnsVoid || opCode == OpCodes.Newobj)
            {
                state.Push(sourceTaint, opCode == OpCodes.Newobj ? receiverOrigin : null);
            }
            return;
        }

        // Sanitizers: an unscoped one ends the flow; one scoped by SanitizesCategories (an HTML
        // encoder) keeps the value tainted but neutralized for its own sink categories, and one
        // with RemovesTaintKinds drops those kinds - the source walker's rules.
        // A call that is both (Regex.IsMatch validates its input and is a ReDoS sink for its
        // pattern) is a sink for what enters it; the sanitizer acts on what leaves it.
        var sanitizerPatterns = context.MatchSanitizer(member).ToList();
        var entering = CombineAssemblyTaints(allTaints);
        var combined = entering;
        if (sanitizerPatterns.Count > 0)
        {
            combined = sanitizerPatterns.Any(IsUnscopedSanitizer) ? null : ApplyScopedSanitizers(combined, sanitizerPatterns);
        }

        var sinkPatterns = context.MatchSink(member).ToList();
        if (sinkPatterns.Count > 0 && entering is not null)
        {
            // Only the arguments the patterns name (SinkParameters) are dangerous, when the
            // callee's parameter names resolve; a category the value was sanitized for is not.
            var dangerous = sinkPatterns.Any(pattern => pattern.SinkParameters.Count > 0)
                ? DangerousArgumentIndexes(sinkPatterns, context.ParameterNames(reader, token, member), member, opCode == OpCodes.Newobj)
                : null;
            var sinkTaint = dangerous is null ? entering : CombineAssemblyTaints(dangerous.Select(TaintAt).OfType<AssemblyTaint>().Where(taint => !taint.IsAddress));
            var livePatterns = sinkTaint is null ? [] : sinkPatterns.Where(pattern => !sinkTaint.IsSanitizedFor(pattern.Category)).ToList();
            if (livePatterns.Any(pattern => pattern.SkipInMemoryDestination) &&
                origins.MemoryStreamLoads(instructionIndex, member, DestinationParameterIndex(context.ParameterNames(reader, token, member))) is { } destinations)
            {
                livePatterns = livePatterns.Where(pattern => !pattern.SkipInMemoryDestination).ToList();
                if (resolvedReceiver is { IsAddress: false } copied)
                {
                    foreach (var destination in destinations)
                    {
                        TaintCopyDestination(reader, destination, context, state, summaries, copied);
                    }
                }
            }
            if (sinkTaint is not null && livePatterns.Count > 0)
            {
                var sinkNode = context.AddNode("Sink", member.Name, currentMethod, assemblyPath, isSource: false, isSink: true, livePatterns, livePatterns.FirstOrDefault()?.Category, member.Symbol, member.ContainingType, member.Symbol, instruction.Offset, member.ReferencedAssembly);
                context.AddEdges(sinkTaint.LastSteps, sinkNode.Id, opCode == OpCodes.Newobj ? "AssemblySinkObjectCreation" : "AssemblySinkCall", currentMethod, assemblyPath, instruction.Offset, member.Name);
                var sinkArgumentIndex = dangerous is null
                    ? resolvedArguments.FindIndex(taint => taint is not null)
                    : dangerous.Where(index => index >= 0 && resolvedArguments[index] is not null).DefaultIfEmpty(-1).First();
                context.AddSlice(sinkTaint, sinkNode, assemblyPath, livePatterns.FirstOrDefault(), GetSinkArgumentLabel(resolvedArguments, resolvedReceiver, sinkArgumentIndex), sinkArgumentIndex >= 0 ? sinkArgumentIndex : -1);
            }
        }

        // By-ref/out parameters: the callee writes through the pushed address. Compiler-generated
        // Deconstruct calls - every positional pattern, including C# 15 union and closed-hierarchy
        // switch arms and `is Positional(...)` bindings - move the receiver's payload into `out`
        // locals, so the combined taint entering the callee is stored into the addressed slots.
        // A null combined taint also writes: the callee definitely assigns the slot. Sanitizers
        // are the exception: a validator taking its argument by ref only reads it, and writing
        // the (null) sanitized taint back would erase the slot's real taint for later sinks.
        //
        // This over-approximates deliberately, and the limitation is documented for consumers:
        // IL alone does not say which parameter a callee copied into which `out` slot, so every
        // by-ref slot receives the union of the arguments and receiver. `Deconstruct` is exact
        // under that rule, while `map.TryGetValue(taintedKey, out value)` taints `value` from the
        // key. Over-tainting keeps binary flows visible; under-tainting would hide them.
        if (sanitizerPatterns.Count == 0)
        {
            WriteCallTargets(state, targets, combined, JoinTaint);
            // A struct can be constructed in place: `call .ctor` on the address of what takes it. Nothing
            // of what the slot held is left then.
            if (member.Name == ".ctor")
            {
                receiverTarget?.Write(state, CombineAssemblyTaints(resolvedArguments.OfType<AssemblyTaint>()));
            }
        }

        // The open key answers a closed-generic call site only: its symbol names an
        // instantiated shape no definition is keyed by. A non-generic call's symbol is a
        // definition's own shape, and the stripped-key answer once made one overload's
        // summary answer another's call.
        summaries.TryGetScoped(member.DeclaringAssembly, member.Symbol, IsClosedGenericCallSite(reader, token), out var summary);
        if (summary is not null)
        {
            foreach (var sources in summary.RefSources.GroupBy(write => write.Parameter, write => write.Source))
            {
                if (targets.ElementAtOrDefault(sources.Key) is { } written)
                {
                    var patterns = sources.ToList();
                    var writtenNode = context.AddNode("Source", member.Name, currentMethod, assemblyPath,
                        isSource: true, isSink: false, patterns, patterns[0].Category, member.Symbol,
                        member.ContainingType, member.Symbol, instruction.Offset, member.ReferencedAssembly);
                    writtenNode.Properties["summaryMethod"] = summary.Method;
                    var sourceTaint = new AssemblyTaint([writtenNode.Id], ToTaintKinds(patterns), []);
                    written.Write(state,
                        CombineAssemblyTaints(new[] { written.Read(state), sourceTaint }.OfType<AssemblyTaint>()));
                }
            }

            foreach (var (parameter, field) in summary.RefFields)
            {
                if (targets.ElementAtOrDefault(parameter) is { } written &&
                    CalleeFieldTaint(field, receiverOrigin, state, context, readsStoredTaint: true) is { } held)
                {
                    var callNode = context.AddNode("CallSummary", member.Name, currentMethod, assemblyPath,
                        isSource: false, isSink: false, [], null, member.Symbol, member.ContainingType,
                        member.Symbol, instruction.Offset, member.ReferencedAssembly);
                    context.AddEdges(held.LastSteps, callNode.Id, "AssemblyInterproceduralReturn", currentMethod,
                        assemblyPath, instruction.Offset, member.Name);
                    written.Write(state, JoinTaint(written.Read(state), held.Append(callNode.Id)));
                }
            }

            var destinationIsMemoryStream = summary.MemoryDestinationParameterIndexes.Any(destinationIndex =>
                origins.MemoryStreamLoads(instructionIndex, member, destinationIndex) is not null);
            foreach (var sinkParameterIndex in summary.SinkParameterIndexes)
            {
                if (destinationIsMemoryStream)
                {
                    // The callee copies into the destination this call site supplies: a
                    // MemoryStream there writes no file, so the summarized sink does not fire.
                    continue;
                }

                // An object this method created is tracked member by member (SinkFields below):
                // its constructor arguments are not the value its methods sink.
                if (sinkParameterIndex == ReceiverIndex && receiverOrigin is not null)
                {
                    continue;
                }

                var categories = summary.ParameterSinkCategories[sinkParameterIndex];
                if (TaintAt(sinkParameterIndex) is not { IsAddress: false } taint ||
                    categories.Count > 0 && categories.All(taint.IsSanitizedFor))
                {
                    continue;
                }

                var summaryPattern = new DataFlowPattern
                {
                    Target = DataFlowPatternTarget.Sink,
                    Kind = DataFlowPatternKind.Method,
                    Pattern = member.Symbol,
                    Category = categories.FirstOrDefault(category => !taint.IsSanitizedFor(category))
                               ?? "interprocedural",
                    Description = "Assembly IL sink reached through a summarized callee"
                };
                var sinkNode = context.AddNode("Sink", member.Name, currentMethod, assemblyPath, isSource: false, isSink: true, [summaryPattern], summaryPattern.Category, member.Symbol, member.ContainingType, member.Symbol, instruction.Offset, member.ReferencedAssembly);
                sinkNode.Properties["summaryMethod"] = summary.Method;
                context.AddEdges(taint.LastSteps, sinkNode.Id, "AssemblyInterproceduralSink", currentMethod, assemblyPath, instruction.Offset, member.Name);
                var label = sinkParameterIndex == ReceiverIndex ? "receiver" : $"arg{sinkParameterIndex}";
                context.AddSlice(taint, sinkNode, assemblyPath, summaryPattern, label, sinkParameterIndex);
            }

            // Members of an object this method created that the callee sinks (`r.Set(q); r.Go()`):
            // the sink is reached here, from this object's own state.
            if (receiverOrigin is { } sinkOwner)
            {
                foreach (var (field, category) in summary.SinkFields)
                {
                    if (!state.InstanceFields.TryGetValue((sinkOwner, field.Symbol), out var held) || held.Taint is not { } fieldTaint || fieldTaint.IsSanitizedFor(category))
                    {
                        continue;
                    }

                    var memberPattern = new DataFlowPattern { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = member.Symbol, Category = category, Description = "Assembly IL sink reached through a summarized callee's receiver member" };
                    var memberSink = context.AddNode("Sink", member.Name, currentMethod, assemblyPath, isSource: false, isSink: true, [memberPattern], category, member.Symbol, member.ContainingType, member.Symbol, instruction.Offset, member.ReferencedAssembly);
                    memberSink.Properties["summaryMethod"] = summary.Method;
                    memberSink.Properties["receiverMember"] = field.Symbol;
                    context.AddEdges(fieldTaint.LastSteps, memberSink.Id, "AssemblyInterproceduralSink", currentMethod, assemblyPath, instruction.Offset, member.Name);
                    context.AddSlice(fieldTaint, memberSink, assemblyPath, memberPattern, "receiver", ReceiverIndex);
                }
            }

            // Object state written by the callee (a setter, `Set(x)`): the field takes the
            // argument's taint for the rest of this method and, through the stored field taints,
            // for every method that reads it. A property setter always writes, so a clean value
            // replaces the field's taint here (`o.Command = "fixed"`).
            var isSetter = member.Name.StartsWith("set_", StringComparison.Ordinal);
            foreach (var (parameter, field) in summary.FieldStores)
            {
                var stored = TaintAt(parameter) is { IsAddress: false } value ? value : null;
                if (receiverOrigin is { } owner && field.OnReceiver)
                {
                    // The object is one this method created: its own state, strongly updated.
                    state.StoreInstanceField(owner, field.Symbol, field.Key, stored, hidesTaint: stored is null && (state.Fields.GetValueOrDefault(field.Symbol) is not null || context.TryGetFieldTaint(field.Key, out _)));
                }
                else if (stored is not null)
                {
                    state.StoreField(field.Symbol, stored, hidesTaint: false);
                    context.RecordFieldTaint(field.Key, stored);
                }
                else if (isSetter)
                {
                    state.StoreField(field.Symbol, null, hidesTaint: context.TryGetFieldTaint(field.Key, out _));
                }
            }
        }
        else if (opCode != OpCodes.Newobj && member.HasThis && sinkPatterns.Count == 0 && sanitizerPatterns.Count == 0 && IsReceiverMutator(member.Name) &&
                 CombineAssemblyTaints(resolvedArguments.OfType<AssemblyTaint>().Where(taint => !taint.IsAddress)) is { } stored)
        {
            // An opaque mutator (`psi.Arguments = q`, `list.Add(q)`, an initializer's setters):
            // the object as a whole now carries the value, wherever the receiver came from.
            TaintReceiverStorage(reader, instructions, instructionIndex, member, state, stored);
        }

        if (member.ReturnsVoid && opCode != OpCodes.Newobj)
        {
            return;
        }

        if (summary is not null)
        {
            var returnTaints = summary.ReturnParameterIndexes.Select(TaintAt).OfType<AssemblyTaint>().Where(taint => !taint.IsAddress).ToList();
            // A getter returns the field this method last stored (field-sensitive, strong
            // updates), else the field's stored taint - for an auto-property's backing field only:
            // a data holder (`job.Path`) carries what any method stored into it, while a computing
            // getter over shared state (BigInteger's magnitude) would taint every value it touches
            // and run large package bodies into the state budget.
            foreach (var field in summary.ReturnFields)
            {
                var readsStoredTaint = field.Symbol.Contains(">k__BackingField", StringComparison.Ordinal);
                if (CalleeFieldTaint(field, receiverOrigin, state, context, readsStoredTaint) is { } held)
                {
                    returnTaints.Add(held);
                }
            }

            if (summary.ReturnSources.Count > 0)
            {
                // A helper that returns a source is a source at its call site.
                var sourceNode = context.AddNode("Source", member.Name, currentMethod, assemblyPath, isSource: true, isSink: false, summary.ReturnSources, summary.ReturnSources.FirstOrDefault()?.Category, member.Symbol, member.ContainingType, member.Symbol, instruction.Offset, member.ReferencedAssembly);
                sourceNode.Properties["summaryMethod"] = summary.Method;
                returnTaints.Add(new AssemblyTaint([sourceNode.Id], ToTaintKinds(summary.ReturnSources), []));
            }

            if (returnTaints.Count > 0 && CombineAssemblyTaints(returnTaints) is { } returnCombined)
            {
                var callNode = context.AddNode("CallSummary", member.Name, currentMethod, assemblyPath, isSource: false, isSink: false, [], null, member.Symbol, member.ContainingType, member.Symbol, instruction.Offset, member.ReferencedAssembly);
                context.AddEdges(returnCombined.LastSteps, callNode.Id, "AssemblyInterproceduralReturn", currentMethod, assemblyPath, instruction.Offset, member.Name);
                state.Push(returnCombined.Append(callNode.Id), opCode == OpCodes.Newobj ? receiverOrigin : null);
                return;
            }
        }

        int? resultOrigin = opCode == OpCodes.Newobj ? receiverOrigin : null;
        if (combined is null)
        {
            state.Push(null, resultOrigin);
            return;
        }

        var passthroughPatterns = context.MatchPassthrough(member).ToList();
        if (passthroughPatterns.Count > 0 || sanitizerPatterns.Count > 0 || member.Symbol.StartsWith("System.", StringComparison.Ordinal))
        {
            var callNode = context.AddNode("Call", member.Name, currentMethod, assemblyPath, isSource: false, isSink: false, [], null, member.Symbol, member.ContainingType, member.Symbol, instruction.Offset, member.ReferencedAssembly);
            context.AddEdges(combined.LastSteps, callNode.Id, "AssemblyCallReturn", currentMethod, assemblyPath, instruction.Offset, member.Name);
            state.Push(combined.Append(callNode.Id), resultOrigin);
        }
        else
        {
            state.Push(combined, resultOrigin);
        }
    }

    private static void SetOrigin(Dictionary<int, int> origins, int slot, int? origin)
    {
        if (origin is { } value)
        {
            origins[slot] = value;
        }
        else
        {
            origins.Remove(slot);
        }
    }

    /// <summary>
    ///     An object this method created escapes (passed to a call, stored, returned, thrown): its member
    ///     taints become stored field taints every reader sees, as they were before identities.
    /// </summary>
    private static void FlushInstance(AssemblyMethodState state, AssemblyDataFlowContext context, int? origin)
    {
        if (origin is not { } escaped || state.InstanceFields.Count == 0)
        {
            return;
        }

        foreach (var ((owner, _), (taint, key)) in state.InstanceFields)
        {
            if (owner == escaped && taint is not null)
            {
                context.RecordFieldTaint(key, taint);
            }
        }
    }

    /// <summary>The value after category-scoped sanitizers: marked sanitized for their categories, minus the taint kinds they remove.</summary>
    private static AssemblyTaint? ApplyScopedSanitizers(AssemblyTaint? taint, IReadOnlyList<DataFlowPattern> sanitizerPatterns)
    {
        if (taint is null)
        {
            return null;
        }

        var removed = sanitizerPatterns.SelectMany(pattern => pattern.RemovesTaintKinds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kinds = taint.TaintKinds.Where(kind => !removed.Contains(kind)).ToList();
        if (removed.Count > 0 && kinds.Count == 0)
        {
            return null;
        }

        var sanitizedFor = (taint.SanitizedFor ?? []).Concat(sanitizerPatterns.SelectMany(pattern => pattern.SanitizesCategories)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new AssemblyTaint(taint.NodeIds, kinds, taint.FieldPaths, taint.LocalSlot, taint.ArgumentSlot,
            sanitizedFor.Count > 0 ? sanitizedFor : null)
        {
            LastSteps = taint.LastSteps
        };
    }

    /// <summary>Instance methods that store their argument into the receiver: setters and collection adds.</summary>
    private static bool IsReceiverMutator(string name) =>
        name.StartsWith("set_", StringComparison.Ordinal) || name is "Add" or "AddRange" or "Insert" or "Push" or "Enqueue" or "Append" or "AppendLine" or "TryAdd";

    /// <summary>
    ///     Taints where a call's receiver came from: the local or argument it was loaded from, or,
    ///     for an object initializer's <c>dup</c>, the original reference left on the stack.
    /// </summary>
    private static void TaintReceiverStorage(MetadataReader reader, IReadOnlyList<AssemblyInstruction> instructions, int callIndex, AssemblyMemberInfo member, AssemblyMethodState state, AssemblyTaint taint)
    {
        if (FindPusher(reader, instructions, callIndex, member.ParameterCount) is not var (pusher, depth))
        {
            return;
        }

        if (!TaintSlot(pusher, state.Locals, state.Arguments, held => CombineAssemblyTaints(new[] { held, taint }.OfType<AssemblyTaint>())) &&
            pusher.OpCode == OpCodes.Dup && depth == 0 && state.Stack.Count > 0)
        {
            state.Stack[^1] = CombineAssemblyTaints(new[] { state.Stack[^1], taint }.OfType<AssemblyTaint>().Where(value => !value.IsAddress));
        }
    }

    /// <summary>
    ///     Taints the stream a copy into memory fills, in the local, argument or field it was
    ///     loaded from: the copy is no file sink, but the stream holds the value from then on,
    ///     as the source pass has it, so the flow is reported where the stream is written out.
    /// </summary>
    private static void TaintCopyDestination(MetadataReader reader, AssemblyInstruction load, AssemblyDataFlowContext context, AssemblyMethodState state, AssemblySummaryLookup summaries, AssemblyTaint copied)
    {
        if (TaintSlot(load, state.Locals, state.Arguments, held => CombineAssemblyTaints(new[] { held, copied }.OfType<AssemblyTaint>())))
        {
            return;
        }

        if ((load.OpCode == OpCodes.Ldfld || load.OpCode == OpCodes.Ldsfld) && load.Operand is int fieldToken && ResolveMember(reader, fieldToken) is { } field)
        {
            state.StoreField(field.Symbol, CombineAssemblyTaints(new[] { state.Fields.GetValueOrDefault(field.Symbol), copied }.OfType<AssemblyTaint>()), hidesTaint: false);
            context.RecordFieldTaint(FieldTaintKey(reader, fieldToken, field.Symbol, summaries), copied);
        }
    }

    /// <summary>
    ///     The instruction that pushed the operand of a call that <paramref name="depth" /> others
    ///     lie above, and how many of those it pushed itself (a <c>dup</c> pushes two). Found by
    ///     walking back over the instructions that fed the call (bounded; any branch or
    ///     unmodelled stack effect gives up rather than guessing).
    /// </summary>
    private static (AssemblyInstruction Pusher, int Depth)? FindPusher(MetadataReader reader, IReadOnlyList<AssemblyInstruction> instructions, int callIndex, int depth)
    {
        for (var index = callIndex - 1; index >= Math.Max(0, callIndex - 32); index--)
        {
            var pusher = instructions[index];
            if (pusher.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw)
            {
                return null;
            }

            if (ScanStackEffect(reader, pusher) is not var (pop, push))
            {
                return null;
            }

            if (push > depth)
            {
                return (pusher, depth);
            }

            depth = depth - push + pop;
        }

        return null;
    }

    /// <summary>Updates the local or argument that <paramref name="load" /> reads; false when it reads neither.</summary>
    private static bool TaintSlot<T>(AssemblyInstruction load, Dictionary<int, T?> locals, Dictionary<int, T?> arguments, Func<T?, T?> update)
        where T : class
    {
        if (TryGetLdlocIndex(load.OpCode, load.Operand, out var local) || TryGetLdlocaIndex(load.OpCode, load.Operand, out local))
        {
            locals[local] = update(locals.GetValueOrDefault(local));
            return true;
        }

        if (TryGetLdargIndex(load.OpCode, load.Operand, out var argument) || TryGetLdargaIndex(load.OpCode, load.Operand, out argument))
        {
            arguments[argument] = update(arguments.GetValueOrDefault(argument));
            return true;
        }

        return false;
    }

    /// <summary>An instruction's (pop, push), calls included; null for one the receiver scan does not model.</summary>
    private static (int Pop, int Push)? ScanStackEffect(MetadataReader reader, AssemblyInstruction instruction)
    {
        var opCode = instruction.OpCode;
        if (opCode == OpCodes.Call || opCode == OpCodes.Callvirt || opCode == OpCodes.Newobj)
        {
            if (instruction.Operand is not int token || ResolveMember(reader, token) is not { } callee)
            {
                return null;
            }

            var isConstruction = opCode == OpCodes.Newobj;
            return (callee.ParameterCount + (callee.HasThis && !isConstruction ? 1 : 0), isConstruction || !callee.ReturnsVoid ? 1 : 0);
        }

        if (opCode.StackBehaviourPop == StackBehaviour.Varpop || opCode.StackBehaviourPush == StackBehaviour.Varpush)
        {
            return opCode == OpCodes.Calli ? GetStackEffect(reader, instruction) : null;
        }

        return GetStackEffect(reader, instruction);
    }

    private static string GetSinkArgumentLabel(IReadOnlyList<AssemblyTaint?> argumentTaints, AssemblyTaint? receiverTaint, int sinkArgumentIndex) =>
        sinkArgumentIndex >= 0
            ? $"arg{sinkArgumentIndex}"
            : receiverTaint is not null
                ? "receiver"
                : argumentTaints.Select((taint, index) => (taint, index)).FirstOrDefault(valueTuple => valueTuple.taint is { IsAddress: false }) is
                {
                    taint: not null
                } item
                    ? $"arg{item.index}"
                    : "tainted-value";

    private static Dictionary<int, AssemblyTaint?> SeedAssemblyParameters(MetadataReader reader, MethodDefinition method, AssemblyMethodInfo methodInfo, bool isStatic, AssemblyDataFlowContext context)
    {
        var argumentTaints = new Dictionary<int, AssemblyTaint?>();
        foreach (var parameterHandle in method.GetParameters())
        {
            var parameter = reader.GetParameter(parameterHandle);
            if (parameter.SequenceNumber == 0)
            {
                continue;
            }

            var parameterName = reader.GetString(parameter.Name);
            var ilIndex = isStatic ? parameter.SequenceNumber - 1 : parameter.SequenceNumber;
            var parameterAttributes = GetAttributeNames(reader, parameter.GetCustomAttributes()).ToList();
            var matched = ForwardedHeaderParameterSource(reader, parameter)
                .Concat(context.MatchParameterSource(parameterName, methodInfo))
                .Concat(context.MatchAttributeSource(GetAttributeNames(reader, method.GetCustomAttributes()).Concat(parameterAttributes)))
                .DistinctBy(pattern => pattern.Pattern)
                .ToList();
            var handler = context.HandlerFor(methodInfo);
            if (matched.Count == 0 && (handler is null || parameterAttributes.Any(name => name is "FromServicesAttribute" or "FromKeyedServicesAttribute") || IsInfrastructureParameterType(ReadSignatureInfo(reader, method.Signature, method.Attributes).ParameterTypes.ElementAtOrDefault(parameter.SequenceNumber - 1))))
            {
                continue;
            }

            if (handler is not null && !matched.Any(pattern => pattern.Category == "http"))
            {
                // A route handler's bound parameter (IL endpoint pass): request input, whatever
                // its name also suggests (`command`, `query`).
                matched.Insert(0, new DataFlowPattern { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Parameter, Pattern = "http-endpoint", Category = "http", Description = "HTTP endpoint handler parameter (assembly IL)" });
            }
            else if (handler is not null)
            {
                matched = [.. matched.OrderBy(pattern => pattern.Category == "http" ? 0 : 1)];
            }

            var node = context.AddNode("Source", parameterName, methodInfo, methodInfo.AssemblyPath, isSource: true, isSink: false, matched, matched.FirstOrDefault()?.Category, $"{methodInfo.Symbol}.{parameterName}", null, parameterName, 1);
            if (matched.FirstOrDefault() is { } firstPattern && ForwardedHeaders.HeaderOf(firstPattern) is { } parameterHeader)
            {
                node.Properties[ForwardedHeaders.HeaderProperty] = parameterHeader;
            }

            if (handler is not null)
            {
                node.Properties["route"] = handler.Route;
                if (!context.IsDependency(handler.ExposingAssemblyPath) || context.IsServedPackageAction(handler))
                {
                    context.ApplicationRouteSources.Add(node.Id);
                }
            }
            argumentTaints[ilIndex] = new AssemblyTaint([node.Id], ToTaintKinds(matched), []);
        }
        return argumentTaints;
    }

    /// <summary>Parameter types a route handler receives from the framework, not the request.</summary>
    private static bool IsInfrastructureParameterType(string? type) =>
        type is null || type.StartsWith("System.Threading.CancellationToken", StringComparison.Ordinal) || type.StartsWith("Microsoft.AspNetCore.Http.HttpContext", StringComparison.Ordinal) ||
        type.StartsWith("Microsoft.Extensions.Logging.ILogger", StringComparison.Ordinal) || type.StartsWith("System.Security.Claims.ClaimsPrincipal", StringComparison.Ordinal) ||
        type.EndsWith("DbContext", StringComparison.Ordinal);

    /// <summary>
    ///     A method's summary, with the receiver (<c>this</c>) as a tracked input when that fits a
    ///     state budget of its own: in a large instance method nearly every path reads <c>this</c>,
    ///     and telling those states apart can run a package body into the full budget. Such a
    ///     method is summarized again without the receiver, so it costs at most the receiver
    ///     budget more and keeps the summary (and the budget diagnostics) it had without one.
    /// </summary>
    private static AssemblyMethodSummary BuildAssemblyMethodSummary(PEReader peReader, MetadataReader reader, MethodDefinitionHandle methodHandle, MethodDefinition method, string assemblyPath, AssemblySourceMap sourceMap, AssemblyDataFlowContext context, AssemblySummaryLookup summaries)
    {
        var receiverRun = (assemblyPath, MetadataTokens.GetToken(methodHandle), IlRun.ReceiverSummary);
        if ((method.Attributes & MethodAttributes.Static) == 0 && !context.OverBudget.Contains(receiverRun))
        {
            var withReceiver = BuildAssemblyMethodSummaryCore(peReader, reader, methodHandle, method, assemblyPath, sourceMap, context, summaries, trackReceiver: true, ReceiverSummaryBudget, out var exhausted);
            if (!exhausted)
            {
                return withReceiver;
            }

            context.OverBudget.Add(receiverRun);
        }

        return BuildAssemblyMethodSummaryCore(peReader, reader, methodHandle, method, assemblyPath, sourceMap, context, summaries, trackReceiver: false, SummaryBudget, out _);
    }

    private static AssemblyMethodSummary BuildAssemblyMethodSummaryCore(PEReader peReader, MetadataReader reader, MethodDefinitionHandle methodHandle, MethodDefinition method, string assemblyPath, AssemblySourceMap sourceMap, AssemblyDataFlowContext context, AssemblySummaryLookup summaries, bool trackReceiver, int budget, out bool exhausted)
    {
        exhausted = false;
        var methodInfo = BuildMethodInfo(reader, methodHandle, method, assemblyPath, sourceMap);
        var summary = new AssemblyMethodSummary(methodInfo.Symbol);
        if (IlMethodBody.Read(peReader, method) is not { } body)
        {
            return summary;
        }

        var instructions = DecodeInstructions(body.GetILReader()).ToList();
        if (instructions.Count == 0)
        {
            return summary;
        }

        var instructionIndexByOffset = instructions.Select((instruction, index) => (instruction.Offset, index))
            .GroupBy(item => item.Offset)
            .ToDictionary(group => group.Key, group => group.First().index);
        var exceptionRegions = body.ExceptionRegions.ToList();
        var origins = new OperandOrigins(reader, method, body, instructions, instructionIndexByOffset);
        var ownDelegate = SummaryOwnDelegate.For(instructions, reader);
        var fieldsReadBack = FieldsReadBack(instructions);

        var isStatic = (method.Attributes & MethodAttributes.Static) != 0;
        var argumentTaints = new Dictionary<int, AssemblySummaryTaint?>();
        foreach (var parameterHandle in method.GetParameters())
        {
            var parameter = reader.GetParameter(parameterHandle);
            if (parameter.SequenceNumber == 0) continue;
            var ilIndex = isStatic ? parameter.SequenceNumber - 1 : parameter.SequenceNumber;
            argumentTaints[ilIndex] = new AssemblySummaryTaint([parameter.SequenceNumber - 1]);
        }

        // The receiver: a getter returns, and a setter stores into, the state of `this`.
        if (!isStatic && trackReceiver)
        {
            argumentTaints[0] = new AssemblySummaryTaint([ReceiverIndex]);
        }

        var byRefArguments = ByRefArguments(reader, method);
        Func<AssemblySummaryTaint?, AssemblySummaryTaint?, AssemblySummaryTaint?>? keep =
            byRefArguments.Count > 0 && RetainsReferences(reader, instructions) ? JoinTaint : null;

        var returnsDecisionOnly = methodInfo.ReturnType == "bool";

        var flow = new IlControlFlow<AssemblySummaryState, AssemblySummaryTaint>(instructions, instructionIndexByOffset, exceptionRegions);
        var worklist = new IlWorklist<AssemblySummaryState, AssemblySummaryTaint>(
            () => IlJoinPoints(instructions, instructionIndexByOffset, exceptionRegions), context.Spend);
        var visits = new Dictionary<string, int>(StringComparer.Ordinal);
        var initialState = new AssemblySummaryState([], [], argumentTaints);
        SeedByRefOrigins(initialState.ArgumentOrigins, byRefArguments);
        var run = (assemblyPath, MetadataTokens.GetToken(methodHandle), IlRun.Summary);
        if (!trackReceiver && context.OverBudget.Contains(run))
        {
            JoinStates();
        }
        else
        {
            worklist.Enqueue((0, initialState.Clone()));
        }

        while (worklist.TryDequeue(out var instructionIndex, out var state))
        {
            if (instructionIndex < 0 || instructionIndex >= instructions.Count) continue;
            var visitKey = worklist.IsJoining ? string.Empty : $"{instructionIndex}:{state.Signature()}";
            visits.TryGetValue(visitKey, out var visitCount);
            if (!worklist.IsJoining && visits.Count > budget)
            {
                // The receiver attempt is abandoned for the receiver-less summary. That one is
                // finished with joined states, where the receiver costs no states, so it is tracked
                // again.
                if (trackReceiver)
                {
                    exhausted = true;
                    return summary;
                }

                context.OverBudget.Add(run);
                JoinStates();
                continue;
            }

            if (!worklist.IsJoining)
            {
                if (visitCount >= 2) continue;
                visits[visitKey] = visitCount + 1;
            }

            // No copy: the queued state is this step's alone (see IlControlFlow.Enqueue).
            var instruction = instructions[instructionIndex];
            var opCode = instruction.OpCode;

            if (opCode == OpCodes.Throw || opCode == OpCodes.Rethrow)
            {
                var thrownTaint = opCode == OpCodes.Throw ? state.Pop() : flow.Rethrown(instructionIndex, state);
                flow.Enqueue(instructionIndex, state, worklist, thrownTaint);
                continue;
            }

            if (TryGetLdargIndex(opCode, instruction.Operand, out var ldargIndex))
            {
                state.Push(state.Arguments.TryGetValue(ldargIndex, out var taint) ? taint : null,
                    state.ArgumentOrigins.TryGetValue(ldargIndex, out var argumentOrigin) ? argumentOrigin : null);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (TryGetStargIndex(opCode, instruction.Operand, out var stargIndex))
            {
                var (storedArgument, storedArgumentOrigin) = state.PopWithOrigin();
                state.Arguments[stargIndex] = storedArgument;
                SetOrigin(state.ArgumentOrigins, stargIndex, storedArgumentOrigin);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (TryGetLdlocIndex(opCode, instruction.Operand, out var ldlocIndex))
            {
                state.Push(state.Locals.TryGetValue(ldlocIndex, out var taint) ? taint : null,
                    state.LocalOrigins.TryGetValue(ldlocIndex, out var localOrigin) ? localOrigin : null);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (TryGetStlocIndex(opCode, instruction.Operand, out var stlocIndex))
            {
                var (storedLocal, storedLocalOrigin) = state.PopWithOrigin();
                SetOrigin(state.LocalOrigins, stlocIndex, storedLocalOrigin);
                state.Locals[stlocIndex] = storedLocal;
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Ldftn || opCode == OpCodes.Ldvirtftn)
            {
                // The pointer carries its load site as the origin, so the delegate constructor
                // that takes it can be marked as this method's own construction.
                if (opCode == OpCodes.Ldvirtftn)
                {
                    _ = state.Pop();
                }

                state.Push(null, instruction.Offset);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            // The address of a local or a value parameter is a reference origin without a value:
            // whoever reads through it takes what the slot holds then, and a write reaches the slot.
            if (TryGetLdlocaIndex(opCode, instruction.Operand, out var ldlocaIndex))
            {
                state.Push(null, new ByRefSlot(false, ldlocaIndex).Origin);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (TryGetLdargaIndex(opCode, instruction.Operand, out var ldargaIndex))
            {
                state.Push(null, new ByRefSlot(true, ldargaIndex).Origin);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            // A `ref` or `in` parameter holds the taint of what it points at, as in the body
            // interpreter, so a read through it keeps that taint.
            if (IsIndirectLoad(opCode))
            {
                var (address, addressOrigin) = state.PopWithOrigin();
                state.Push(ByRefSlot.FromOrigin(addressOrigin) is { } slot ? slot.Read(state) : address);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (TryWriteThroughReference(opCode, state, SummaryTargetOf, keep))
            {
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (IsArrayElementLoad(opCode))
            {
                _ = state.Pop();
                state.Push(state.Pop());
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            // A new array gets an identity of its own (an untainted taint object) so that a store
            // into one copy of the reference - the dup of an array initializer, a local - reaches
            // every copy: `return new[] { arg }` returns the argument's taint. Until issue #78
            // fixed the generic `stelem` stack effect, the operands a store left on the stack made
            // such returns come out tainted by accident.
            if (opCode == OpCodes.Newarr)
            {
                _ = state.Pop(); // length
                state.Push(new AssemblySummaryTaint([]));
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (IsArrayElementStore(opCode))
            {
                var value = state.Pop();
                _ = state.Pop(); // index
                var array = state.Pop();
                if (array is not null && value is { IsEmpty: false } && CombineSummaryTaints([array, value]) is { } stored)
                {
                    state.Replace(array, stored);
                }
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            // Object state: a read is summarized as the field it reads (plus the instance, which
            // the body pass also falls back to), a store of a parameter as a field store, so a
            // caller replays `Set(x)` then `Go()` and `o.Command = x` then `o.Command`.
            if (opCode == OpCodes.Ldfld || opCode == OpCodes.Ldsfld)
            {
                var (instance, instanceOrigin) = opCode == OpCodes.Ldfld ? state.PopWithOrigin() : (null, null);
                instance = ReadHeld(state, instance, instanceOrigin);
                var isShared = opCode == OpCodes.Ldsfld;
                var read = instruction.Operand is int readToken && ResolveMember(reader, readToken) is { } readField
                    ? new AssemblySummaryTaint([], [new AssemblyFieldRef(FieldTaintKey(reader, readToken, readField.Symbol, summaries), readField.Symbol, instance?.ParameterIndexes.Contains(ReceiverIndex) == true)])
                    : null;
                // What this method stored there on the way is the value too.
                var kept = instruction.Operand is int keptToken ? state.StoredFields.GetValueOrDefault(StoredFieldKey(keptToken, isShared, instance)) : null;
                state.Push(CombineSummaryTaints(new[] { instance, read, kept }.OfType<AssemblySummaryTaint>()));
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Stfld || opCode == OpCodes.Stsfld)
            {
                var stored = state.Pop();
                var (owner, ownerOrigin) = opCode == OpCodes.Stfld ? state.PopWithOrigin() : (null, null);
                owner = ReadHeld(state, owner, ownerOrigin);
                if (instruction.Operand is int keptToken && fieldsReadBack.Contains(keptToken))
                {
                    // The field of another object of the type may hold what an earlier store left.
                    var key = StoredFieldKey(keptToken, opCode == OpCodes.Stsfld, owner);
                    state.StoredFields[key] =
                        key > 0 ? stored : JoinTaint(state.StoredFields.GetValueOrDefault(key), stored);
                }

                if (stored is { ParameterIndexes.Count: > 0 } && instruction.Operand is int storeToken && ResolveMember(reader, storeToken) is { } storeField)
                {
                    var field = new AssemblyFieldRef(FieldTaintKey(reader, storeToken, storeField.Symbol, summaries), storeField.Symbol, owner?.ParameterIndexes.Contains(ReceiverIndex) == true);
                    foreach (var index in stored.ParameterIndexes)
                    {
                        summary.AddFieldStore(index, field);
                    }
                }

                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Call || opCode == OpCodes.Callvirt || opCode == OpCodes.Newobj)
            {
                var raised = flow.Covers(instructionIndex)
                    ? HandedToHandlers(reader, instruction, state, context, origins, instructionIndex)
                    : null;
                ProcessAssemblySummaryCall(reader, instruction, opCode, origins, context, state, summaries, summary, ownDelegate, instructions, instructionIndex);
                flow.Enqueue(instructionIndex, state, worklist, raised);
                continue;
            }

            if (opCode == OpCodes.Dup)
            {
                state.Push(state.Stack.Count > 0 ? state.Stack[^1] : null, state.TopOrigin);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Pop)
            {
                _ = state.Pop();
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (opCode == OpCodes.Ret)
            {
                RecordRefWrites(state, summary, byRefArguments, hasThis: !isStatic);
                if (state.Stack.Count > 0 && state.Pop() is { } returnTaint)
                {
                    foreach (var index in returnTaint.ParameterIndexes)
                    {
                        summary.AddReturnParameter(index);
                    }

                    foreach (var field in returnTaint.Fields ?? [])
                    {
                        summary.AddReturnField(field);
                    }

                    // A bool is a decision about the source, not the source (as in source mode).
                    if (!returnsDecisionOnly)
                    {
                        foreach (var pattern in returnTaint.Sources ?? [])
                        {
                            summary.AddReturnSource(pattern);
                        }
                    }
                }
                continue;
            }

            if (IsTaintPreservingConversion(opCode))
            {
                // The same object: a cast keeps the delegate this method built.
                var (converted, convertedOrigin) = state.PopWithOrigin();
                state.Push(converted, convertedOrigin);
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            if (IsTaintCombiningArithmetic(opCode))
            {
                var right = state.Pop();
                var left = state.Pop();
                state.Push(CombineSummaryTaints(new[] { left, right }.OfType<AssemblySummaryTaint>()));
                flow.Enqueue(instructionIndex, state, worklist);
                continue;
            }

            var handed = opCode == OpCodes.Calli && flow.Covers(instructionIndex)
                ? HandedToHandlers(reader, instruction, state, context, origins, instructionIndex)
                : null;
            ApplyDefaultSummaryStackBehaviour(reader, instruction, state);
            flow.Enqueue(instructionIndex, state, worklist, handed);
        }

        context.RecordJoinLosses("IL summary interpreter", methodInfo.Symbol, worklist.IsCutShort,
            worklist.LostPlaces);

        return summary;

        // Joined states cost nothing extra for the receiver, so it is tracked again.
        void JoinStates()
        {
            if (!isStatic) initialState.Arguments[0] = new AssemblySummaryTaint([ReceiverIndex]);
            worklist.JoinFrom(initialState);
        }
    }

    /// <summary>The metadata tokens of the fields a body both stores and loads.</summary>
    private static HashSet<int> FieldsReadBack(List<AssemblyInstruction> instructions)
    {
        var loaded = instructions.Where(load => load.OpCode == OpCodes.Ldfld || load.OpCode == OpCodes.Ldsfld)
            .Select(load => load.Operand).OfType<int>().ToHashSet();
        return instructions.Where(store => store.OpCode == OpCodes.Stfld || store.OpCode == OpCodes.Stsfld)
            .Select(store => store.Operand).OfType<int>().Where(loaded.Contains).ToHashSet();
    }

    /// <summary>
    ///     Where a body keeps what it stored in a field: under the token for a static field and a field of
    ///     its own receiver, and under the negated token for the fields of all other objects together.
    /// </summary>
    private static int StoredFieldKey(int token, bool isStatic, AssemblySummaryTaint? owner) =>
        isStatic || owner is { ParameterIndexes: [ReceiverIndex], Fields: null or [], Sources: null or [] }
            ? token
            : -token;

    private static void ProcessAssemblySummaryCall(MetadataReader reader, AssemblyInstruction instruction, OpCode opCode, OperandOrigins origins, AssemblyDataFlowContext context, AssemblySummaryState state, AssemblySummaryLookup summaries, AssemblyMethodSummary currentSummary, SummaryOwnDelegate? ownDelegate, IReadOnlyList<AssemblyInstruction> instructions, int instructionIndex)
    {
        if (instruction.Operand is not int token || ResolveMember(reader, token) is not { } member)
        {
            ApplyDefaultSummaryStackBehaviour(reader, instruction, state);
            return;
        }

        var argumentTaints = new List<AssemblySummaryTaint?>();
        var argumentOrigins = new List<int?>();
        var targets = new List<ByRefSlot?>();
        for (var i = 0; i < member.ParameterCount; i++)
        {
            var (argument, argumentOrigin, target) = PopOperand<AssemblySummaryTaint>(state, SummaryTargetOf);
            targets.Add(target);
            argumentTaints.Add(argument);
            argumentOrigins.Add(argumentOrigin);
        }
        argumentTaints.Reverse();
        argumentOrigins.Reverse();
        targets.Reverse();
        AssemblySummaryTaint? receiverTaint;
        int? receiverOrigin;
        ByRefSlot? receiverTarget = null;
        if (opCode == OpCodes.Newobj)
        {
            // A constructed object is a new identity: its construction site is the origin.
            receiverOrigin = instruction.Offset;
            ownDelegate?.MarkConstruction(reader, token, instruction.Offset, argumentOrigins, state);

            receiverTaint = null;
        }
        else
        {
            (receiverTaint, receiverOrigin, receiverTarget) =
                member.HasThis ? PopOperand<AssemblySummaryTaint>(state, SummaryTargetOf) : (null, null, null);
        }

        // The delegate object is dropped as the receiver when the Invoke is rewritten; the
        // target never sees it as its own.
        if (ownDelegate?.Rewrites(member, opCode, receiverOrigin, state) is { } delegateTarget)
        {
            member = delegateTarget;
            receiverTaint = null;
            receiverOrigin = null;
        }
        AssemblySummaryTaint? TaintAt(int index) => index == ReceiverIndex ? receiverTaint : index >= 0 && index < argumentTaints.Count ? argumentTaints[index] : null;

        // A helper that returns a source: the caller's value is the source.
        var sourcePatterns = context.MatchSource(member).Concat(context.MatchPropertySource(reader, token, member)).Distinct().ToList();
        var resultOrigin = opCode == OpCodes.Newobj ? receiverOrigin : null;
        if (sourcePatterns.Count > 0)
        {
            if (!member.ReturnsVoid || opCode == OpCodes.Newobj)
            {
                state.Push(new AssemblySummaryTaint([], Sources: sourcePatterns), resultOrigin);
            }

            return;
        }

        var sanitizerPatterns = context.MatchSanitizer(member).ToList();
        var entering = CombineSummaryTaints(argumentTaints.Concat([receiverTaint]).OfType<AssemblySummaryTaint>());
        var combined = sanitizerPatterns.Any(IsUnscopedSanitizer) ? null : entering;

        var sinkPatterns = context.MatchSink(member).ToList();
        if (sinkPatterns.Count > 0 && entering is not null)
        {
            var parameterNames = context.ParameterNames(reader, token, member);
            var destinationIndex = DestinationParameterIndex(parameterNames);
            if (sinkPatterns.Any(pattern => pattern.SkipInMemoryDestination) && destinationIndex >= 0)
            {
                if (origins.MemoryStreamLoads(instructionIndex, member, destinationIndex) is { } destinations)
                {
                    sinkPatterns = sinkPatterns.Where(pattern => !pattern.SkipInMemoryDestination).ToList();
                    if (receiverTaint is { } copied)
                    {
                        foreach (var destination in destinations)
                        {
                            TaintSlot(destination, state.Locals, state.Arguments, held => CombineSummaryTaints(new[] { held, copied }.OfType<AssemblySummaryTaint>()));
                        }

                        foreach (var field in TaintAt(destinationIndex)?.Fields ?? [])
                        {
                            foreach (var parameterIndex in copied.ParameterIndexes)
                            {
                                currentSummary.AddFieldStore(parameterIndex, field);
                            }
                        }
                    }
                }
                else if (TaintAt(destinationIndex) is { } destinationTaint)
                {
                    foreach (var parameterIndex in destinationTaint.ParameterIndexes)
                    {
                        currentSummary.AddMemoryDestinationParameter(parameterIndex);
                    }
                }
            }

            var dangerous = sinkPatterns.Any(pattern => pattern.SinkParameters.Count > 0)
                ? DangerousArgumentIndexes(sinkPatterns, parameterNames, member, opCode == OpCodes.Newobj)
                : null;
            var sinkTaint = dangerous is null ? entering : CombineSummaryTaints(dangerous.Select(TaintAt).OfType<AssemblySummaryTaint>());
            if (sinkTaint is not null && sinkPatterns.Count > 0)
            {
                currentSummary.AddSinks(sinkTaint.ParameterIndexes, sinkPatterns
                    .Select(pattern => pattern.Category).OfType<string>()
                    .Where(category => !string.IsNullOrWhiteSpace(category)));
                foreach (var field in (sinkTaint.Fields ?? []).Where(field => field.OnReceiver))
                {
                    currentSummary.AddSinkField(field, RankedCategory(sinkPatterns) ?? "interprocedural");
                }
            }
        }

        // What the callee may write, by the rule of the body interpreter: every slot it takes by
        // reference holds what entered the call, and a struct can be constructed in place.
        if (sanitizerPatterns.Count == 0)
        {
            // With nothing tainted in the call a slot keeps what it holds, which may be an array made here.
            if (combined is { IsEmpty: false })
            {
                WriteCallTargets(state, targets, combined, JoinTaint);
            }

            if (member.Name == ".ctor")
            {
                receiverTarget?.Write(state, CombineSummaryTaints(argumentTaints.OfType<AssemblySummaryTaint>()));
            }
        }

        if (summaries.TryGetScoped(member.DeclaringAssembly, member.Symbol, IsClosedGenericCallSite(reader, token),
                out var calleeSummary) && calleeSummary is not null)
        {
            foreach (var (parameter, source) in calleeSummary.RefSources)
            {
                if (targets.ElementAtOrDefault(parameter) is { } written)
                {
                    var sourceTaint = new AssemblySummaryTaint([], Sources: [source]);
                    written.Write(state,
                        CombineSummaryTaints(new[] { written.Read(state), sourceTaint }
                            .OfType<AssemblySummaryTaint>()));
                }
            }

            WriteRefFields(calleeSummary, targets, state,
                isOwnReceiver: TaintAt(ReceiverIndex)?.ParameterIndexes.Contains(ReceiverIndex) == true);

            foreach (var sinkParameterIndex in calleeSummary.SinkParameterIndexes)
            {
                if (calleeSummary.MemoryDestinationParameterIndexes.Any(destinationIndex =>
                        origins.MemoryStreamLoads(instructionIndex, member, destinationIndex) is not null))
                {
                    continue;
                }

                if (TaintAt(sinkParameterIndex) is not { } taint) continue;
                currentSummary.AddSinks(taint.ParameterIndexes,
                    calleeSummary.ParameterSinkCategories[sinkParameterIndex]);
            }

            // A callee on this same receiver sinks its members: so does this method.
            if (TaintAt(ReceiverIndex)?.ParameterIndexes.Contains(ReceiverIndex) == true)
            {
                foreach (var (field, category) in calleeSummary.SinkFields) currentSummary.AddSinkField(field, category);
            }

            // A helper that stores its argument stores the caller's parameter (transitive setters).
            foreach (var (parameter, field) in calleeSummary.FieldStores)
            {
                foreach (var index in TaintAt(parameter)?.ParameterIndexes ?? [])
                {
                    currentSummary.AddFieldStore(index, field);
                }
            }
        }

        if (member.ReturnsVoid && opCode != OpCodes.Newobj) return;

        if (calleeSummary is not null)
        {
            var returnTaints = calleeSummary.ReturnParameterIndexes.Select(TaintAt).OfType<AssemblySummaryTaint>().ToList();
            if (calleeSummary.ReturnFields.Count > 0) returnTaints.Add(new AssemblySummaryTaint([], [.. calleeSummary.ReturnFields]));
            if (calleeSummary.ReturnSources.Count > 0) returnTaints.Add(new AssemblySummaryTaint([], Sources: [.. calleeSummary.ReturnSources]));
            state.Push(CombineSummaryTaints(returnTaints), resultOrigin);
            return;
        }

        if (member.ReturnType == "bool")
        {
            // A decision about the value, not the value.
            state.Push(null, resultOrigin);
            return;
        }

        var passthroughPatterns = context.MatchPassthrough(member).ToList();
        state.Push(passthroughPatterns.Count > 0 || member.Symbol.StartsWith("System.", StringComparison.Ordinal) ? combined : null, resultOrigin);
    }

    /// <summary>
    ///     Whether the constructed type is a delegate: every delegate type's constructor takes
    ///     (object, native int) and the runtime refuses any other shape, so the constructor's
    ///     own signature says delegate or not without opening the referenced assemblies.
    /// </summary>
    private static bool IsDelegateConstructor(MetadataReader reader, int token)
    {
        try
        {
            var handle = MetadataTokens.EntityHandle(token);
            var signature = handle.Kind switch
            {
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)handle).Signature,
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)handle).Signature,
                _ => default
            };
            if (signature.IsNil)
            {
                return false;
            }

            var blob = reader.GetBlobReader(signature);
            if (blob.RemainingBytes == 0)
            {
                return false;
            }

            var header = blob.ReadByte();
            if ((header & 0x10) != 0 && blob.RemainingBytes > 0)
            {
                _ = blob.ReadCompressedInteger(); // generic parameter count
            }

            var parameterCount = blob.RemainingBytes > 0 ? blob.ReadCompressedInteger() : 0;
            if (parameterCount != 2 || blob.RemainingBytes < 3)
            {
                return false;
            }

            _ = blob.ReadCompressedInteger(); // return type: void
            return blob.ReadByte() == 0x1c && blob.ReadByte() == 0x18; // (object, native int)
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>A sanitizer that neutralizes every sink: no taint kinds removed and no sink categories named.</summary>
    private static bool IsUnscopedSanitizer(DataFlowPattern pattern) => pattern.RemovesTaintKinds.Count == 0 && pattern.SanitizesCategories.Count == 0;

    /// <summary>
    ///     Whether a call site names a closed generic shape: a method specification, or a member
    ///     reference whose parent is a type specification (the instantiated shape of a generic
    ///     type). Such a symbol names no definition's own key, which is what the open key
    ///     bridge is for; every other call site answers exactly or not at all.
    /// </summary>
    private static bool IsClosedGenericCallSite(MetadataReader reader, int token)
    {
        var handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            return true;
        }

        return handle.Kind == HandleKind.MemberReference &&
               reader.GetMemberReference((MemberReferenceHandle)handle).Parent.Kind == HandleKind.TypeSpecification;
    }

    /// <summary>The index of a copy call's destination parameter (<see cref="IsCopyDestination" />) in <paramref name="parameterNames" />, or -1.</summary>
    private static int DestinationParameterIndex(string[]? parameterNames) =>
        parameterNames is null ? -1 : Array.FindIndex(parameterNames, IsCopyDestination);

    /// <summary>
    ///     Where the operands of a body's calls come from and what metadata declares them to be,
    ///     which the copy sinks' destination rule asks. The body's signatures and the table of
    ///     where control arrives from are decoded when first asked for: few bodies hold such a copy.
    /// </summary>
    private sealed partial class OperandOrigins(MetadataReader reader, MethodDefinition method, MethodBodyBlock body, IReadOnlyList<AssemblyInstruction> instructions, IReadOnlyDictionary<int, int> instructionIndexByOffset)
    {
        /// <summary>
        ///     Stack positions a walk follows before it gives up, unless its caller says otherwise: inspected IL is
        ///     untrusted, and the arms of an argument are short.
        /// </summary>
        private const int MaxPositionsFollowed = 64;

        private List<string>? _localTypes;
        private AssemblySignatureInfo? _signature;
        private ILookup<int, int>? _arrivals;

        /// <summary>
        ///     Whether every instruction that may have pushed the operand at <paramref name="at" />
        ///     boxes a type <paramref name="boxesPlainValue" /> accepts or loads a <c>string</c>.
        /// </summary>
        public bool PushesPlainValue(int at, int depth, Func<int, bool> boxesPlainValue) =>
            EveryPusher(at, depth, load => load.OpCode == OpCodes.Box
                ? load.Operand is int token && boxesPlainValue(token)
                : load.OpCode == OpCodes.Ldstr || StaticTypeOf(load) == "string");

        private bool EveryPusher(int at, int depth, Func<AssemblyInstruction, bool> accepts,
            int maxPositions = MaxPositionsFollowed)
        {
            try
            {
                return Pushers(at, depth, maxPositions) is { Count: > 0 } loads && loads.All(accepts);
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException
                                           or ArgumentOutOfRangeException or InvalidCastException)
            {
                return false;
            }
        }

        /// <summary>
        ///     The instructions that may have loaded a call's argument when each of them loads what
        ///     is statically a <c>System.IO.MemoryStream</c>, or null, which keeps a copy's sink. An
        ///     argument chosen by a conditional has a load in every arm. The source pass judges a
        ///     copy's destination by its static type as well, so a built tree reports no copy that
        ///     the source pass left out.
        /// </summary>
        public IReadOnlyList<AssemblyInstruction>? MemoryStreamLoads(int callIndex, AssemblyMemberInfo member, int argumentIndex)
        {
            if (argumentIndex < 0 || argumentIndex >= member.ParameterCount)
            {
                return null;
            }

            try
            {
                var loads = Pushers(callIndex, member.ParameterCount - 1 - argumentIndex);
                return loads is { Count: > 0 } && loads.All(load => StaticTypeOf(load) == "System.IO.MemoryStream") ? loads : null;
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentOutOfRangeException or InvalidCastException)
            {
                return null;
            }
        }

        /// <summary>
        ///     The instructions that may have pushed the operand of the instruction at
        ///     <paramref name="at" /> that <paramref name="depth" /> others lie above, over every
        ///     path that runs into it. Null when a path gives no answer: it is longer than the walk
        ///     follows, it starts where nothing pushed the operand (a handler's entry) or it holds a
        ///     stack effect the receiver scan does not model.
        /// </summary>
        private List<AssemblyInstruction>? Pushers(int at, int depth, int maxPositions = MaxPositionsFollowed)
        {
            var pushers = new List<AssemblyInstruction>();
            var followed = new HashSet<(int At, int Depth)>();
            var pending = new Stack<(int At, int Depth)>([(at, depth)]);
            while (pending.TryPop(out var operand))
            {
                if (!followed.Add(operand))
                {
                    continue;
                }

                var arrivals = ArrivalsAt(operand.At);
                if (arrivals.Count == 0 || followed.Count > maxPositions)
                {
                    return null;
                }

                foreach (var index in arrivals)
                {
                    var previous = instructions[index];
                    if (previous.OpCode == OpCodes.Leave || previous.OpCode == OpCodes.Leave_S || ScanStackEffect(reader, previous) is not var (pop, push))
                    {
                        return null;
                    }

                    if (push <= operand.Depth)
                    {
                        pending.Push((index, operand.Depth - push + pop));
                    }
                    else if (previous.OpCode == OpCodes.Dup)
                    {
                        pending.Push((index, 0));
                    }
                    else
                    {
                        pushers.Add(previous);
                    }
                }
            }

            return pushers;
        }

        /// <summary>The instructions control arrives from at the instruction at <paramref name="index" />, exception handling aside.</summary>
        private List<int> ArrivalsAt(int index) =>
            (_arrivals ??= instructions
                .SelectMany((instruction, from) => NormalSuccessors(from, instructions, instructionIndexByOffset).Select(successor => (Index: successor, From: from)))
                .ToLookup(arrival => arrival.Index, arrival => arrival.From))[index].ToList();

        /// <summary>
        ///     The type that metadata declares for what an instruction loads: a local's, a
        ///     parameter's or a field's, a call's return type, or the type a construction or a cast
        ///     names.
        /// </summary>
        private string? StaticTypeOf(AssemblyInstruction load) => StaticTypeOf(load, 0);

        private string? StaticTypeOf(AssemblyInstruction load, int depth)
        {
            if (TryGetLdlocIndex(load.OpCode, load.Operand, out var local))
            {
                return (_localTypes ??= IlSignatureTypes.LocalTypes(reader, body.LocalSignature, SignatureStyle)).ElementAtOrDefault(local);
            }

            if (TryGetLdargIndex(load.OpCode, load.Operand, out var argument))
            {
                _signature ??= ReadSignatureInfo(reader, method.Signature, method.Attributes);
                return _signature.ParameterTypes.ElementAtOrDefault(_signature.HasThis ? argument - 1 : argument);
            }

            // An element, or what a by-reference operand points at: the static type of the array
            // or the reference that was loaded from, less one level.
            if (load.OpCode == OpCodes.Ldelem_Ref)
            {
                var arrayType = CommonStaticType(load, 1, depth);
                return arrayType is not null && arrayType.EndsWith("[]", StringComparison.Ordinal) ? arrayType[..^2] : null;
            }

            if (load.OpCode == OpCodes.Ldind_Ref)
            {
                var referenceType = CommonStaticType(load, 0, depth);
                return referenceType is not null && referenceType.EndsWith('&') ? referenceType[..^1] : null;
            }

            if (load.Operand is not int token)
            {
                return null;
            }

            if (load.OpCode == OpCodes.Ldelem)
            {
                return ResolveMemberParent(reader, MetadataTokens.EntityHandle(token));
            }

            if (load.OpCode == OpCodes.Ldelema)
            {
                return ResolveMemberParent(reader, MetadataTokens.EntityHandle(token)) + "&";
            }

            if (load.OpCode == OpCodes.Ldfld || load.OpCode == OpCodes.Ldsfld)
            {
                var handle = MetadataTokens.EntityHandle(token);
                return Instantiate(FieldTypeName(reader, handle), handle.Kind == HandleKind.MemberReference ? TypeArgumentsOf(reader.GetMemberReference((MemberReferenceHandle)handle).Parent) : [], []);
            }

            if (load.OpCode == OpCodes.Castclass || load.OpCode == OpCodes.Isinst)
            {
                return ResolveMemberParent(reader, MetadataTokens.EntityHandle(token));
            }

            if (load.OpCode == OpCodes.Newobj)
            {
                return ResolveMember(reader, token)?.ContainingType;
            }

            if (load.OpCode != OpCodes.Call && load.OpCode != OpCodes.Callvirt)
            {
                return null;
            }

            // A call's declared return type names the type parameters of its class or its method
            // when the callee is generic: the instance the call site names answers them.
            var returnType = ResolveMember(reader, token)?.ReturnType;
            var callee = MetadataTokens.EntityHandle(token);
            IReadOnlyList<string> methodArguments = [];
            if (callee.Kind == HandleKind.MethodSpecification)
            {
                var specification = reader.GetMethodSpecification((MethodSpecificationHandle)callee);
                methodArguments = IlSignatureTypes.MethodSpecificationArguments(reader, specification.Signature, SignatureStyle);
                callee = specification.Method;
            }

            var classArguments = callee.Kind == HandleKind.MemberReference ? TypeArgumentsOf(reader.GetMemberReference((MemberReferenceHandle)callee).Parent) : [];
            return Instantiate(returnType, classArguments, methodArguments);
        }

        /// <summary>The one static type every instruction that may have pushed the operand <paramref name="operandDepth" /> below the top of what <paramref name="load" /> consumes agrees on, or null.</summary>
        private string? CommonStaticType(AssemblyInstruction load, int operandDepth, int depth)
        {
            if (depth >= MaxTypeDepth || !instructionIndexByOffset.TryGetValue(load.Offset, out var index))
            {
                return null;
            }

            var pushers = Pushers(index, operandDepth);
            if (pushers is not { Count: > 0 })
            {
                return null;
            }

            var types = pushers.Select(pusher => StaticTypeOf(pusher, depth + 1)).Distinct(StringComparer.Ordinal).ToList();
            return types is [{ } only] ? only : null;
        }

        /// <summary>Nested loads one static type follows (an element of an element of a parameter's array is two).</summary>
        private const int MaxTypeDepth = 8;

        /// <summary>The type arguments a generic instance names, when <paramref name="parent" /> is the type specification of one; empty for any other parent.</summary>
        private IReadOnlyList<string> TypeArgumentsOf(EntityHandle parent)
        {
            if (parent.Kind != HandleKind.TypeSpecification)
            {
                return [];
            }

            try
            {
                var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                if (blob.RemainingBytes == 0 || blob.ReadByte() != 0x15)
                {
                    return [];
                }

                _ = IlSignatureTypes.Read(reader, ref blob, SignatureStyle);
                var count = blob.RemainingBytes > 0 ? blob.ReadCompressedInteger() : 0;
                var arguments = new List<string>();
                for (var i = 0; i < count && blob.RemainingBytes > 0; i++)
                {
                    arguments.Add(IlSignatureTypes.Read(reader, ref blob, SignatureStyle));
                }

                return arguments;
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentOutOfRangeException)
            {
                return [];
            }
        }

        /// <summary>A declared type with its leading type-parameter reference (<c>!0</c> of a class, <c>!!0</c> of a method) replaced by the argument the call site names, keeping a <c>&amp;</c> or <c>[]</c> suffix; any other type, or a parameter with no argument, as it is.</summary>
        private static string? Instantiate(string? type, IReadOnlyList<string> classArguments, IReadOnlyList<string> methodArguments)
        {
            if (type is null || type.Length < 2 || type[0] != '!')
            {
                return type;
            }

            var isMethod = type.StartsWith("!!", StringComparison.Ordinal);
            var digits = type.Skip(isMethod ? 2 : 1).TakeWhile(char.IsDigit).Count();
            if (digits == 0 || !int.TryParse(type.AsSpan(isMethod ? 2 : 1, digits), out var position))
            {
                return type;
            }

            var arguments = isMethod ? methodArguments : classArguments;
            return position < arguments.Count ? arguments[position] + type[((isMethod ? 2 : 1) + digits)..] : type;
        }
    }

    private static string? FieldTypeName(MetadataReader reader, EntityHandle field)
    {
        var blob = reader.GetBlobReader(field.Kind switch
        {
            HandleKind.FieldDefinition => reader.GetFieldDefinition((FieldDefinitionHandle)field).Signature,
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)field).Signature,
            _ => default
        });
        if (blob.RemainingBytes == 0 || blob.ReadSignatureHeader().Kind != SignatureKind.Field)
        {
            return null;
        }

        return ReadSignatureType(reader, ref blob);
    }

    /// <summary>
    ///     The argument positions (<see cref="ReceiverIndex" /> for the receiver) a sink call is
    ///     dangerous in, from the matched patterns' <see cref="DataFlowPattern.SinkParameters" />;
    ///     null when every argument is (a pattern names none, or the callee's parameter names
    ///     cannot be resolved, which keeps the flow rather than hiding it).
    /// </summary>
    private static List<int>? DangerousArgumentIndexes(IReadOnlyList<DataFlowPattern> sinkPatterns, string[]? parameterNames, AssemblyMemberInfo member, bool isConstruction)
    {
        if (sinkPatterns.Any(pattern => pattern.SinkParameters.Count == 0) || parameterNames is null || parameterNames.Length != member.ParameterCount)
        {
            return null;
        }

        var names = sinkPatterns.SelectMany(pattern => pattern.SinkParameters).ToHashSet(StringComparer.Ordinal);
        var indexes = new List<int>();
        if (names.Contains("this") && member.HasThis && !isConstruction)
        {
            indexes.Add(ReceiverIndex);
        }

        for (var index = 0; index < parameterNames.Length; index++)
        {
            if (names.Contains(parameterNames[index]))
            {
                indexes.Add(index);
            }
        }

        return indexes;
    }

    private static AssemblyMethodInfo BuildMethodInfo(MetadataReader reader, MethodDefinitionHandle methodHandle, MethodDefinition method, string assemblyPath, AssemblySourceMap? sourceMap = null)
    {
        var declaringType = reader.GetTypeDefinition(method.GetDeclaringType());
        var typeName = GetFullTypeName(reader, declaringType);
        var methodName = reader.GetString(method.Name);
        var signature = ReadSignatureInfo(reader, method.Signature, method.Attributes);
        var normalizedMethodName = methodName;
        var symbol = BuildAssemblyMethodSymbol(typeName, normalizedMethodName, signature.ParameterTypes, signature.ReturnsVoid, signature.ReturnType, methodName);

        var metadataToken = MetadataTokens.GetToken(methodHandle);
        return new AssemblyMethodInfo(symbol, methodName, typeName, GetNamespace(typeName), Path.GetFileNameWithoutExtension(assemblyPath), signature.ReturnType, assemblyPath, metadataToken, sourceMap?.GetLocations(metadataToken) ?? []);
    }

    private static string DescribeMethod(MetadataReader reader, MethodDefinitionHandle methodHandle, MethodDefinition method)
    {
        try
        {
            return BuildMethodInfo(reader, methodHandle, method, string.Empty).Symbol;
        }
        catch
        {
            return $"method:{MetadataTokens.GetToken(methodHandle):x8}";
        }
    }

    /// <summary>
    ///     A literal forwarded-header read from IL: a header-dictionary call
    ///     (<c>IHeaderDictionary</c>'s indexer or TryGetValue, <c>NameValueCollection</c>'s
    ///     Get/GetValues, the ServerVariables indexer) whose argument is an <c>ldstr</c> naming a
    ///     forwarded header and whose receiver chain comes from the request side
    ///     (<c>HttpRequest.get_Headers</c>/<c>get_ServerVariables</c>; the response's get_Headers
    ///     rejects it). The interpreters keep no constant stack, so the literal is found by a
    ///     bounded backward scan: the shapes the compilers emit put the ldstr within three
    ///     instructions of the call with only the receiver and out-argument loads between, and a
    ///     receiver the window cannot trace back to HttpRequest is not a request-side read (the
    ///     source walker's property-chain gate rejects the same shapes).
    /// </summary>
    private static DataFlowPattern? MatchForwardedHeaderRead(MetadataReader reader, IReadOnlyList<AssemblyInstruction> instructions, int callIndex, AssemblyMemberInfo member)
    {
        if (member.Name is not ("get_Item" or "TryGetValue" or "Get" or "GetValues") ||
            member.ContainingType is not ("Microsoft.AspNetCore.Http.IHeaderDictionary" or "Microsoft.AspNetCore.Http.HeaderDictionary" or "System.Collections.Specialized.NameValueCollection"))
        {
            return null;
        }

        string? header = null;
        var receiverFromRequest = false;
        for (var index = callIndex - 1; index >= 0 && index >= callIndex - 4; index--)
        {
            var instruction = instructions[index];
            if (instruction.OpCode == OpCodes.Ldstr && instruction.Operand is int userStringToken)
            {
                if (header is null && ForwardedHeaders.HeaderName(reader.GetUserString(MetadataTokens.UserStringHandle(userStringToken))) is { } name)
                {
                    header = name;
                    continue;
                }

                return null;
            }

            if (instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt)
            {
                var producer = instruction.Operand is int calleeToken ? ResolveMember(reader, calleeToken) : null;
                // ForwardedHeadersDefaults.XForwardedForHeaderName stands in for the literal: the
                // getter is a static call in the ldstr's place, so the scan keeps going past it.
                if (header is null && producer is not null && ForwardedHeaders.DefaultsHeaderName(producer.ContainingType, producer.Name) is { } defaultsName)
                {
                    header = defaultsName;
                    continue;
                }

                if (producer is not null &&
                    producer.Name is "get_Headers" or "get_ServerVariables" &&
                    producer.ContainingType.EndsWith(".HttpRequest", StringComparison.Ordinal))
                {
                    receiverFromRequest = true;
                }

                break;
            }
        }

        return header is not null && receiverFromRequest ? ForwardedHeaders.SourcePattern(header) : null;
    }

    private static AssemblyMemberInfo? ResolveMember(MetadataReader reader, int metadataToken)
    {
        var handle = MetadataTokens.EntityHandle(metadataToken);
        return handle.Kind switch
        {
            HandleKind.MemberReference => ResolveMemberReference(reader, (MemberReferenceHandle)handle),
            HandleKind.MethodDefinition => ResolveMethodDefinition(reader, (MethodDefinitionHandle)handle),
            HandleKind.MethodSpecification => ResolveMethodSpecification(reader, (MethodSpecificationHandle)handle),
            HandleKind.FieldDefinition => ResolveFieldDefinition(reader, (FieldDefinitionHandle)handle),
            _ => null
        };
    }

    private static IEnumerable<string> GetAttributeNames(MetadataReader reader, CustomAttributeHandleCollection attributes)
    {
        foreach (var attributeHandle in attributes)
        {
            var attribute = reader.GetCustomAttribute(attributeHandle);
            EntityHandle constructor = attribute.Constructor;
            EntityHandle parent = constructor.Kind switch
            {
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
                _ => default
            };
            var name = parent.Kind switch
            {
                HandleKind.TypeReference => GetFullTypeName(reader, reader.GetTypeReference((TypeReferenceHandle)parent)),
                HandleKind.TypeDefinition => GetFullTypeName(reader, reader.GetTypeDefinition((TypeDefinitionHandle)parent)),
                _ => string.Empty
            };
            if (!string.IsNullOrWhiteSpace(name))
            {
                yield return name;
                var simpleName = name.Split('.').LastOrDefault();
                if (!string.IsNullOrWhiteSpace(simpleName)) yield return simpleName;
            }
        }
    }

    /// <summary>
    ///     A <c>[FromHeader(Name = "X-Forwarded-For")]</c> parameter from metadata: the attribute
    ///     value blob is decoded far enough to read the Name argument, and only the framework's
    ///     own <c>Microsoft.AspNetCore.Mvc.FromHeaderAttribute</c> counts. Yields at most one
    ///     pattern, ahead of the name/attribute matches, so the parameter is proxy-derived.
    /// </summary>
    private static IEnumerable<DataFlowPattern> ForwardedHeaderParameterSource(MetadataReader reader, System.Reflection.Metadata.Parameter parameter)
    {
        foreach (var attributeHandle in parameter.GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(attributeHandle);
            if (attribute.Constructor.Kind is not (HandleKind.MemberReference or HandleKind.MethodDefinition))
            {
                continue;
            }

            EntityHandle parent = attribute.Constructor.Kind == HandleKind.MemberReference
                ? reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent
                : reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType();
            if (ParameterAttributeTypeName(reader, parent) is not "Microsoft.AspNetCore.Mvc.FromHeaderAttribute")
            {
                continue;
            }

            string? literal = null;
            try
            {
                var value = attribute.DecodeValue(AssemblyEndpointAnalyzer.StringTypeProvider.Instance);
                literal = value.NamedArguments.FirstOrDefault(argument => argument.Name == "Name").Value as string ??
                          value.FixedArguments.Select(argument => argument.Value).OfType<string>().FirstOrDefault();
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                // An argument type this decoder cannot see: no header name, no pattern.
            }

            if (literal is not null && ForwardedHeaders.HeaderName(literal) is { } headerName)
            {
                yield return ForwardedHeaders.SourcePattern(headerName);
            }
        }
    }

    private static string? ParameterAttributeTypeName(MetadataReader reader, EntityHandle parent)
    {
        var name = parent.Kind switch
        {
            HandleKind.TypeReference => GetFullTypeName(reader, reader.GetTypeReference((TypeReferenceHandle)parent)),
            HandleKind.TypeDefinition => GetFullTypeName(reader, reader.GetTypeDefinition((TypeDefinitionHandle)parent)),
            _ => null
        };
        return name;
    }

    private static AssemblyMemberInfo ResolveMemberReference(MetadataReader reader, MemberReferenceHandle handle)
    {
        var member = reader.GetMemberReference(handle);
        var name = reader.GetString(member.Name);
        if (IsFieldReference(reader, member.Signature))
        {
            // A field reference names its field the way the definition does (issue #158): the
            // full declaring chain, open over the instance's arguments, so a stored taint and
            // the read that waits for it meet across a nested or generic type. A method
            // reference keeps its rendering, which the reach keys and summaries compare.
            var containingType = DependencyReachIndex.QualifiedContainingType(reader, MetadataTokens.GetToken(handle))
                ?? ResolveMemberParent(reader, member.Parent);
            return new AssemblyMemberInfo($"{containingType}.{name}", name, containingType, 0, false, false, string.Empty, ReferencedAssembly: ReferencedAssemblyName(reader, member.Parent), DeclaringAssembly: DeclaringAssemblyName(reader, member.Parent));
        }

        var parentType = ResolveMemberParent(reader, member.Parent);
        var signature = ReadSignatureInfo(reader, member.Signature, null);
        var symbol = BuildAssemblyMethodSymbol(parentType, name, signature.ParameterTypes, signature.ReturnsVoid, signature.ReturnType, name);
        return new AssemblyMemberInfo(symbol, name, parentType, signature.ParameterCount, signature.HasThis, signature.ReturnsVoid, signature.ReturnType, signature.ParameterTypes, ReferencedAssemblyName(reader, member.Parent), DeclaringAssemblyName(reader, member.Parent));
    }

    /// <summary>Whether a member reference's signature has the field calling convention (0x06).</summary>
    private static bool IsFieldReference(MetadataReader reader, BlobHandle signatureHandle)
    {
        try
        {
            var blob = reader.GetBlobReader(signatureHandle);
            return blob.RemainingBytes > 0 && blob.ReadByte() == 0x06;
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    ///     The assembly reference a member's parent type resolves to, as a display name with its
    ///     version (<c>System.Net.Http, Version=8.0.0.0</c>); null for the analyzed assembly's own
    ///     types and shapes with no assembly scope.
    /// </summary>
    private static string? ReferencedAssemblyName(MetadataReader reader, EntityHandle parent)
    {
        for (var depth = 0; depth < 64; depth++)
        {
            switch (parent.Kind)
            {
                case HandleKind.TypeSpecification:
                    var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                    {
                        return null;
                    }

                    blob.ReadSignatureTypeCode();
                    parent = blob.ReadTypeHandle();
                    continue;
                case HandleKind.TypeReference:
                    var scope = reader.GetTypeReference((TypeReferenceHandle)parent).ResolutionScope;
                    if (scope.Kind == HandleKind.TypeReference)
                    {
                        parent = scope;
                        continue;
                    }

                    if (scope.Kind != HandleKind.AssemblyReference)
                    {
                        return null;
                    }

                    var assemblyReference = reader.GetAssemblyReference((AssemblyReferenceHandle)scope);
                    return string.Create(CultureInfo.InvariantCulture, $"{reader.GetString(assemblyReference.Name)}, Version={assemblyReference.Version}");
                default:
                    return null;
            }
        }

        return null;
    }

    /// <summary>
    ///     The key a stored field taint is kept under: the simple name of the assembly that declares
    ///     the field, then its symbol. A symbol alone (<c>&lt;&gt;c.&lt;&gt;9__0_0</c>, the cached
    ///     lambda field every C# assembly declares) named one field in every assembly of the tree,
    ///     so a taint stored in one package's lambda cache flowed into an unrelated package's. A
    ///     field of another assembly is keyed by the assembly its type reference names, followed
    ///     along the analyzed assemblies' type forwarders
    ///     (<see cref="AssemblySummaryLookup.ResolveForwardedType" />), so the writer's and the
    ///     reader's keys still meet (<c>Lib.Settings.Template</c>), also when a facade swap put a
    ///     forwarding copy of the referenced assembly beside the app.
    /// </summary>
    private static string FieldTaintKey(MetadataReader reader, int fieldToken, string symbol, AssemblySummaryLookup forwarders)
    {
        var handle = MetadataTokens.EntityHandle(fieldToken);
        var scope = handle.Kind switch
        {
            HandleKind.FieldDefinition => OwnAssemblyName(reader),
            HandleKind.MemberReference => ReferencedTypeScope(reader, reader.GetMemberReference((MemberReferenceHandle)handle).Parent) is { } referenced
                ? referenced.TypeFullName is { } typeFullName ? forwarders.ResolveForwardedType(referenced.Assembly, typeFullName) : referenced.Assembly
                : null,
            _ => null
        };
        return $"{scope}\u001f{symbol}";
    }

    /// <summary>
    ///     The assembly a member reference's parent type names, with the full name of its
    ///     outermost type when that type comes from an assembly reference (null for the analyzed
    ///     assembly's own types, which no forwarder moves). A nested type reference is scoped by
    ///     its enclosing type, so the walk climbs to the outermost one; it is iterative and
    ///     bounded by <see cref="DependencyReachIndex.MaxNestingDepth" />, which also ends a
    ///     scope cycle in damaged metadata.
    /// </summary>
    private static (string Assembly, string? TypeFullName)? ReferencedTypeScope(MetadataReader reader, EntityHandle parent)
    {
        for (var depth = 0; depth < DependencyReachIndex.MaxNestingDepth; depth++)
        {
            switch (parent.Kind)
            {
                case HandleKind.TypeDefinition:
                    return (OwnAssemblyName(reader), null);
                case HandleKind.TypeSpecification:
                    // A generic instance: the scope of the generic type it instantiates.
                    var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                    {
                        return null;
                    }

                    blob.ReadSignatureTypeCode();
                    parent = blob.ReadTypeHandle();
                    continue;
                case HandleKind.TypeReference:
                    var reference = reader.GetTypeReference((TypeReferenceHandle)parent);
                    var scope = reference.ResolutionScope;
                    switch (scope.Kind)
                    {
                        case HandleKind.AssemblyReference:
                            return (reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name),
                                TypeForwarding.FullName(reader.GetString(reference.Namespace), reader.GetString(reference.Name)));
                        case HandleKind.TypeReference:
                            parent = scope;
                            continue;
                        case HandleKind.ModuleDefinition:
                        case HandleKind.ModuleReference:
                            return (OwnAssemblyName(reader), null);
                        default:
                            return null;
                    }
                default:
                    return null;
            }
        }

        return null;
    }

    private static string OwnAssemblyName(MetadataReader reader) =>
        reader.IsAssembly ? reader.GetString(reader.GetAssemblyDefinition().Name) : reader.GetString(reader.GetModuleDefinition().Name);

    /// <summary>The assembly a member reference's parent type lives in; the analyzed assembly for its own types.</summary>
    private static string? DeclaringAssemblyName(MetadataReader reader, EntityHandle parent)
    {
        for (var depth = 0; depth < 64; depth++)
        {
            switch (parent.Kind)
            {
                case HandleKind.TypeDefinition:
                    return OwnAssemblyName(reader);
                case HandleKind.TypeSpecification:
                    // A generic instance: the scope of the generic type it instantiates.
                    var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                    {
                        return null;
                    }

                    blob.ReadSignatureTypeCode();
                    parent = blob.ReadTypeHandle();
                    continue;
                case HandleKind.TypeReference:
                    var scope = reader.GetTypeReference((TypeReferenceHandle)parent).ResolutionScope;
                    switch (scope.Kind)
                    {
                        case HandleKind.AssemblyReference:
                            return reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
                        case HandleKind.TypeReference:
                            // A nested type: its enclosing type's scope.
                            parent = scope;
                            continue;
                        case HandleKind.ModuleDefinition:
                        case HandleKind.ModuleReference:
                            return OwnAssemblyName(reader);
                        default:
                            return null;
                    }
                default:
                    return null;
            }
        }

        return null;
    }

    private static string BuildAssemblyMethodSymbol(string containingType, string methodName, IReadOnlyList<string> parameterTypes, bool returnsVoid, string returnType, string originalMethodName)
    {
        var symbol = $"{containingType}.{methodName}({string.Join(',', parameterTypes)})";
        if (!returnsVoid && originalMethodName != ".ctor" && originalMethodName != ".cctor")
        {
            symbol += $":{returnType}";
        }
        return symbol;
    }

    private static AssemblyMemberInfo ResolveMethodDefinition(MetadataReader reader, MethodDefinitionHandle handle)
    {
        var method = reader.GetMethodDefinition(handle);
        var info = BuildMethodInfo(reader, handle, method, string.Empty);
        var signature = ReadSignatureInfo(reader, method.Signature, method.Attributes);
        return new AssemblyMemberInfo(info.Symbol, info.Name, info.ContainingType, signature.ParameterCount, signature.HasThis, signature.ReturnsVoid, signature.ReturnType, DeclaringAssembly: OwnAssemblyName(reader));
    }

    private static AssemblyMemberInfo? ResolveMethodSpecification(MetadataReader reader, MethodSpecificationHandle handle)
    {
        var specification = reader.GetMethodSpecification(handle);
        if (specification.Method.Kind is HandleKind.MemberReference or HandleKind.MethodDefinition)
        {
            if (ResolveMember(reader, MetadataTokens.GetToken(specification.Method)) is not { } member)
            {
                return null;
            }

            var genericArguments = ReadMethodSpecificationArguments(reader, specification.Signature);
            if (genericArguments.Count == 0)
            {
                return member;
            }

            var genericName = member.Name.Contains('<', StringComparison.Ordinal) ? member.Name : $"{member.Name}<{string.Join(',', genericArguments)}>";
            return member with { Symbol = member.Symbol.Replace($".{member.Name}(", $".{genericName}(", StringComparison.Ordinal), Name = genericName };
        }
        return null;
    }

    private static AssemblyMemberInfo ResolveFieldDefinition(MetadataReader reader, FieldDefinitionHandle handle)
    {
        var field = reader.GetFieldDefinition(handle);
        var name = reader.GetString(field.Name);
        // The declaring type is named by its full nesting chain, open over a generic
        // instance's arguments (issue #158): a reference leg that names a nested type by its
        // own name alone met every other assembly member of that simple name's stored taint,
        // and a reference through a closed generic instance never met the definition at all.
        var containingType = DependencyReachIndex.QualifiedContainingType(reader, MetadataTokens.GetToken(handle))
            ?? GetFullTypeName(reader, reader.GetTypeDefinition(field.GetDeclaringType()));
        return new AssemblyMemberInfo($"{containingType}.{name}", name, containingType, 0, false, false, string.Empty);
    }

    private static string ResolveMemberParent(MetadataReader reader, EntityHandle parent) => parent.Kind switch
    {
        HandleKind.TypeReference => GetFullTypeName(reader, reader.GetTypeReference((TypeReferenceHandle)parent)),
        HandleKind.TypeDefinition => GetFullTypeName(reader, reader.GetTypeDefinition((TypeDefinitionHandle)parent)),
        HandleKind.TypeSpecification => DecodeTypeSpecification(reader, (TypeSpecificationHandle)parent),
        HandleKind.MethodDefinition => BuildMethodInfo(reader, (MethodDefinitionHandle)parent, reader.GetMethodDefinition((MethodDefinitionHandle)parent), string.Empty).ContainingType,
        _ => string.Empty
    };

    private static string DecodeTypeSpecification(MetadataReader reader, TypeSpecificationHandle handle)
    {
        try
        {
            var blob = reader.GetBlobReader(reader.GetTypeSpecification(handle).Signature);
            return ReadSignatureType(reader, ref blob);
        }
        catch
        {
            return "<type-spec>";
        }
    }

    private static string GetFullTypeName(MetadataReader reader, TypeReference type)
    {
        var ns = reader.GetString(type.Namespace);
        var name = reader.GetString(type.Name);
        return string.IsNullOrWhiteSpace(ns) ? name : $"{ns}.{name}";
    }

    private static string GetFullTypeName(MetadataReader reader, TypeDefinition type)
    {
        var ns = reader.GetString(type.Namespace);
        var name = reader.GetString(type.Name);
        return string.IsNullOrWhiteSpace(ns) ? name : $"{ns}.{name}";
    }

    private static AssemblySignatureInfo ReadSignatureInfo(MetadataReader reader, BlobHandle signatureHandle, MethodAttributes? attributes)
    {
        try
        {
            var blob = reader.GetBlobReader(signatureHandle);
            if (blob.Length == 0)
            {
                return new AssemblySignatureInfo(0, false, true, "void", []);
            }

            var header = blob.ReadByte();
            if ((header & 0x10) != 0 && blob.RemainingBytes > 0)
            {
                _ = blob.ReadCompressedInteger();
            }

            var parameterCount = blob.RemainingBytes > 0 ? blob.ReadCompressedInteger() : 0;
            var returnType = blob.RemainingBytes > 0 ? ReadSignatureType(reader, ref blob) : "void";
            var parameterTypes = new List<string>();
            for (var index = 0; index < parameterCount && blob.RemainingBytes > 0; index++)
            {
                parameterTypes.Add(ReadSignatureType(reader, ref blob));
            }
            while (parameterTypes.Count < parameterCount)
            {
                parameterTypes.Add("?");
            }
            var returnsVoid = string.Equals(returnType, "void", StringComparison.OrdinalIgnoreCase);
            var hasThis = attributes.HasValue ? (attributes.Value & MethodAttributes.Static) == 0 : (header & 0x20) != 0;
            return new AssemblySignatureInfo(parameterCount, hasThis, returnsVoid, returnType, parameterTypes);
        }
        catch
        {
            return new AssemblySignatureInfo(0, false, false, string.Empty, []);
        }
    }

    /// <summary>
    ///     How this pass renders signature types (<see cref="IlSignatureTypes" />): a type by its
    ///     namespace and name, an element type without a C# keyword by its type code, and a
    ///     truncated class or by-reference element without reading past the blob.
    /// </summary>
    private static readonly IlSignatureTypes.Style SignatureStyle = new(
        (reader, handle) => handle.Kind == HandleKind.TypeDefinition
            ? GetFullTypeName(reader, reader.GetTypeDefinition((TypeDefinitionHandle)handle))
            : GetFullTypeName(reader, reader.GetTypeReference((TypeReferenceHandle)handle)),
        element => element.ToString(),
        Lenient: true);

    private static string ReadSignatureType(MetadataReader reader, ref BlobReader blob) => IlSignatureTypes.Read(reader, ref blob, SignatureStyle);

    private static string ResolveTypeDefOrRef(MetadataReader reader, int codedIndex) => IlSignatureTypes.ResolveTypeDefOrRef(reader, codedIndex, SignatureStyle);

    private static List<string> ReadMethodSpecificationArguments(MetadataReader reader, BlobHandle signatureHandle) =>
        IlSignatureTypes.MethodSpecificationArguments(reader, signatureHandle, SignatureStyle);

    private static IEnumerable<AssemblyInstruction> DecodeInstructions(BlobReader ilReader)
    {
        int? constrained = null;
        while (ilReader.RemainingBytes > 0)
        {
            var offset = ilReader.Offset;
            var first = ilReader.ReadByte();
            OpCode opCode;
            if (first == 0xfe)
            {
                if (ilReader.RemainingBytes == 0)
                {
                    yield break;
                }
                var second = ilReader.ReadByte();
                if (!MultiByteOpCodes.TryGetValue(unchecked((short)(0xfe00 | second)), out opCode))
                {
                    yield break;
                }
            }
            else
            {
                if (!SingleByteOpCodes.TryGetValue(first, out opCode))
                {
                    yield break;
                }
            }

            object? operand;
            try
            {
                operand = opCode.OperandType switch
                {
                    OperandType.InlineNone => null,
                    OperandType.ShortInlineI => opCode == OpCodes.Ldc_I4_S ? ilReader.ReadSByte() : ilReader.ReadByte(),
                    OperandType.InlineI => ilReader.ReadInt32(),
                    OperandType.InlineI8 => ilReader.ReadInt64(),
                    OperandType.ShortInlineR => ilReader.ReadSingle(),
                    OperandType.InlineR => ilReader.ReadDouble(),
                    OperandType.ShortInlineBrTarget => ilReader.ReadSByte(),
                    OperandType.InlineBrTarget => ilReader.ReadInt32(),
                    OperandType.ShortInlineVar => ilReader.ReadByte(),
                    OperandType.InlineVar => (int)ilReader.ReadUInt16(),
                    OperandType.InlineSwitch => ReadSwitchOperand(ref ilReader),
                    OperandType.InlineString or OperandType.InlineSig or OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok => ilReader.ReadInt32(),
                    _ => null
                };
            }
            catch (BadImageFormatException)
            {
                yield break;
            }

            yield return new AssemblyInstruction(offset, ilReader.Offset, opCode, operand, constrained);
            constrained = opCode == OpCodes.Constrained ? operand as int? : null;
        }
    }

    private static int[] ReadSwitchOperand(ref BlobReader reader)
    {
        if (reader.RemainingBytes < sizeof(int))
        {
            throw new BadImageFormatException("Switch operand is missing its target count.");
        }

        var count = reader.ReadInt32();
        if (count < 0 || count > MaxSwitchTargets || count > reader.RemainingBytes / sizeof(int))
        {
            throw new BadImageFormatException("Switch operand target count is invalid or truncated.");
        }

        var targets = new int[count];
        for (var i = 0; i < count; i++)
        {
            targets[i] = reader.ReadInt32();
        }
        return targets;
    }

    private static bool IsConditionalBranch(OpCode opCode) =>
        opCode == OpCodes.Brtrue || opCode == OpCodes.Brtrue_S || opCode == OpCodes.Brfalse || opCode == OpCodes.Brfalse_S;

    /// <summary>
    ///     Finds the conditional branch that consumes a sanitizer call's result: directly
    ///     (`call; brXX`), negated (`call; ldc.i4.0; ceq; brXX`, a Debug build's `!Valid(x)`), and
    ///     either through a Debug-build local forward (`stloc.X; ldloc.X`). Returns the branch's
    ///     instruction index and whether the result was negated, or null when no branch consumes it.
    /// </summary>
    private static (int Index, bool Inverted)? FindSanitizerGuardBranch(IReadOnlyList<AssemblyInstruction> instructions, int callIndex)
    {
        var index = callIndex + 1;
        var inverted = false;
        if (index + 1 < instructions.Count && IsLdcI4Zero(instructions[index]) && instructions[index + 1].OpCode == OpCodes.Ceq)
        {
            inverted = true;
            index += 2;
        }

        if (index + 1 < instructions.Count &&
            TryGetStlocIndex(instructions[index].OpCode, instructions[index].Operand, out var storedIndex) &&
            TryGetLdlocIndex(instructions[index + 1].OpCode, instructions[index + 1].Operand, out var loadedIndex) &&
            storedIndex == loadedIndex)
        {
            index += 2;
        }

        return index < instructions.Count && IsConditionalBranch(instructions[index].OpCode) ? (index, inverted) : null;
    }

    private static bool IsLdcI4Zero(AssemblyInstruction instruction) =>
        instruction.OpCode == OpCodes.Ldc_I4_0 || (instruction.OpCode == OpCodes.Ldc_I4_S && instruction.Operand is sbyte or byte && Convert.ToInt32(instruction.Operand, CultureInfo.InvariantCulture) == 0);

    /// <summary>What a validated branch does to the values that fed the validator.</summary>
    private sealed class SanitizerGuard(List<(bool IsArgument, int SlotIndex)> slots, List<AssemblyTaint> values, List<string>? categories)
    {
        public void Apply(AssemblyMethodState state)
        {
            AssemblyTaint? Guarded(AssemblyTaint? taint) =>
                taint is null || categories is null ? null : ApplyScopedSanitizers(taint, [new DataFlowPattern { Pattern = "guard", SanitizesCategories = categories }]);

            foreach (var (isArgument, slotIndex) in slots)
            {
                if (isArgument)
                {
                    state.Arguments[slotIndex] = Guarded(state.Arguments.GetValueOrDefault(slotIndex));
                }
                else
                {
                    state.Locals[slotIndex] = Guarded(state.Locals.GetValueOrDefault(slotIndex));
                }
            }

            foreach (var value in values)
            {
                for (var index = 0; index < state.Stack.Count; index++)
                {
                    if (ReferenceEquals(state.Stack[index], value)) state.Stack[index] = Guarded(value);
                }

                foreach (var slot in state.Locals.Where(pair => ReferenceEquals(pair.Value, value)).Select(pair => pair.Key).ToList()) state.Locals[slot] = Guarded(value);
                foreach (var slot in state.Arguments.Where(pair => ReferenceEquals(pair.Value, value)).Select(pair => pair.Key).ToList()) state.Arguments[slot] = Guarded(value);
            }
        }
    }

    /// <summary>
    ///     When a call's target matches a sanitizer pattern and the call result is consumed by an
    ///     immediately following conditional branch, recover which local/argument slots fed the
    ///     validator. A bounded forward stack simulation over the instructions before the call; any
    ///     opcode outside the whitelist yields no guard rather than a wrong one.
    /// </summary>
    private static SanitizerGuard? TryDetectSanitizerGuard(MetadataReader reader, AssemblyInstruction instruction, IReadOnlyList<AssemblyInstruction> instructions, int instructionIndex, AssemblyDataFlowContext context, AssemblyMethodState state)
    {
        if (instruction.Operand is not int token || ResolveMember(reader, token) is not { } member)
        {
            return null;
        }

        var sanitizers = context.MatchSanitizer(member).ToList();
        if (sanitizers.Count == 0)
        {
            return null;
        }

        // The values about to be passed (receiver included), by identity, as they sit on the stack.
        var operandCount = member.ParameterCount + (member.HasThis ? 1 : 0);
        var values = state.Stack.Skip(Math.Max(0, state.Stack.Count - operandCount))
            .Select(taint => ResolveAddressTaint(taint, state))
            .OfType<AssemblyTaint>()
            .Where(taint => !taint.IsAddress)
            .Distinct(ReferenceEqualityComparer.Instance)
            .Cast<AssemblyTaint>()
            .ToList();
        var categories = sanitizers.Any(IsUnscopedSanitizer) ? null : sanitizers.SelectMany(pattern => pattern.SanitizesCategories).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var slots = TryDetectSanitizerGuardSlots(instructions, instructionIndex, member) ?? [];
        return slots.Count > 0 || values.Count > 0 ? new SanitizerGuard(slots, values, categories) : null;
    }

    private static List<(bool IsArgument, int SlotIndex)>? TryDetectSanitizerGuardSlots(IReadOnlyList<AssemblyInstruction> instructions, int instructionIndex, AssemblyMemberInfo member)
    {

        // Simulate up to 16 preceding instructions, enough for guarded validator calls on
        // locals, arguments, and array/collection elements without modeling whole methods.
        var windowStart = Math.Max(0, instructionIndex - 16);
        var stack = new List<string?>(); // "a:<index>" argument slot, "l:<index>" local slot, "lit" literal, null unknown
        for (var index = windowStart; index < instructionIndex; index++)
        {
            var pusher = instructions[index];
            var opCode = pusher.OpCode;
            if (TryGetLdargIndex(opCode, pusher.Operand, out var argIndex))
            {
                Push(stack, $"a:{argIndex}");
                continue;
            }

            if (TryGetLdlocIndex(opCode, pusher.Operand, out var localIndex))
            {
                Push(stack, $"l:{localIndex}");
                continue;
            }

            if (opCode == OpCodes.Ldstr || opCode == OpCodes.Ldnull || opCode == OpCodes.Ldc_I4 || opCode == OpCodes.Ldc_I8 || opCode == OpCodes.Ldc_R4 || opCode == OpCodes.Ldc_R8 || opCode == OpCodes.Ldc_I4_S || opCode == OpCodes.Ldc_I4_0 || opCode == OpCodes.Ldc_I4_1 || opCode == OpCodes.Ldc_I4_2 || opCode == OpCodes.Ldc_I4_3 || opCode == OpCodes.Ldc_I4_4 || opCode == OpCodes.Ldc_I4_5 || opCode == OpCodes.Ldc_I4_6 || opCode == OpCodes.Ldc_I4_7 || opCode == OpCodes.Ldc_I4_M1)
            {
                Push(stack, "lit");
                continue;
            }

            if (IsArrayElementLoad(opCode))
            {
                // Pops (index, array) and pushes the array element: the element's taint is the
                // array's taint, so the surviving marker is the array's slot.
                if (stack.Count < 2)
                {
                    return null;
                }

                var arrayMarker = stack[^2];
                stack.RemoveRange(stack.Count - 2, 2);
                Push(stack, arrayMarker);
                continue;
            }

            if (opCode == OpCodes.Nop)
            {
                continue;
            }

            if (opCode == OpCodes.Dup)
            {
                if (stack.Count > 0)
                {
                    Push(stack, stack[^1]);
                }

                continue;
            }

            // Anything else (calls, arithmetic, conversions on the guard path) makes the slot
            // attribution ambiguous, bail out with no guard.
            return null;
        }

        if (stack.Count < member.ParameterCount + (member.HasThis ? 1 : 0))
        {
            return null;
        }

        var argumentWindow = stack.Skip(stack.Count - (member.ParameterCount + (member.HasThis ? 1 : 0))).ToList();
        var slots = new List<(bool IsArgument, int SlotIndex)>();
        foreach (var marker in argumentWindow)
        {
            if (marker is null || marker == "lit")
            {
                continue;
            }

            var separator = marker.IndexOf(':');
            if (!int.TryParse(marker[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var slotIndex))
            {
                continue;
            }

            slots.Add((marker[..separator] == "a", slotIndex));
        }

        return slots.Count > 0 ? slots : null;

        static void Push(List<string?> stack, string? marker)
        {
            stack.Add(marker);
            if (stack.Count > 32)
            {
                stack.RemoveAt(0); // bounded: the guard path is short; deep stacks are ambiguous
            }
        }
    }

    private static bool TryGetBranchTargetIndex(AssemblyInstruction instruction, IReadOnlyDictionary<int, int> instructionIndexByOffset, out int instructionIndex)
    {
        instructionIndex = -1;
        var relativeTarget = instruction.Operand switch
        {
            sbyte shortTarget => shortTarget,
            int target => target,
            _ => int.MinValue
        };
        return relativeTarget != int.MinValue && instructionIndexByOffset.TryGetValue(instruction.NextOffset + relativeTarget, out instructionIndex);
    }

    private static AssemblySourceMap LoadPortablePdbSourceMap(string assemblyPath, List<string> diagnostics)
    {
        var pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");
        if (!File.Exists(pdbPath))
        {
            return AssemblySourceMap.Empty;
        }

        try
        {
            using var pdbStream = SafeFileRead.OpenRead(pdbPath);
            using var provider = MetadataReaderProvider.FromPortablePdbStream(pdbStream);
            var reader = provider.GetMetadataReader();
            var locations = new Dictionary<int, List<AssemblySequencePoint>>();
            var locals = new Dictionary<int, List<AssemblyLocalScope>>();
            var kickoffEntries = new List<(int KickoffToken, AssemblySequencePoint Start)>();
            foreach (var methodDebugHandle in reader.MethodDebugInformation)
            {
                var rowNumber = MetadataTokens.GetRowNumber(methodDebugHandle);
                var methodDebugInfo = reader.GetMethodDebugInformation(methodDebugHandle);
                var points = new List<AssemblySequencePoint>();
                foreach (var sequencePoint in methodDebugInfo.GetSequencePoints())
                {
                    if (sequencePoint.IsHidden || sequencePoint.Document.IsNil) continue;
                    var document = reader.GetDocument(sequencePoint.Document);
                    var documentName = reader.GetString(document.Name);
                    points.Add(new AssemblySequencePoint(sequencePoint.Offset, documentName, sequencePoint.StartLine, sequencePoint.StartColumn));
                }
                if (points.Count > 0)
                {
                    var methodToken = MetadataTokens.GetToken(MetadataTokens.MethodDefinitionHandle(rowNumber));
                    var ordered = points.OrderBy(point => point.Offset).ToList();
                    locations[methodToken] = ordered;
                    if (methodDebugInfo.GetStateMachineKickoffMethod() is { IsNil: false } kickoff)
                    {
                        kickoffEntries.Add((MetadataTokens.GetToken(kickoff), ordered[0]));
                    }
                }
            }

            // An async or iterator method is a stub that starts its state machine and has no
            // sequence point of its own: its code is the state machine's MoveNext. The PDB names
            // each MoveNext's kickoff method (async lambdas and local functions included), so
            // every record of the stub - its parameter sources at the method entry, above all -
            // resolves to MoveNext's first point, where the method body starts, instead of the
            // assembly file at the IL offset (issue #84).
            foreach (var (kickoffToken, start) in kickoffEntries)
            {
                // A stub with sequence points of its own (none today) keeps them.
                locations.TryAdd(kickoffToken, [start with { Offset = 0 }]);
            }

            foreach (var localScopeHandle in reader.LocalScopes)
            {
                var localScope = reader.GetLocalScope(localScopeHandle);
                var methodToken = MetadataTokens.GetToken(localScope.Method);
                if (!locals.TryGetValue(methodToken, out var localScopes))
                {
                    localScopes = [];
                    locals[methodToken] = localScopes;
                }

                foreach (var variableHandle in localScope.GetLocalVariables())
                {
                    var variable = reader.GetLocalVariable(variableHandle);
                    if (variable.Attributes.HasFlag(LocalVariableAttributes.DebuggerHidden)) continue;
                    var name = reader.GetString(variable.Name);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    localScopes.Add(new AssemblyLocalScope(variable.Index, name, localScope.StartOffset, localScope.Length));
                }
            }

            return new AssemblySourceMap(locations, locals);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            diagnostics.Add($"Could not read portable PDB {pdbPath}: {ex.Message}");
            return AssemblySourceMap.Empty;
        }
    }

    private static void ApplyDefaultStackBehaviour(MetadataReader reader, AssemblyInstruction instruction, AssemblyMethodState state)
    {
        var (popCount, pushCount) = GetStackEffect(reader, instruction);
        for (var i = 0; i < popCount; i++)
        {
            _ = state.Pop();
        }

        for (var i = 0; i < pushCount; i++)
        {
            state.Push(null);
        }
    }

    private static void ApplyDefaultSummaryStackBehaviour(MetadataReader reader, AssemblyInstruction instruction, AssemblySummaryState state)
    {
        var (popCount, pushCount) = GetStackEffect(reader, instruction);
        for (var i = 0; i < popCount; i++)
        {
            _ = state.Pop();
        }

        for (var i = 0; i < pushCount; i++)
        {
            state.Push(null);
        }
    }

    private static void ApplyDefaultListStackBehaviour(MetadataReader reader, AssemblyInstruction instruction, List<AssemblyTaint?> stack)
    {
        var (popCount, pushCount) = GetStackEffect(reader, instruction);
        for (var i = 0; i < popCount && stack.Count > 0; i++) stack.RemoveAt(stack.Count - 1);
        for (var i = 0; i < pushCount; i++) stack.Add(null);
    }

    /// <summary>
    ///     How many values an instruction the interpreters do not model pops and pushes. A wrong
    ///     count is not local: the abstract stack drifts by that much on every pass round a loop,
    ///     each pass looks like a new state, and the method runs into its state budget with a
    ///     truncated result (issue #78: a generic <c>stelem</c> left three values per store, so
    ///     every typed-array loop in a package exhausted the budget). <c>calli</c> pops its
    ///     call-site signature's arguments (and receiver) plus the function pointer.
    /// </summary>
    private static (int Pop, int Push) GetStackEffect(MetadataReader reader, AssemblyInstruction instruction)
    {
        if (instruction.OpCode == OpCodes.Calli && instruction.Operand is int token && TryReadStandaloneSignature(reader, token) is { } signature)
        {
            return (signature.ParameterCount + (signature.HasThis ? 1 : 0) + 1, signature.ReturnsVoid ? 0 : 1);
        }

        return (GetPopCount(instruction.OpCode.StackBehaviourPop), GetPushCount(instruction.OpCode.StackBehaviourPush));
    }

    private static AssemblySignatureInfo? TryReadStandaloneSignature(MetadataReader reader, int token)
    {
        try
        {
            var handle = MetadataTokens.EntityHandle(token);
            return handle.Kind == HandleKind.StandaloneSignature
                ? ReadSignatureInfo(reader, reader.GetStandaloneSignature((StandaloneSignatureHandle)handle).Signature, null)
                : null;
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or InvalidCastException)
        {
            return null;
        }
    }

    private static int GetPopCount(StackBehaviour behaviour) => behaviour switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref or StackBehaviour.Popref_popi_pop1 => 3,
        // Varpop (call, callvirt, newobj, ret, calli) is decided by the call site, never here.
        _ => 0
    };

    private static int GetPushCount(StackBehaviour behaviour) => behaviour switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
        StackBehaviour.Push1_push1 => 2,
        _ => 0
    };

    private static bool TryGetLdargIndex(OpCode opCode, object? operand, out int index)
    {
        index = opCode == OpCodes.Ldarg_0 ? 0 : opCode == OpCodes.Ldarg_1 ? 1 : opCode == OpCodes.Ldarg_2 ? 2 : opCode == OpCodes.Ldarg_3 ? 3 : operand is int value && opCode == OpCodes.Ldarg ? value : operand is byte shortValue && opCode == OpCodes.Ldarg_S ? shortValue : -1;
        return index >= 0;
    }

    private static bool TryGetStargIndex(OpCode opCode, object? operand, out int index)
    {
        index = operand is int value && opCode == OpCodes.Starg ? value : operand is byte shortValue && opCode == OpCodes.Starg_S ? shortValue : -1;
        return index >= 0;
    }

    private static bool TryGetLdlocIndex(OpCode opCode, object? operand, out int index)
    {
        index = opCode == OpCodes.Ldloc_0 ? 0 : opCode == OpCodes.Ldloc_1 ? 1 : opCode == OpCodes.Ldloc_2 ? 2 : opCode == OpCodes.Ldloc_3 ? 3 : operand is int value && opCode == OpCodes.Ldloc ? value : operand is byte shortValue && opCode == OpCodes.Ldloc_S ? shortValue : -1;
        return index >= 0;
    }

    private static bool TryGetLdlocaIndex(OpCode opCode, object? operand, out int index)
    {
        index = operand is int value && opCode == OpCodes.Ldloca ? value : operand is byte shortValue && opCode == OpCodes.Ldloca_S ? shortValue : -1;
        return index >= 0;
    }

    private static bool TryGetLdargaIndex(OpCode opCode, object? operand, out int index)
    {
        index = operand is int value && opCode == OpCodes.Ldarga ? value : operand is byte shortValue && opCode == OpCodes.Ldarga_S ? shortValue : -1;
        return index >= 0;
    }

    private static bool TryGetStlocIndex(OpCode opCode, object? operand, out int index)
    {
        index = opCode == OpCodes.Stloc_0 ? 0 : opCode == OpCodes.Stloc_1 ? 1 : opCode == OpCodes.Stloc_2 ? 2 : opCode == OpCodes.Stloc_3 ? 3 : operand is int value && opCode == OpCodes.Stloc ? value : operand is byte shortValue && opCode == OpCodes.Stloc_S ? shortValue : -1;
        return index >= 0;
    }

    private static AssemblyTaint? PopOrNull(Stack<AssemblyTaint?> stack) => stack.Count == 0 ? null : stack.Pop();

    private static AssemblyTaint? CombineAssemblyTaints(IEnumerable<AssemblyTaint> values)
    {
        // The value itself when the others add nothing: its key in a state signature is known.
        var traces = values.Where(value => value.NodeIds.Count > 0).ToList();
        if (traces.Count > 0 && traces.TrueForAll(trace => ReferenceEquals(trace, traces[0]) || traces[0].CoversAllOf(trace)))
        {
            return traces[0];
        }

        var nodeIds = new List<string>();
        var taintKinds = new List<string>();
        var fieldPaths = new List<string>();
        var seenNodes = new HashSet<string>(StringComparer.Ordinal);
        var lastSteps = new List<string>();
        var seenLastSteps = new HashSet<string>(StringComparer.Ordinal);
        var seenTaints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A category stays sanitized only when every combined value was sanitized for it.
        List<string>? sanitizedFor = null;
        var first = true;

        foreach (var trace in traces)
        {
            sanitizedFor = first
                ? trace.SanitizedFor is { Count: > 0 } own ? [.. own] : []
                : sanitizedFor!.Where(category => trace.IsSanitizedFor(category)).ToList();
            first = false;

            foreach (var nodeId in trace.LastSteps)
            {
                if (seenLastSteps.Add(nodeId)) lastSteps.Add(nodeId);
            }
            foreach (var nodeId in trace.NodeIds)
            {
                if (seenNodes.Add(nodeId)) nodeIds.Add(nodeId);
            }
            foreach (var taintKind in trace.TaintKinds)
            {
                if (seenTaints.Add(taintKind)) taintKinds.Add(taintKind);
            }
            foreach (var fieldPath in trace.FieldPaths)
            {
                if (seenFields.Add(fieldPath)) fieldPaths.Add(fieldPath);
            }
        }

        return nodeIds.Count == 0 ? null : new AssemblyTaint(nodeIds, taintKinds, fieldPaths, SanitizedFor: sanitizedFor is { Count: > 0 } ? sanitizedFor : null) { LastSteps = lastSteps };
    }

    private static AssemblySummaryTaint? CombineSummaryTaints(IEnumerable<AssemblySummaryTaint> traces)
    {
        // Hot in the summary pass: plain loops, no LINQ.
        AssemblySummaryTaint? only = null;
        var count = 0;
        foreach (var trace in traces)
        {
            if (trace.IsEmpty)
            {
                continue;
            }

            count++;
            if (count == 1)
            {
                only = trace;
                continue;
            }

            if (count == 2)
            {
                var merged = new AssemblySummaryTaint([.. only!.ParameterIndexes], only.Fields is null ? null : [.. only.Fields], only.Sources is null ? null : [.. only.Sources]);
                only = merged;
            }

            foreach (var index in trace.ParameterIndexes)
            {
                if (!only!.ParameterIndexes.Contains(index)) only.ParameterIndexes.Add(index);
            }

            foreach (var field in trace.Fields ?? [])
            {
                var fields = only!.Fields ?? [];
                if (!fields.Exists(existing => existing.Key == field.Key)) fields.Add(field);
                only = only with { Fields = fields };
            }

            foreach (var source in trace.Sources ?? [])
            {
                var sources = only!.Sources ?? [];
                if (!sources.Contains(source)) sources.Add(source);
                only = only with { Sources = sources };
            }
        }

        if (count > 1)
        {
            only!.ParameterIndexes.Sort();
            return only;
        }

        // A fresh object even for one input: array stores re-point every copy by reference, so the
        // result must never alias an argument's own taint.
        return only is null ? null : new AssemblySummaryTaint(only.ParameterIndexes, only.Fields, only.Sources);
    }

    private static List<string> ToTaintKinds(IEnumerable<DataFlowPattern> patterns) => patterns
        .SelectMany(pattern => pattern.TaintKinds.Count > 0 ? pattern.TaintKinds : [pattern.Category ?? "user-input"])
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static List<string> GetAssemblyFiles(string path, bool includeBuildArtifacts, List<string> diagnostics)
    {
        return AssemblyScope.GetAssemblyFiles(path, includeBuildArtifacts, excludeBinWhenSourceFilesPresent: false, diagnostics.Add, includeDependencies: true);
    }

    private static string GetNamespace(string typeName)
    {
        var index = typeName.LastIndexOf('.');
        return index <= 0 ? string.Empty : typeName[..index];
    }

    private static bool AssemblyPatternMatches(string value, DataFlowPattern pattern)
    {
        return pattern.Match switch
        {
            DataFlowMatchKind.Exact => value.Equals(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
            DataFlowMatchKind.Prefix => value.StartsWith(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
            DataFlowMatchKind.Suffix => value.EndsWith(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
            DataFlowMatchKind.Regex => DataFlowAnalyzer.UserPatternRegex.IsMatch(value, pattern),
            _ => value.Contains(pattern.Pattern, StringComparison.OrdinalIgnoreCase)
        };
    }

    private sealed partial class AssemblyDataFlowContext(DataFlowResult result, DataFlowPatternSet patterns, string basePath, PackageUrlResolver? sharedPurlResolver = null) : IDisposable
    {
        /// <summary>
        ///     Sink categories whose exploitability hinges on a guard only the source walker can
        ///     observe (XXE parser hardening: the <c>xxe-hardening</c> markers plus the walker's
        ///     hardened-symbol map). IL analysis sees the parse call but not the hardening, so these
        ///     slices are reported as Low-confidence, unconfirmed flows.
        /// </summary>
        private static readonly HashSet<string> GuardDependentCategories = new(StringComparer.OrdinalIgnoreCase) { "xxe" };

        private int _nodeCounter = result.Nodes.Count;
        private int _edgeCounter = result.Edges.Count;
        private int _sliceCounter = result.Slices.Count;
        private readonly Dictionary<string, DataFlowNode> _nodesById = result.Nodes.ToDictionaryFirstWins(node => node.Id, StringComparer.Ordinal);
        private readonly Dictionary<string, DataFlowNode> _nodesByKey = new(StringComparer.Ordinal);
        private readonly HashSet<string> _edgeKeys = result.Edges.Select(edge => $"{edge.SourceId}\u001f{edge.TargetId}\u001f{edge.Kind}\u001f{edge.Label}").ToHashSet(StringComparer.Ordinal);
        private readonly HashSet<string> _sliceKeys = result.Slices.Select(slice => $"{slice.SourceId}\u001f{slice.SinkId}\u001f{slice.SinkArgumentIndex}\u001f{slice.SinkArgument}").ToHashSet(StringComparer.Ordinal);
        private readonly Dictionary<string, List<DataFlowEdge>> _outgoingEdgesBySource = result.Edges.GroupBy(edge => edge.SourceId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        private readonly DataFlowPatternIndex _patternIndex = new(patterns);
        private readonly PackageUrlResolver _purlResolver = sharedPurlResolver ?? PackageUrlResolver.Create(basePath);
        private DependencyAssemblies? _dependencies;
        private readonly string? _treeRoot = SourceDocumentPaths.Root(basePath);
        private readonly Dictionary<(string Document, string Assembly), string> _treePaths = [];
        // Documents whose path did not resolve into the tree (a relocated build, a container
        // build): their nodes carry the bare file name, so the cross-pass fingerprint compares
        // them by file name (issue #131).
        private readonly HashSet<(string Document, string Assembly)> _unresolvedDocuments = [];
        private readonly HashSet<string> _unresolvedNodeIds = new(StringComparer.Ordinal);

        private readonly SourceConfidenceTable _sourceConfidence = new();

        public bool IsDependency(string assemblyPath) => Dependencies.IsDependency(assemblyPath);

        /// <summary>
        ///     Source nodes seeded from a route an application assembly exposes. A flow from one
        ///     keeps application scope even when the handler's IL lives in a package (issue
        ///     #142's M18: a base action of a package under the application's controller); a
        ///     route a package exposes itself stays the package's own behaviour, unless the
        ///     application serves the package's controllers (<see cref="ServedPackages" />).
        /// </summary>
        public HashSet<string> ApplicationRouteSources { get; } = new(StringComparer.Ordinal);

        private IReadOnlySet<string> _servedPackages = new HashSet<string>();
        private readonly Dictionary<string, HashSet<int>> _calledMethods = new(SafeFileRead.PathComparer);

        public void ReadServedPackages(List<AnalyzedAssembly> assemblies) =>
            _servedPackages = ServedPackages.Names(
                [.. assemblies.Where(assembly => !IsDependency(assembly.Path)).Select(assembly => assembly.Reader)]);

        /// <summary>Whether the route is a controller action of a package whose controllers the application serves.</summary>
        public bool IsServedPackageAction(AssemblyEndpointAnalyzer.Handler handler) =>
            handler.EntryPoint.Kind == "HttpController" &&
            _servedPackages.Contains(Path.GetFileNameWithoutExtension(handler.ExposingAssemblyPath)) &&
            IsDependency(handler.ExposingAssemblyPath);

        /// <summary>Remembers which methods of the dependency assemblies application code leads to.</summary>
        public void RecordCalledMethods(List<AnalyzedAssembly> assemblies)
        {
            foreach (var assembly in assemblies.Where(assembly => assembly.CalledMethods.Count > 0))
            {
                _calledMethods[Path.GetFullPath(assembly.Path)] = assembly.CalledMethods;
            }
        }

        private DependencyAssemblies Dependencies => _dependencies ??= new DependencyAssemblies(basePath, _purlResolver);

        /// <summary>Each analyzed file is classified together with its byte-identical copies (issue #83).</summary>
        public void TreatAsOneAssembly(AssemblyCopies copies)
        {
            foreach (var group in copies.Groups)
            {
                Dependencies.TreatAsOneAssembly(group.Analyzed, group.Copies);
            }
        }

        /// <summary>
        ///     A node's or edge's file (a PDB document, or the assembly where no sequence point
        ///     covers the offset) relative to the scan root, else its file name: the same answer for
        ///     a node and the edges beside it (issue #79).
        /// </summary>
        private string TreePath(string filePath, string assemblyPath)
        {
            if (!_treePaths.TryGetValue((filePath, assemblyPath), out var path))
            {
                var builtFromSource = _treeRoot is not null && TreeFrameworks.IsBuiltFromSource(_treeRoot, assemblyPath);
                var inTree = SourceDocumentPaths.InTree(_treeRoot, filePath, builtFromSource);
                path = inTree ?? SourceDocumentPaths.FileName(filePath);
                if (inTree is null)
                {
                    _unresolvedDocuments.Add((filePath, assemblyPath));
                }

                _treePaths.Add((filePath, assemblyPath), path);
            }

            return path;
        }

        public IEnumerable<DataFlowPattern> MatchParameterSource(string parameterName, AssemblyMethodInfo method)
        {
            var parameterText = parameterName;
            foreach (var pattern in _patternIndex.SourceParameters.Where(pattern => AssemblyPatternMatches(parameterName, pattern) || AssemblyPatternMatches(parameterText, pattern)))
            {
                yield return pattern;
            }

            // `<Main>$` is the entry point the compiler synthesizes for top-level statements.
            if (TransparencyBuilder.IsCliEntryPointName(method.Name) && parameterName.Equals("args", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var pattern in _patternIndex.SourceParameters.Where(pattern => AssemblyPatternMatches("Main", pattern)))
                {
                    yield return pattern;
                }
            }
        }

        // Member matches are memoized per member and role: both interpreters ask for every call
        // instruction on every visit, and the regex patterns made that the summary pass's cost.
        private readonly Dictionary<(string Symbol, string ContainingType, string Name, int Role), DataFlowPattern[]> _memberMatches = [];

        private DataFlowPattern[] Memoized(AssemblyMemberInfo member, int role, Func<IEnumerable<DataFlowPattern>> candidates)
        {
            var key = (member.Symbol, member.ContainingType, member.Name, role);
            if (!_memberMatches.TryGetValue(key, out var matched))
            {
                matched = [.. MatchMember(member, candidates())];
                _memberMatches[key] = matched;
            }

            return matched;
        }

        public IEnumerable<DataFlowPattern> MatchSource(AssemblyMemberInfo member) => Memoized(member, 0, () => _patternIndex.Sources.Where(IsAssemblySourceMemberPattern));
        public IEnumerable<DataFlowPattern> MatchSink(AssemblyMemberInfo member) => Memoized(member, 1, () => _patternIndex.Sinks);
        public IEnumerable<DataFlowPattern> MatchSanitizer(AssemblyMemberInfo member) => Memoized(member, 2, () => _patternIndex.Sanitizers);
        public IEnumerable<DataFlowPattern> MatchPassthrough(AssemblyMemberInfo member) => Memoized(member, 3, () => _patternIndex.Passthroughs);
        public IEnumerable<DataFlowPattern> MatchSourceCode(string code) => _patternIndex.SourceCode.Where(pattern => AssemblyPatternMatches(code, pattern));
        public IEnumerable<DataFlowPattern> MatchAttributeSource(IEnumerable<string> attributes) => _patternIndex.SourceAttributes.Where(pattern => attributes.Any(attribute => AssemblyPatternMatches(attribute, pattern)));

        private readonly Dictionary<(MetadataReader Reader, int Type, string Property), List<string>> _propertyAttributes = [];

        /// <summary>
        ///     Attribute-source patterns of the property a getter belongs to: reading a
        ///     <c>[BindProperty]</c> or <c>[SupplyParameterFromQuery]</c> property reads the request.
        ///     The property is found on the getter's declaring type, in this assembly or a referenced
        ///     one (beside the input, the framework references, packs or the NuGet cache), and an
        ///     override inherits the attributes of the property it overrides up the base types.
        /// </summary>
        public IEnumerable<DataFlowPattern> MatchPropertySource(MetadataReader reader, int token, AssemblyMemberInfo member)
        {
            if (_patternIndex.SourceAttributes.Count == 0 || !member.Name.StartsWith("get_", StringComparison.Ordinal))
            {
                return [];
            }

            var handle = MetadataTokens.EntityHandle(token);
            EntityHandle type = handle.Kind switch
            {
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType(),
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)handle).Parent,
                _ => default
            };
            if (type.IsNil)
            {
                return [];
            }

            try
            {
                var attributes = PropertyAttributes(reader, type, member.Name[4..], depth: 0);
                return attributes.Count == 0 ? [] : MatchAttributeSource(attributes);
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException)
            {
                return [];
            }
        }

        // Kept for each type a property is read on, since both interpreters ask on every visit and a referenced
        // type is searched for among all types of its assembly.
        private List<string> PropertyAttributes(MetadataReader reader, EntityHandle type, string property, int depth)
        {
            if (depth > 16 || type.IsNil)
            {
                return [];
            }

            var key = (reader, MetadataTokens.GetToken(type), property);
            if (_propertyAttributes.TryGetValue(key, out var cached))
            {
                return cached;
            }

            _propertyAttributes[key] = [];
            return _propertyAttributes[key] = ReadPropertyAttributes(reader, type, property, depth);
        }

        private List<string> ReadPropertyAttributes(MetadataReader reader, EntityHandle type, string property,
            int depth)
        {
            switch (type.Kind)
            {
                case HandleKind.TypeSpecification:
                {
                    var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return [];
                    blob.ReadSignatureTypeCode();
                    return PropertyAttributes(reader, blob.ReadTypeHandle(), property, depth + 1);
                }
                case HandleKind.TypeReference:
                {
                    var reference = reader.GetTypeReference((TypeReferenceHandle)type);
                    if (reference.ResolutionScope.Kind == HandleKind.TypeReference || DeclaringAssemblyName(reader, type) is not { } assemblyName || ReferenceReader(assemblyName, reportMissing: false) is not { } target)
                    {
                        return [];
                    }

                    foreach (var definitionHandle in target.TypeDefinitions)
                    {
                        var definition = target.GetTypeDefinition(definitionHandle);
                        if (target.StringComparer.Equals(definition.Name, reader.GetString(reference.Name)) && target.StringComparer.Equals(definition.Namespace, reader.GetString(reference.Namespace)))
                        {
                            return PropertyAttributes(target, definitionHandle, property, depth + 1);
                        }
                    }

                    return [];
                }
                case HandleKind.TypeDefinition:
                {
                    var definition = reader.GetTypeDefinition((TypeDefinitionHandle)type);
                    var attributes = new List<string>();
                    foreach (var propertyHandle in definition.GetProperties())
                    {
                        var candidate = reader.GetPropertyDefinition(propertyHandle);
                        if (reader.StringComparer.Equals(candidate.Name, property))
                        {
                            attributes.AddRange(GetAttributeNames(reader, candidate.GetCustomAttributes()));
                            // [BindProperties] on the type binds every public settable property.
                            if (candidate.GetAccessors().Setter is { IsNil: false } setter &&
                                (reader.GetMethodDefinition(setter).Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public &&
                                GetAttributeNames(reader, definition.GetCustomAttributes()).Contains("BindPropertiesAttribute"))
                            {
                                attributes.Add("BindPropertyAttribute");
                            }
                        }
                    }

                    if (attributes.Count == 0)
                    {
                        attributes = PropertyAttributes(reader, definition.BaseType, property, depth + 1);
                    }

                    return attributes;
                }
                default:
                    return [];
            }
        }

        private readonly Dictionary<(MetadataReader, int, int?), CalledMember?> _calledMembers = new();
        private readonly Dictionary<(MetadataReader, TypeReferenceHandle), bool> _referencedEnums = new();

        /// <summary><see cref="ReadCalledMember" />, read once for each instruction shape.</summary>
        public CalledMember? CalledMemberOf(MetadataReader reader, int token, int? constrained)
        {
            if (!_calledMembers.TryGetValue((reader, token, constrained), out var called))
            {
                called = ReadCalledMember(reader, token, constrained, reference => IsReferencedEnum(reader, reference));
                _calledMembers[(reader, token, constrained)] = called;
            }

            return called;
        }

        /// <summary><see cref="ReadBoxedType" /> with this context's enum lookup.</summary>
        public OperandShape? BoxedTypeOf(MetadataReader reader, int token) =>
            ReadBoxedType(reader, token, reference => IsReferencedEnum(reader, reference));

        /// <summary>
        ///     Whether the type a reference names is an enum, asked of its definition along the
        ///     assembly's forwarders. False when the definition cannot be found.
        /// </summary>
        private bool IsReferencedEnum(MetadataReader reader, TypeReferenceHandle handle)
        {
            if (_referencedEnums.TryGetValue((reader, handle), out var known))
            {
                return known;
            }

            var found = false;
            if (DeclaringAssemblyName(reader, handle) is { } assemblyName)
            {
                var fullName = QualifiedName(reader, reader.GetTypeReference(handle));
                var outermost = fullName;
                for (var type = reader.GetTypeReference(handle); type.ResolutionScope.Kind == HandleKind.TypeReference;)
                {
                    type = reader.GetTypeReference((TypeReferenceHandle)type.ResolutionScope);
                    outermost = QualifiedName(reader, type);
                }

                TypeForwarding.Walk(assemblyName,
                    current =>
                    {
                        if (ReferenceReader(current, reportMissing: false) is not { } target)
                        {
                            return true;
                        }

                        foreach (var definition in target.TypeDefinitions.Select(target.GetTypeDefinition))
                        {
                            if (QualifiedName(target, definition) == fullName)
                            {
                                found = DerivesFromEnum(target, definition);
                                return true;
                            }
                        }

                        return false;
                    },
                    current => ReferenceReader(current, reportMissing: false) is { } target
                        ? TypeForwarding.Read(target)
                            .Where(row => string.Equals(row.FullName, outermost, StringComparison.Ordinal))
                            .Select(row => row.Target).FirstOrDefault()
                        : null);
            }

            _referencedEnums[(reader, handle)] = found;
            return found;
        }

        private readonly Dictionary<string, CalleeParameter[]?> _calleeParameters = new(StringComparer.Ordinal);
        private readonly Dictionary<string, MetadataReader?> _referenceReaders = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<IDisposable> _openedReferences = [];

        /// <summary>
        ///     The callee's parameter names, for <see cref="DataFlowPattern.SinkParameters" />. Null
        ///     when the definition cannot be found or leaves one unnamed; the sink then treats
        ///     every argument as dangerous.
        /// </summary>
        public string[]? ParameterNames(MetadataReader reader, int token, AssemblyMemberInfo member) =>
            CalleeParameters(reader, token, member, reportMissing: true) is { } parameters &&
            !parameters.Any(parameter => string.IsNullOrEmpty(parameter.Name))
                ? parameters.Select(parameter => parameter.Name!).ToArray()
                : null;

        /// <summary>
        ///     Whether the callee's parameter at <paramref name="index" /> is an <c>out</c> one,
        ///     which only its definition says. It is looked up in the calling assembly and in the
        ///     framework; a callee elsewhere answers false, so its argument is handed over.
        /// </summary>
        public bool IsOutParameter(MetadataReader reader, int token, AssemblyMemberInfo member, int index) =>
            (member.DeclaringAssembly is not { } declaring || declaring == OwnAssemblyName(reader) ||
             IsFrameworkReference(declaring)) &&
            CalleeParameters(reader, token, member, reportMissing: false) is { } parameters &&
            index < parameters.Length && parameters[index].IsOut;

        private HashSet<string>? _frameworkReferenceNames;

        private bool IsFrameworkReference(string assemblyName)
        {
            _frameworkReferenceNames ??= FrameworkReferences.ForTree(basePath).References
                .Select(entry => Path.GetFileNameWithoutExtension(entry.Reference.FilePath ?? entry.Key))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return FrameworkReferences.IsFrameworkAssemblyName(assemblyName) ||
                _frameworkReferenceNames.Contains(assemblyName);
        }

        /// <summary>
        ///     The callee's parameters: from its definition when the analyzed assembly declares it,
        ///     else from the referenced assembly (beside the analyzed one, else in the tree's
        ///     framework reference set), following type forwarders. Null when the definition cannot
        ///     be found.
        /// </summary>
        private CalleeParameter[]? CalleeParameters(MetadataReader reader, int token, AssemblyMemberInfo member,
            bool reportMissing)
        {
            var handle = MetadataTokens.EntityHandle(token);
            if (handle.Kind == HandleKind.MethodSpecification)
            {
                handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
            }

            if (handle.Kind == HandleKind.MethodDefinition)
            {
                return ParametersOf(reader, (MethodDefinitionHandle)handle);
            }

            if (handle.Kind != HandleKind.MemberReference)
            {
                return null;
            }

            CalleeParameter[]? parameters = null;
            try
            {
                var reference = reader.GetMemberReference((MemberReferenceHandle)handle);
                var name = reader.GetString(reference.Name);
                var parent = reference.Parent;
                if (parent.Kind == HandleKind.TypeSpecification)
                {
                    var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                    if (blob.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeInstance)
                    {
                        blob.ReadSignatureTypeCode();
                        parent = blob.ReadTypeHandle();
                    }
                }

                // A method of a generic type this assembly declares: the reference names the definition itself.
                if (parent.Kind == HandleKind.TypeDefinition)
                {
                    return ParametersAmong(reader, reader.GetTypeDefinition((TypeDefinitionHandle)parent), name,
                        member);
                }

                if (_calleeParameters.TryGetValue(member.Symbol, out var cached) &&
                    (cached is not null || !reportMissing))
                {
                    return cached;
                }

                if (parent.Kind == HandleKind.TypeReference && DeclaringAssemblyName(reader, parent) is { } assemblyName)
                {
                    var type = reader.GetTypeReference((TypeReferenceHandle)parent);
                    parameters = FindCalleeParameters(assemblyName, reader.GetString(type.Namespace),
                        reader.GetString(type.Name),
                        name, member, reportMissing);
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException)
            {
                parameters = null;
            }

            _calleeParameters[member.Symbol] = parameters;
            return parameters;
        }

        /// <summary>
        ///     The parameters of the member's definition, found in the assembly the reference
        ///     names or along its forwarders (<see cref="TypeForwarding.Walk" />): a facade forwards
        ///     the type to the assembly that implements it.
        /// </summary>
        private CalleeParameter[]? FindCalleeParameters(string assemblyName, string typeNamespace, string typeName,
            string name, AssemblyMemberInfo member, bool reportMissing)
        {
            CalleeParameter[]? parameters = null;
            var fullName = TypeForwarding.FullName(typeNamespace, typeName);
            TypeForwarding.Walk(assemblyName,
                current =>
                {
                    if (ReferenceReader(current, reportMissing) is not { } target)
                    {
                        return true;
                    }

                    var (found, foundParameters) = CalleeParametersIn(target, typeNamespace, typeName, name, member);
                    parameters = foundParameters;
                    return found;
                },
                current => ReferenceReader(current, reportMissing: false) is { } target
                    ? TypeForwarding.Read(target).Where(row => string.Equals(row.FullName, fullName, StringComparison.Ordinal)).Select(row => row.Target).FirstOrDefault()
                    : null);
            return parameters;
        }

        /// <summary>
        ///     Whether <paramref name="target" /> declares the type, and the member's parameters when its
        ///     candidates agree on them.
        /// </summary>
        private static (bool Found, CalleeParameter[]? Parameters) CalleeParametersIn(MetadataReader target,
            string typeNamespace, string typeName, string name, AssemblyMemberInfo member)
        {
            foreach (var typeHandle in target.TypeDefinitions)
            {
                var type = target.GetTypeDefinition(typeHandle);
                if (target.StringComparer.Equals(type.Name, typeName) &&
                    target.StringComparer.Equals(type.Namespace, typeNamespace))
                {
                    return (true, ParametersAmong(target, type, name, member));
                }
            }

            return (false, null);
        }

        /// <summary>
        ///     The parameters of the type's methods of that name and signature, when they agree.
        ///     The reference's own name is compared, since a generic method's carries its arguments.
        /// </summary>
        private static CalleeParameter[]? ParametersAmong(MetadataReader target, TypeDefinition type, string name,
            AssemblyMemberInfo member)
        {
            var candidates = type.GetMethods()
                .Where(handle => target.StringComparer.Equals(target.GetMethodDefinition(handle).Name, name))
                .Select(handle => (Handle: handle, Method: target.GetMethodDefinition(handle)))
                .Select(method => (method.Handle,
                    Signature: ReadSignatureInfo(target, method.Method.Signature, method.Method.Attributes)))
                .Where(candidate => candidate.Signature.ParameterCount == member.ParameterCount)
                .ToList();
            var exact = candidates.Where(candidate =>
                candidate.Signature.ParameterTypes.SequenceEqual(member.RenderedParameterTypes,
                    StringComparer.Ordinal)).ToList();
            var chosen = exact.Count > 0 ? exact : candidates;
            var parameters = chosen.Select(candidate => ParametersOf(target, candidate.Handle)).ToList();
            return parameters.Count > 0 && parameters.All(candidate => candidate.SequenceEqual(parameters[0]))
                ? parameters[0]
                : null;
        }

        private static CalleeParameter[] ParametersOf(MetadataReader reader, MethodDefinitionHandle handle)
        {
            var method = reader.GetMethodDefinition(handle);
            var signature = ReadSignatureInfo(reader, method.Signature, method.Attributes);
            var parameters = new CalleeParameter[signature.ParameterCount];
            foreach (var parameterHandle in method.GetParameters())
            {
                var parameter = reader.GetParameter(parameterHandle);
                var index = parameter.SequenceNumber - 1;
                if (index >= 0 && index < parameters.Length)
                {
                    // [Out] on a parameter passed by value changes nothing about what the callee reads.
                    var byReference = index < signature.ParameterTypes.Count &&
                        signature.ParameterTypes[index].EndsWith('&');
                    parameters[index] = new CalleeParameter(ReadParameterName(reader, parameter),
                        byReference && IsOutOnly(parameter.Attributes));
                }
            }

            return parameters;
        }

        /// <summary>A damaged name costs only itself: the parameter still says whether it is <c>out</c>.</summary>
        private static string? ReadParameterName(MetadataReader reader, System.Reflection.Metadata.Parameter parameter)
        {
            try
            {
                return reader.GetString(parameter.Name);
            }
            catch (BadImageFormatException)
            {
                return null;
            }
        }

        /// <summary>A referenced assembly's metadata: an analyzed tree's own copy first (packages in <c>bin/</c>), then the framework reference set.</summary>
        private readonly HashSet<string> _reportedMissing = new(StringComparer.OrdinalIgnoreCase);

        private MetadataReader? ReferenceReader(string assemblyName, bool reportMissing)
        {
            if (_referenceReaders.TryGetValue(assemblyName, out var cached))
            {
                if (cached is null && reportMissing && _reportedMissing.Add(assemblyName))
                {
                    RecordMissingMetadata(assemblyName);
                }

                return cached;
            }

            MetadataReader? reader = null;
            try
            {
                // The reference name comes from the inspected assembly's metadata rows and joins
                // the probed directories as one segment; a name carrying separators would probe
                // past the layout, so it is refused like a missing reference.
                if (!PathSegments.IsSafeSegment(assemblyName))
                {
                    return null;
                }
                var fileName = assemblyName + ".dll";
                var treeLocal = _analyzedDirectories.Select(directory => Path.Combine(directory, fileName)).FirstOrDefault(File.Exists);
                var frameworkHit = treeLocal is null && FrameworkReferences.ForTree(basePath).References.Any(entry => string.Equals(Path.GetFileNameWithoutExtension(entry.Reference.FilePath ?? entry.Key), assemblyName, StringComparison.OrdinalIgnoreCase));
                // Not beside the input and not in the tree's reference set: a reference pack, an
                // installed shared framework, or the NuGet global packages folder.
                var local = treeLocal ?? (frameworkHit ? null : FrameworkReferences.FindInstalledAssembly(assemblyName));
                if (local is not null)
                {
                    // The tree's own copy goes through the confined open; a pack or shared
                    // framework copy is machine content and keeps the raw stream.
                    var stream = treeLocal is not null
                        ? SafeFileRead.OpenRead(local)
                        : new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var peReader = new PEReader(stream);
                    _openedReferences.Add(peReader);
                    _openedReferences.Add(stream);
                    reader = peReader.HasMetadata ? peReader.GetMetadataReader() : null;
                }
                else
                {
                    foreach (var (key, reference) in FrameworkReferences.ForTree(basePath).References)
                    {
                        var name = Path.GetFileNameWithoutExtension(reference.FilePath ?? key);
                        if (!string.Equals(name, assemblyName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var metadata = reference.GetMetadata();
                        var module = metadata switch
                        {
                            Microsoft.CodeAnalysis.AssemblyMetadata assembly => assembly.GetModules().FirstOrDefault(),
                            Microsoft.CodeAnalysis.ModuleMetadata single => single,
                            _ => null
                        };
                        reader = module?.GetMetadataReader();
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
            {
                reader = null;
            }

            _referenceReaders[assemblyName] = reader;
            if (reader is null && reportMissing && _reportedMissing.Add(assemblyName))
            {
                RecordMissingMetadata(assemblyName);
            }

            return reader;
        }

        private void RecordMissingMetadata(string assemblyName)
        {
            {
                RecordDiagnostic($"SinkParameters could not be applied to calls into {assemblyName}: its metadata was not found beside the input, in the framework references or reference packs, or in the NuGet cache, so every tainted argument of those sink calls is treated as dangerous.");
            }
        }

        private readonly SortedSet<string> _analyzedDirectories = new(StringComparer.Ordinal);

        /// <summary>Registers an analyzed file's directory, where its package and project references sit.</summary>
        public void AddAnalyzedDirectory(string assemblyPath)
        {
            if (Path.GetDirectoryName(Path.GetFullPath(assemblyPath)) is { } directory)
            {
                _analyzedDirectories.Add(directory);
            }
        }

        public void Dispose()
        {
            foreach (var opened in _openedReferences)
            {
                opened.Dispose();
            }

            _openedReferences.Clear();
        }

        private readonly Dictionary<(string Assembly, int Token), AssemblyEndpointAnalyzer.Handler> _handlers = [];

        public void RegisterHandler(string assemblyPath, AssemblyEndpointAnalyzer.Handler handler) =>
            _handlers.TryAdd((Path.GetFullPath(assemblyPath), handler.MetadataToken), handler);

        /// <summary>The endpoint whose handler this method is, when the IL endpoint pass found one.</summary>
        public AssemblyEndpointAnalyzer.Handler? HandlerFor(AssemblyMethodInfo method) =>
            _handlers.Count > 0 && _handlers.TryGetValue((Path.GetFullPath(method.AssemblyPath), method.MetadataToken), out var handler) ? handler : null;

        public void RecordDiagnostic(string message)
        {
            if (!result.Diagnostics.Contains(message, StringComparer.Ordinal))
            {
                result.Diagnostics.Add(message);
            }
        }

        private static bool IsAssemblySourceMemberPattern(DataFlowPattern pattern) => pattern.Kind switch
        {
            DataFlowPatternKind.Code or DataFlowPatternKind.Parameter or DataFlowPatternKind.Attribute => false,
            DataFlowPatternKind.Name when pattern is { Match: DataFlowMatchKind.Contains, Pattern.Length: < 4 } => false,
            _ => true
        };

        private static IEnumerable<DataFlowPattern> MatchMember(AssemblyMemberInfo member, IEnumerable<DataFlowPattern> candidatePatterns)
        {
            foreach (var pattern in candidatePatterns)
            {
                // The assembly pass resolves every call to metadata, so a pattern kept for the
                // calls that bind nothing has nothing to add here.
                if (pattern.UnboundOnly)
                {
                    continue;
                }

                string? value = pattern.Kind switch
                {
                    DataFlowPatternKind.Method or DataFlowPatternKind.Symbol => member.Symbol,
                    DataFlowPatternKind.Type => member.ContainingType,
                    DataFlowPatternKind.Namespace => GetNamespace(member.ContainingType),
                    DataFlowPatternKind.Name => member.Name,
                    DataFlowPatternKind.Code => null,
                    _ => member.Symbol
                };

                if (value is not null && AssemblyPatternMatches(value, pattern))
                {
                    yield return pattern;
                }
            }
        }

        // A callee whose assembly name the source compilations did not keep from the tree's build
        // or restore output bound the framework's copy, so no package the tree merely names may
        // be credited with the call (issue #148). The version it bound is the one of the
        // reference the compilations kept for the name, never the callee's AssemblyRef version:
        // that is what the dependency was compiled against, and the app unifies it to the
        // framework copy. Records with no callee assembly keep the old answer.
        private string? ResolvePurl(AssemblyMethodInfo method, string assemblyPath, string? symbol, string? typeName, string? referencedAssembly)
        {
            return _purlResolver.TryGetFrameworkBoundName(referencedAssembly, out var boundName)
                ? _purlResolver.Resolve(boundName, null, symbol, method.Namespace, typeName, assemblyPath, boundToTreeAssembly: true)
                : _purlResolver.Resolve(method.AssemblyName, Path.GetFileName(assemblyPath), symbol, method.Namespace, typeName, assemblyPath);
        }

        /// <summary>What a joined run may have missed in a method, if anything.</summary>
        public void RecordJoinLosses(string interpreter, string method, bool cutShort, bool lostPlaces)
        {
            if (cutShort)
            {
                RecordDiagnostic($"{interpreter} hit the joined-run limit in {method}; " +
                                 "results for this method are incomplete.");
            }

            if (lostPlaces)
            {
                RecordDiagnostic($"{interpreter} joined references to different places in {method}; " +
                                 "results for this method may be incomplete.");
            }
        }

        public DataFlowNode AddNode(string kind, string name, AssemblyMethodInfo method, string assemblyPath, bool isSource, bool isSink, IReadOnlyCollection<DataFlowPattern> matchedPatterns, string? category, string? symbol, string? typeName, string? code, int ilOffset, string? referencedAssembly = null)
        {
            var location = method.ResolveLocation(ilOffset, assemblyPath);
            var assemblyKey = Path.GetFullPath(string.IsNullOrWhiteSpace(method.AssemblyPath) ? assemblyPath : method.AssemblyPath);
            var nodeKey = $"{assemblyKey}\u001f{kind}\u001f{name}\u001f{symbol}\u001f{method.MetadataToken}\u001f{ilOffset}\u001f{isSource}\u001f{isSink}\u001f{category}\u001f{string.Join(',', matchedPatterns.Select(pattern => pattern.Pattern).Order(StringComparer.Ordinal))}";
            if (_nodesByKey.TryGetValue(nodeKey, out var existingNode))
            {
                return existingNode;
            }

            var path = TreePath(location.FilePath, assemblyKey);
            var purl = matchedPatterns.Select(pattern => pattern.Purl).FirstOrDefault(purl => !string.IsNullOrWhiteSpace(purl)) ??
                       ResolvePurl(method, assemblyPath, symbol, typeName, referencedAssembly);
            var node = new DataFlowNode
            {
                Id = $"dfn{++_nodeCounter}",
                Kind = kind,
                Name = name,
                Symbol = symbol,
                Type = typeName,
                Purl = purl,
                Code = TrimAssemblyCode(code ?? symbol ?? name),
                Path = path,
                FileName = SourceDocumentPaths.FileName(location.FilePath),
                Namespace = method.Namespace,
                ClassName = method.ContainingType.Split('.').LastOrDefault() ?? method.ContainingType,
                MethodName = method.Name,
                LineNumber = location.LineNumber,
                ColumnNumber = location.ColumnNumber,
                IsSource = isSource,
                IsSink = isSink,
                MatchedPatterns = matchedPatterns.Select(pattern => pattern.Pattern).Distinct(StringComparer.Ordinal).ToList(),
                Category = category,
                MethodIdentity = MethodIdentityFactory.FromParts(method.Symbol, null, method.Symbol, method.Symbol, method.AssemblyName, Path.GetFileName(assemblyPath), method.Namespace, method.ContainingType.Split('.').LastOrDefault() ?? method.ContainingType, method.Name, method.MetadataToken, purl, AnalysisEvidenceKind.AssemblyIlDirect),
                Evidence =
                [
                    new AnalysisEvidence
                    {
                        Kind = AnalysisEvidenceKind.AssemblyIlDirect,
                        Source = "assembly-il",
                        Description = "Data-flow node discovered from assembly IL analysis.",
                        FileName = SourceDocumentPaths.FileName(location.FilePath),
                        LineNumber = location.LineNumber,
                        ColumnNumber = location.ColumnNumber
                    }
                ],
                Properties =
                {
                    ["analysis"] = "assembly-il",
                    ["method"] = method.Symbol,
                    // The IL method id, so exploit chains resolve IL entry points (IL endpoint pass).
                    ["methodId"] = method.Symbol,
                    ["assembly"] = Path.GetFileName(assemblyPath),
                    ["ilOffset"] = ilOffset.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["metadataToken"] = $"0x{method.MetadataToken:x8}"
                }
            };
            if (_unresolvedDocuments.Contains((location.FilePath, assemblyKey)))
            {
                _unresolvedNodeIds.Add(node.Id);
            }

            if (Dependencies.IsDependency(assemblyKey))
            {
                node.Properties[TransparencyBuilder.ScopeProperty] = TransparencyBuilder.DependencyScope;
                if (purl is not null &&
                    _calledMethods.TryGetValue(assemblyKey, out var called) &&
                    called.Contains(method.MetadataToken))
                {
                    result.PackagesReachedThroughPackages.Add(purl);
                }
            }
            _sourceConfidence.Record(node, isSource, matchedPatterns);
            result.Nodes.Add(node);
            _nodesById[node.Id] = node;
            _nodesByKey[nodeKey] = node;
            return node;
        }

        public void AddEdges(IEnumerable<string> sourceIds, string targetId, string kind, AssemblyMethodInfo method, string assemblyPath, int ilOffset, string? label)
        {
            var location = method.ResolveLocation(ilOffset, assemblyPath);
            foreach (var sourceId in sourceIds.Distinct(StringComparer.Ordinal))
            {
                AddEdge(new DataFlowEdge
                {
                    Id = string.Empty,
                    SourceId = sourceId,
                    TargetId = targetId,
                    Kind = kind,
                    Label = label,
                    Path = TreePath(location.FilePath, string.IsNullOrWhiteSpace(method.AssemblyPath) ? assemblyPath : method.AssemblyPath),
                    FileName = SourceDocumentPaths.FileName(location.FilePath),
                    LineNumber = location.LineNumber,
                    ColumnNumber = location.ColumnNumber
                });
            }
        }

        /// <summary>Adds an edge with the next id and the packages of its ends, unless there is one like it.</summary>
        private void AddEdge(DataFlowEdge edge)
        {
            if (!_edgeKeys.Add($"{edge.SourceId}\u001f{edge.TargetId}\u001f{edge.Kind}\u001f{edge.Label}"))
            {
                return;
            }

            edge.Id = $"dfe{++_edgeCounter}";
            edge.SourcePurl = _nodesById.GetValueOrDefault(edge.SourceId)?.Purl;
            edge.TargetPurl = _nodesById.GetValueOrDefault(edge.TargetId)?.Purl;
            result.Edges.Add(edge);
            if (!_outgoingEdgesBySource.TryGetValue(edge.SourceId, out var outgoing))
            {
                outgoing = [];
                _outgoingEdgesBySource[edge.SourceId] = outgoing;
            }
            outgoing.Add(edge);
        }

        /// <summary>
        ///     Whether an assembly flow is one the source pass already claimed: its sink line
        ///     sits inside a claimed span (outside the span's excluded parts), and the claim
        ///     has not been consumed by an earlier flow of the same assembly and fingerprint.
        ///     Consumption is what keeps the second of two same-sink calls inside one
        ///     claimed statement — both conditional arms anchor on the statement's first
        ///     line, so no span can tell them apart, but the source pass claimed only one.
        /// </summary>
        private bool IsClaimedFlow(string assemblyPath, string fingerprint, List<DataFlowAnalyzer.SinkStatementSpan> claimed, int sinkLine, int sinkColumn)
        {
            if (claimed.Count == 0)
            {
                return true;
            }

            for (var index = 0; index < claimed.Count; index++)
            {
                var span = claimed[index];
                if (!span.Mapped && !span.Contains(sinkLine, sinkColumn))
                {
                    continue;
                }

                if (result.ConsumedSinkClaims.Add((assemblyPath, fingerprint, index)))
                {
                    return true;
                }
            }

            return false;
        }

        public void AddSlice(AssemblyTaint trace, DataFlowNode sinkNode, string assemblyPath, DataFlowPattern? sinkPattern, string? sinkArgument, int sinkArgumentIndex)
        {
            var firstSource = trace.NodeIds.FirstOrDefault(id => _nodesById.TryGetValue(id, out var candidate) && candidate.IsSource) ?? trace.NodeIds.First();
            var sliceKey = $"{firstSource}\u001f{sinkNode.Id}\u001f{sinkArgumentIndex}\u001f{sinkArgument}";
            if (!_sliceKeys.Add(sliceKey))
            {
                return;
            }

            _nodesById.TryGetValue(firstSource, out var sourceNode);
            var nodeIds = trace.NodeIds.Concat([sinkNode.Id]).Distinct(StringComparer.Ordinal).ToList();
            var nodeIdSet = nodeIds.ToHashSet(StringComparer.Ordinal);
            var edgeIds = nodeIds
                .Where(nodeId => _outgoingEdgesBySource.ContainsKey(nodeId))
                .SelectMany(nodeId => _outgoingEdgesBySource[nodeId])
                .Where(edge => nodeIdSet.Contains(edge.TargetId))
                .Select(edge => edge.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var sliceNodes = nodeIds.Select(nodeId => _nodesById.TryGetValue(nodeId, out var node) ? node : null).Where(node => node is not null).ToList();
            // The source pass already reported this exact flow on a built tree (issue #131):
            // flows only this pass finds, package-internal ones included, keep their
            // assembly-il evidence. This pass only reads the set: adding to it would merge two
            // distinct assembly flows that share a file and sink name.
            // Since issue #162 the fingerprint holds no lines: the passes anchor a node
            // differently (the source pass on Roslyn syntax, this pass on the statement's
            // sequence point), so no line matches across passes and a key that held them left
            // every flow reported once per pass. A claimed key is this flow when the sink sits
            // inside a claimed sink's statement or the header part of one (a compound
            // statement's claim covers only the part that holds its sink), because both passes
            // anchor a statement alike; a sink outside every claimed statement and header of
            // the key is another call site of the same sink name, a distinct flow the source
            // walk did not find. A file with line
            // directives maps the PDB's lines away from the source pass's physical ones, so
            // there the key alone decides.
            // A node whose document did not resolve into the tree carries only a file name, so
            // such a flow is compared with the source pass's name-keyed fingerprints.
            var byFileName = _unresolvedNodeIds.Contains(sourceNode!.Id) || _unresolvedNodeIds.Contains(sinkNode.Id);
            var fingerprint = DataFlowAnalyzer.SliceFingerprint(sourceNode, sinkNode, sinkPattern?.Category ?? sinkNode.Category, sinkArgumentIndex, byFileName);
            if ((byFileName ? result.SliceNameFingerprints : result.SliceFingerprints) is { } fingerprints
                && fingerprints.TryGetValue(fingerprint, out var claimed)
                && IsClaimedFlow(assemblyPath, fingerprint, claimed, sinkNode.LineNumber, sinkNode.ColumnNumber))
            {
                return;
            }

            var patternPurls = new[] { sinkPattern?.Purl, sourceNode?.Purl, sinkNode.Purl }.Where(purl => !string.IsNullOrWhiteSpace(purl));

            // Categories whose safety depends on a guard the IL interpreter cannot see (the XXE
            // hardening markers and hardened-symbol map are source-mode only). Reporting them at
            // the source-mode confidence would assert hardening knowledge this mode lacks, so the
            // slice is downgraded to Low (which also demotes its severity one rank) and says why.
            var sliceCategory = sinkPattern?.Category ?? sinkNode.Category;
            var guardDependent = sliceCategory is not null && GuardDependentCategories.Contains(sliceCategory);
            // The slice's confidence is the lower of its endpoints' patterns and the severity
            // demotion applies once whichever endpoint matched the Low-confidence one (issue
            // #167): a source pattern with Confidence Low demotes the slice like a sink pattern
            // with Confidence Low already does. The guard-dependent downgrade stays the floor.
            var effectiveConfidence = TransparencyBuilder.LowerConfidence(_sourceConfidence.Of(sourceNode), guardDependent ? "Low" : sinkPattern?.Confidence ?? "Medium");
            var guardDependentNote = guardDependent
                ? "; parser hardening is not observable in IL, so this flow is unconfirmed"
                : string.Empty;

            // A flow whose every node lies in a dependency assembly is the package's own
            // behaviour (issue #78): it stays in the graph, scoped and capped at low severity.
            // A source seeded from a route the application exposes is the application's own entry
            // point even when the handler's IL lives in a package (issue #142's M18: a base
            // action in a package under the application's controller), so such a slice keeps
            // application scope. A route a package exposes itself does not lift its flows.
            var dependencyScoped = sliceNodes.Count > 0 && sliceNodes.All(node => TransparencyBuilder.IsDependencyNode(node!)) &&
                                   !(sourceNode is not null && ApplicationRouteSources.Contains(sourceNode.Id));
            var severity = TransparencyBuilder.SeverityForPattern(sliceCategory, sinkPattern?.Severity, effectiveConfidence);
            var dependencyNote = dependencyScoped ? "; the flow stays inside dependency code" : string.Empty;
            result.Slices.Add(new DataFlowSlice
            {
                Id = $"dfs{++_sliceCounter}",
                SourceId = firstSource,
                SinkId = sinkNode.Id,
                NodeIds = nodeIds,
                EdgeIds = edgeIds,
                SourceCategory = sourceNode?.Category,
                SinkCategory = sinkPattern?.Category ?? sinkNode.Category,
                SourcePurl = sourceNode?.Purl,
                SinkPurl = sinkNode.Purl,
                Purls = sliceNodes.Select(node => node!.Purl).Concat(patternPurls).Where(purl => !string.IsNullOrWhiteSpace(purl)).Distinct(StringComparer.Ordinal).ToList()!,
                SinkArgument = sinkArgument,
                SinkArgumentIndex = sinkArgumentIndex,
                TaintKinds = trace.TaintKinds.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                FieldPaths = trace.FieldPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Confidence = effectiveConfidence,
                Severity = dependencyScoped ? TransparencyBuilder.DependencySeverity(severity) : severity,
                // Invariant culture, matching the source-mode summaries: a negative argument
                // index must not pick up a locale minus sign (issue #63).
                Summary = string.Create(CultureInfo.InvariantCulture, $"Assembly IL data flows from {firstSource} to {sinkNode.Name} argument {sinkArgumentIndex}{guardDependentNote}{dependencyNote}."),
                Scope = dependencyScoped ? TransparencyBuilder.DependencyScope : null
            });
        }

        private static string TrimAssemblyCode(string code)
        {
            code = code.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
            return code.Length <= 240 ? code : code[..240] + "…";
        }
    }

    /// <summary>
    ///     One instruction; <c>Constrained</c> is the type token of a <c>constrained.</c> prefix before it.
    /// </summary>
    private sealed record AssemblyInstruction(int Offset, int NextOffset, OpCode OpCode, object? Operand,
        int? Constrained = null);
    private sealed record AssemblySignatureInfo(int ParameterCount, bool HasThis, bool ReturnsVoid, string ReturnType, IReadOnlyList<string> ParameterTypes);
    internal sealed record AssemblyMemberInfo(string Symbol, string Name, string ContainingType, int ParameterCount, bool HasThis, bool ReturnsVoid, string ReturnType, IReadOnlyList<string>? ParameterTypes = null, string? ReferencedAssembly = null, string? DeclaringAssembly = null)
    {
        // ReferencedAssembly: the display name (with version) of the assembly a member reference's
        // type scope names, the identity the compiler bound the call to (issue #148).
        /// <summary>The rendered parameter types when known (member references render them): instantiation evidence for the reachable walk's type analysis (issue #120).</summary>
        public IReadOnlyList<string> RenderedParameterTypes => ParameterTypes ?? [];
    }
    private readonly record struct CalleeParameter(string? Name, bool IsOut);
    private sealed record AssemblyMethodSymbolParts(string Namespace, string ClassName, string MethodName);
    private sealed record AssemblySourceLocation(string FilePath, int LineNumber, int ColumnNumber);
    private sealed record AssemblySequencePoint(int Offset, string FilePath, int LineNumber, int ColumnNumber);
    private sealed record AssemblyLocalScope(int Index, string Name, int StartOffset, int Length)
    {
        public bool Contains(int offset) => offset >= StartOffset && offset < StartOffset + Length;
    }
    private sealed record AssemblyMethodInfo(string Symbol, string Name, string ContainingType, string Namespace, string AssemblyName, string ReturnType, string AssemblyPath, int MetadataToken, IReadOnlyList<AssemblySequencePoint> SourceLocations)
    {
        public AssemblySourceLocation ResolveLocation(int ilOffset, string assemblyPath)
        {
            var point = SourceLocations.Where(candidate => candidate.Offset <= ilOffset).OrderByDescending(candidate => candidate.Offset).FirstOrDefault();
            return point is null
                ? new AssemblySourceLocation(assemblyPath, Math.Max(1, ilOffset), 1)
                : new AssemblySourceLocation(point.FilePath, Math.Max(1, point.LineNumber), Math.Max(1, point.ColumnNumber));
        }
    }

    private sealed class AssemblySourceMap(Dictionary<int, List<AssemblySequencePoint>> locationsByMethodToken, Dictionary<int, List<AssemblyLocalScope>> localsByMethodToken)
    {
        public static AssemblySourceMap Empty { get; } = new([], []);
        public IReadOnlyList<AssemblySequencePoint> GetLocations(int methodToken) => locationsByMethodToken.TryGetValue(methodToken, out var locations) ? locations : [];
        public string? GetLocalName(int methodToken, int localIndex, int ilOffset) => localsByMethodToken.TryGetValue(methodToken, out var locals)
            ? locals.Where(local => local.Index == localIndex && local.Contains(ilOffset)).OrderBy(local => local.Length).Select(local => local.Name).FirstOrDefault() ?? locals.FirstOrDefault(local => local.Index == localIndex)?.Name
            : null;
    }

    /// <summary>
    ///     The order in which a summary's sink categories are offered to a call site: the most
    ///     severe category first (<see cref="TransparencyBuilder.SeverityForCategory" />), ties in
    ///     ordinal order. A slice through a summary takes the first category its taint is not
    ///     sanitized for, so the slice's category and severity depend on the categories the
    ///     callee reaches, not on the order the summary rounds found them.
    /// </summary>
    private static int CompareSinkCategories(string left, string right)
    {
        var bySeverity = CategorySeverityRank(right).CompareTo(CategorySeverityRank(left));
        return bySeverity != 0 ? bySeverity : string.CompareOrdinal(left, right);
    }

    private static int CategorySeverityRank(string category) => TransparencyBuilder.SeverityForCategory(category) switch
    {
        "high" => 3,
        "medium" => 2,
        "low" => 1,
        _ => 0
    };

    /// <summary>The highest-ranked category among the patterns (<see cref="CompareSinkCategories" />), or null when none names one.</summary>
    private static string? RankedCategory(IEnumerable<DataFlowPattern> patterns)
    {
        string? best = null;
        foreach (var category in patterns.Select(pattern => pattern.Category))
        {
            if (!string.IsNullOrWhiteSpace(category) && (best is null || CompareSinkCategories(category, best) < 0))
            {
                best = category;
            }
        }

        return best;
    }

    private sealed class AssemblyMethodSummary(string method)
    {
        public string Method { get; } = method;
        public List<int> ReturnParameterIndexes { get; } = [];
        public List<int> SinkParameterIndexes { get; } = [];
        /// <summary>Parameters this method forwards as a copy sink's destination: a call site passing a MemoryStream there writes no file (the IL twin of the source summary's field).</summary>
        public List<int> MemoryDestinationParameterIndexes { get; } = [];
        public List<string> SinkCategories { get; } = [];

        /// <summary>The sink categories each parameter reaches (the IL twin of the source summary's field).</summary>
        public Dictionary<int, List<string>> ParameterSinkCategories { get; } = [];

        /// <summary>Fields whose value the method returns (a getter, a helper reading object state).</summary>
        public List<AssemblyFieldRef> ReturnFields { get; } = [];
        /// <summary>Source patterns of the values the method returns (a helper that returns a source).</summary>
        public List<DataFlowPattern> ReturnSources { get; } = [];
        /// <summary>Members of the receiver whose value reaches a sink, with the sink's category (<c>Go() =&gt; Process.Start(command)</c>).</summary>
        public List<(AssemblyFieldRef Field, string Category)> SinkFields { get; } = [];

        /// <summary>Sources the method writes through a by-reference parameter (<c>out value</c>).</summary>
        public List<(int Parameter, DataFlowPattern Source)> RefSources { get; } = [];

        public bool AddRefSource(int parameter, DataFlowPattern source)
        {
            if (RefSources.Contains((parameter, source))) return false;
            RefSources.Add((parameter, source));
            return true;
        }

        /// <summary>Fields whose value the method writes through a by-reference parameter (<c>value = _field</c>).</summary>
        public List<(int Parameter, AssemblyFieldRef Field)> RefFields { get; } = [];

        public bool AddRefField(int parameter, AssemblyFieldRef field)
        {
            if (RefFields.Contains((parameter, field))) return false;
            RefFields.Add((parameter, field));
            return true;
        }

        public bool AddSinkField(AssemblyFieldRef field, string category)
        {
            if (SinkFields.Any(existing => existing.Field.Key == field.Key && existing.Category == category)) return false;
            SinkFields.Add((field, category));
            return true;
        }

        /// <summary>Parameter (or <see cref="ReceiverIndex" />) values the method stores into a field (a setter, <c>Set(x)</c>).</summary>
        public List<(int Parameter, AssemblyFieldRef Field)> FieldStores { get; } = [];

        public void AddReturnParameter(int index) => AddUnique(ReturnParameterIndexes, index);
        public void AddMemoryDestinationParameter(int index) => AddUnique(MemoryDestinationParameterIndexes, index);
        public bool AddReturnField(AssemblyFieldRef field)
        {
            if (ReturnFields.Any(existing => existing.Key == field.Key)) return false;
            ReturnFields.Add(field);
            return true;
        }

        public bool AddReturnSource(DataFlowPattern pattern)
        {
            if (ReturnSources.Contains(pattern)) return false;
            ReturnSources.Add(pattern);
            return true;
        }

        public bool AddFieldStore(int parameter, AssemblyFieldRef field)
        {
            if (FieldStores.Any(existing => existing.Parameter == parameter && existing.Field.Key == field.Key)) return false;
            FieldStores.Add((parameter, field));
            return true;
        }

        public void AddSinks(List<int> parameters, IEnumerable<string> categories)
        {
            foreach (var parameter in parameters)
            {
                AddUnique(SinkParameterIndexes, parameter);
                ParameterSinkCategories.TryAdd(parameter, []);
            }

            foreach (var category in categories)
            {
                AddSinkCategory(SinkCategories, category);
                foreach (var parameter in parameters)
                {
                    AddSinkCategory(ParameterSinkCategories[parameter], category);
                }
            }
        }

        /// <summary>
        ///     Adds a category in rank order (<see cref="CompareSinkCategories" />), so the first
        ///     entry a sink takes is the most severe one the method reaches, never the one the
        ///     earliest summary round happened to see.
        /// </summary>
        private static void AddSinkCategory(List<string> categories, string category)
        {
            if (categories.Contains(category, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            var at = categories.FindIndex(held => CompareSinkCategories(held, category) > 0);
            categories.Insert(at < 0 ? categories.Count : at, category);
        }

        /// <summary>
        ///     Folds a fresh build of the same method into this summary. Every member but the sink
        ///     categories only grows; the categories are the latest build's, so a category an
        ///     earlier round derived from a callee summary that was not settled yet does not
        ///     outlive it.
        /// </summary>
        public bool Merge(AssemblyMethodSummary other)
        {
            var changed = false;
            foreach (var index in other.ReturnParameterIndexes) changed |= AddUnique(ReturnParameterIndexes, index);
            foreach (var index in other.SinkParameterIndexes) changed |= AddUnique(SinkParameterIndexes, index);
            foreach (var index in other.MemoryDestinationParameterIndexes) changed |= AddUnique(MemoryDestinationParameterIndexes, index);
            foreach (var field in other.ReturnFields) changed |= AddReturnField(field);
            foreach (var pattern in other.ReturnSources) changed |= AddReturnSource(pattern);
            foreach (var (parameter, field) in other.FieldStores) changed |= AddFieldStore(parameter, field);
            foreach (var (field, category) in other.SinkFields) changed |= AddSinkField(field, category);
            foreach (var (parameter, source) in other.RefSources) changed |= AddRefSource(parameter, source);
            foreach (var (parameter, field) in other.RefFields) changed |= AddRefField(parameter, field);
            if (!SinkCategories.SequenceEqual(other.SinkCategories, StringComparer.OrdinalIgnoreCase))
            {
                SinkCategories.Clear();
                SinkCategories.AddRange(other.SinkCategories);
                changed = true;
            }
            foreach (var (parameter, categories) in other.ParameterSinkCategories)
            {
                if (ParameterSinkCategories.TryGetValue(parameter, out var held) &&
                    held.SequenceEqual(categories, StringComparer.OrdinalIgnoreCase)) continue;
                ParameterSinkCategories[parameter] = [.. categories];
                changed = true;
            }
            return changed;
        }

        private static bool AddUnique(List<int> values, int value)
        {
            if (values.Contains(value)) return false;
            values.Add(value);
            values.Sort();
            return true;
        }
    }

    /// <summary>
    ///     The method summaries a call site can find. Summaries are kept under their declaring
    ///     assembly and symbol (<c>assembly\u001fsymbol</c>); a call finds its callee's exact
    ///     symbol in that assembly first, then the symbol opened over its generic argument
    ///     lists (issue #158), in that assembly and along its type forwarders. The bare and open
    ///     indexes are kept up to date as summaries are added; a key two summaries claim is
    ///     ambiguous and answers nothing, so no index depends on the order summaries arrive in.
    /// </summary>
    private sealed class AssemblySummaryLookup(Dictionary<string, AssemblyMethodSummary> summaries) : IReadOnlyDictionary<string, AssemblyMethodSummary>
    {
        private const char Separator = '\u001f';

        /// <summary>Told each question a call site asks, answered or not, as <see cref="QuestionFor" /> names it.</summary>
        public Action<string>? Asked { get; set; }

        /// <summary>The symbol opened over its generic arguments: every key a summary can answer to opens to the same one.</summary>
        public static string QuestionFor(string symbol) => DependencyReachIndex.OpenCallSymbol(symbol);

        private readonly Dictionary<string, AssemblyMethodSummary> _byAssemblyOpen = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AssemblyMethodSummary> _bySymbol = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AssemblyMethodSummary> _byOpenSymbol = new(StringComparer.Ordinal);

        // Keys a second summary claimed: they answer nothing. Two claims of one key, whether
        // two symbols opening to one key or one symbol in two assemblies, say the key cannot
        // tell the candidates apart, and answering with either would depend on which assembly
        // settled first.
        private readonly HashSet<string> _ambiguous = new(StringComparer.Ordinal);

        // The type forwarders of the analyzed assemblies: forwarding assembly, then the
        // forwarded type's full name, then the assembly it moved to. A facade swap leaves a
        // call or a field reference naming the facade while the summary and the stored field
        // taint live under the assembly that declares the type.
        private readonly Dictionary<string, Dictionary<string, string>> _forwarders = new(StringComparer.Ordinal);

        public int Count => summaries.Count;
        public IEnumerable<string> Keys => summaries.Keys;
        public IEnumerable<AssemblyMethodSummary> Values => summaries.Values;
        public bool ContainsKey(string key) => TryGetValue(key, out _);

        /// <summary>Stores a summary under its assembly-scoped key and indexes a new key.</summary>
        public void Set(string key, AssemblyMethodSummary summary)
        {
            if (!summaries.TryAdd(key, summary))
            {
                summaries[key] = summary;
                return;
            }

            var separator = key.IndexOf(Separator);
            var symbol = separator >= 0 ? key[(separator + 1)..] : key;
            var openSymbol = DependencyReachIndex.OpenCallSymbol(symbol);
            AddIndex(_bySymbol, symbol, summary);
            AddIndex(_byOpenSymbol, openSymbol, summary);
            if (separator > 0)
            {
                AddIndex(_byAssemblyOpen, $"{key.AsSpan(0, separator)}{Separator}{openSymbol}", summary);
            }
        }

        /// <summary>
        ///     Claims one key for a summary. A second summary claiming the same key (another
        ///     symbol, or the same symbol under another assembly) makes it ambiguous, and it
        ///     answers nothing. A summary is indexed once, when its assembly-scoped key is first
        ///     stored, so the same object never claims a key twice.
        /// </summary>
        private void AddIndex(Dictionary<string, AssemblyMethodSummary> index, string key, AssemblyMethodSummary summary)
        {
            if (_ambiguous.Contains(key))
            {
                return;
            }

            if (index.TryGetValue(key, out var existing))
            {
                if (!ReferenceEquals(existing, summary))
                {
                    _ambiguous.Add(key);
                    index.Remove(key);
                }

                return;
            }

            index[key] = summary;
        }

        /// <summary>
        ///     Indexes one analyzed assembly's type forwarders, ahead of any summary or body. Two
        ///     analyzed files of one name that forward a type to different assemblies keep the
        ///     ordinally first target, so the index does not depend on the order of the files.
        /// </summary>
        internal void RegisterTypeForwarders(MetadataReader reader)
        {
            string ownName;
            try
            {
                ownName = OwnAssemblyName(reader);
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentOutOfRangeException)
            {
                return;
            }

            foreach (var (fullName, target) in TypeForwarding.Read(reader))
            {
                if (!_forwarders.TryGetValue(ownName, out var rows))
                {
                    _forwarders[ownName] = rows = new Dictionary<string, string>(StringComparer.Ordinal);
                }

                if (!rows.TryGetValue(fullName, out var existing) || string.CompareOrdinal(target, existing) < 0)
                {
                    rows[fullName] = target;
                }
            }
        }

        /// <summary>The assembly that declares a type named through <paramref name="assemblyName" />, following the analyzed forwarders.</summary>
        public string ResolveForwardedType(string assemblyName, string typeFullName) =>
            _forwarders.Count == 0
                ? assemblyName
                : TypeForwarding.Resolve(assemblyName, current => _forwarders.TryGetValue(current, out var rows) && rows.TryGetValue(typeFullName, out var target) ? target : null);

        /// <summary>The whole-set lookup by bare symbol, exact then open.</summary>
        public bool TryGetValue(string key, out AssemblyMethodSummary summary) => TryGetValue(key, openFallback: true, out summary);

        /// <summary>
        ///     The whole-set lookup by bare symbol. The open key answers only a closed-generic
        ///     call site, whose symbol names an instantiated shape no definition is keyed by; and
        ///     a key two distinct symbols claimed answers nothing.
        /// </summary>
        public bool TryGetValue(string key, bool openFallback, out AssemblyMethodSummary summary)
        {
            if (summaries.TryGetValue(key, out summary!) || _bySymbol.TryGetValue(key, out summary!))
            {
                return true;
            }

            return openFallback && _byOpenSymbol.TryGetValue(DependencyReachIndex.OpenCallSymbol(key), out summary!);
        }

        /// <summary>
        ///     The summary of the call's own shape: resolved inside the assembly the call's parent
        ///     type names (issue #128), so another assembly's same-symboled method never answers a
        ///     call, then along that assembly's type forwarders to the assembly that really
        ///     declares the type (a facade swap put a forwarding copy beside the app and the flow
        ///     into the forwarded callee's own sink was lost). The open key answers only a closed
        ///     generic call site, whose symbol names an instantiated shape no definition is keyed
        ///     by; a non-generic call's symbol is a definition's own shape and answers exactly or
        ///     not at all. A parent that resolves to no assembly keeps the whole-set lookup,
        ///     which is what those shapes always had.
        /// </summary>
        public bool TryGetScoped(string? declaringAssembly, string symbol, bool openFallback, out AssemblyMethodSummary? summary)
        {
            Asked?.Invoke(QuestionFor(symbol));
            if (declaringAssembly is null)
            {
                return TryGetValue(symbol, openFallback, out summary);
            }

            return FindAlongForwarders(declaringAssembly, symbol, openFallback, out summary) ||
                   openFallback && FindAlongForwarders(declaringAssembly, DependencyReachIndex.OpenCallSymbol(symbol), openFallback, out summary);
        }

        /// <summary>One key tried in the named assembly, then along its forwarders (<see cref="TypeForwarding.Walk" />).</summary>
        private bool FindAlongForwarders(string declaringAssembly, string symbol, bool openFallback, out AssemblyMethodSummary? summary)
        {
            AssemblyMethodSummary? found = null;
            var openSymbol = openFallback ? DependencyReachIndex.OpenCallSymbol(symbol) : null;
            var hit = TypeForwarding.Walk(declaringAssembly,
                current => summaries.TryGetValue($"{current}{Separator}{symbol}", out found) ||
                           openSymbol is not null && _byAssemblyOpen.TryGetValue($"{current}{Separator}{openSymbol}", out found),
                current => ForwarderTarget(current, symbol));
            summary = hit ? found : null;
            return hit;
        }

        /// <summary>
        ///     The assembly a forwarder of <paramref name="assemblyName" /> sends
        ///     <paramref name="symbol" />'s containing type to; null when none does. The type is a
        ///     prefix of the symbol that the next character ends as a type name: a member, an
        ///     arity marker, an argument list or a nested type (so <c>Lib.Shell.Echo</c> meets
        ///     the <c>Lib.Shell</c> row and <c>Lib.ShellX.Echo</c> does not). Prefixes are tried
        ///     shortest first, one dictionary probe each.
        /// </summary>
        private string? ForwarderTarget(string assemblyName, string symbol)
        {
            if (!_forwarders.TryGetValue(assemblyName, out var rows))
            {
                return null;
            }

            var byName = rows.GetAlternateLookup<ReadOnlySpan<char>>();
            var end = symbol.IndexOfAny(['(', '<']);
            if (end < 0)
            {
                end = symbol.Length - 1;
            }

            for (var position = 1; position <= end && position < symbol.Length; position++)
            {
                if (symbol[position] is '.' or '<' or '`' or '+' or '/' && byName.TryGetValue(symbol.AsSpan(0, position), out var target))
                {
                    return target;
                }
            }

            return null;
        }

        public AssemblyMethodSummary this[string key] => TryGetValue(key, out var summary) ? summary : throw new KeyNotFoundException(key);

        public IEnumerator<KeyValuePair<string, AssemblyMethodSummary>> GetEnumerator() => summaries.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => ((System.Collections.IEnumerable)summaries).GetEnumerator();
    }

    private sealed partial class AssemblyMethodState(List<AssemblyTaint?> stack, Dictionary<int, AssemblyTaint?> locals,
        Dictionary<int, AssemblyTaint?> arguments)
        : IFlowState<AssemblyMethodState, AssemblyTaint>, IReferenceState<AssemblyTaint>
    {
        public IlRegionState<AssemblyTaint> Regions { get; private init; } = new();

        public List<AssemblyTaint?> Stack { get; } = stack;
        public Dictionary<int, AssemblyTaint?> Locals { get; } = locals;
        public Dictionary<int, AssemblyTaint?> Arguments { get; } = arguments;
        public Dictionary<string, AssemblyTaint?> Fields { get; } = new(StringComparer.Ordinal);

        // Object identity: the `newobj` site (its IL offset) a stack value, local or argument
        // holds, and the member state of each such object, keyed like source mode's receiver
        // members. A reassigned variable holds a new identity and none of the old one's state.
        public List<int?> Origins { get; private init; } = [.. stack.Select(_ => (int?)null)];
        public Dictionary<int, int> LocalOrigins { get; private init; } = [];
        public Dictionary<int, int> ArgumentOrigins { get; private init; } = [];
        public Dictionary<(int Origin, string Field), (AssemblyTaint? Taint, string Key)> InstanceFields { get; private init; } = [];

        // The fields whose clean value hides a taint: a path that never wrote such a field reads
        // the taint stored for it, or its owner's, where this one reads a clean value.
        private HashSet<(int? Origin, string Field)> HidingFields { get; init; } = [];

        public void StoreField(string field, AssemblyTaint? taint, bool hidesTaint)
        {
            Fields[field] = taint;
            NoteHiding((null, field), hidesTaint);
        }

        public void StoreInstanceField(int origin, string field, string key, AssemblyTaint? taint, bool hidesTaint)
        {
            InstanceFields[(origin, field)] = (taint, key);
            NoteHiding((origin, field), hidesTaint);
        }

        private void NoteHiding((int? Origin, string Field) field, bool hidesTaint)
        {
            if (hidesTaint)
            {
                HidingFields.Add(field);
            }
            else
            {
                HidingFields.Remove(field);
            }
        }

        // The method a delegate object wraps: keyed by the `newobj` site of the delegate, whose
        // function-pointer argument a `ldftn` loaded in this method (issue #158). Invoke on the
        // object is a call to that method; the arguments are its arguments. The bound receiver
        // rides along: an instance target's `this` is the display class or object the delegate
        // was built over, whose members hold the captured state.
        public Dictionary<int, (AssemblyMemberInfo Target, AssemblyTaint? ReceiverTaint, int? ReceiverOrigin)> DelegateTargets { get; private init; } = [];

        public void Push(AssemblyTaint? taint) => Push(taint, null);

        public void Push(AssemblyTaint? taint, int? origin)
        {
            Stack.Add(taint);
            Origins.Add(origin);
        }

        public AssemblyTaint? Pop() => PopWithOrigin().Taint;

        public void ClearStack()
        {
            Stack.Clear();
            Origins.Clear();
        }

        public (AssemblyTaint? Taint, int? Origin) PopWithOrigin()
        {
            if (Stack.Count == 0) return (null, null);
            var value = Stack[^1];
            Stack.RemoveAt(Stack.Count - 1);
            int? origin = null;
            if (Origins.Count > 0)
            {
                origin = Origins[^1];
                Origins.RemoveAt(Origins.Count - 1);
            }

            return (value, origin);
        }

        public int? TopOrigin => Origins.Count > 0 ? Origins[^1] : null;

        public AssemblyMethodState Clone()
        {
            var clone = new AssemblyMethodState([.. Stack], new Dictionary<int, AssemblyTaint?>(Locals), new Dictionary<int, AssemblyTaint?>(Arguments))
            {
                Regions = Regions.Clone(),
                Origins = [.. Origins],
                LocalOrigins = new Dictionary<int, int>(LocalOrigins),
                ArgumentOrigins = new Dictionary<int, int>(ArgumentOrigins),
                InstanceFields = new Dictionary<(int Origin, string Field), (AssemblyTaint? Taint, string Key)>(InstanceFields),
                HidingFields = [.. HidingFields],
                DelegateTargets = new Dictionary<int, (AssemblyMemberInfo Target, AssemblyTaint? ReceiverTaint, int? ReceiverOrigin)>(DelegateTargets)
            };
            foreach (var (key, value) in Fields) clone.Fields[key] = value;
            return clone;
        }
        public string Signature(TaintKeys keys) =>
            StackSignature(Stack, Origins, keys.KeyOf) +
            ";L=" + SlotSignature(Locals, LocalOrigins, keys.KeyOf) +
            ";A=" + SlotSignature(Arguments, ArgumentOrigins, keys.KeyOf) +
            FieldSignature(keys) + Regions.Signature(keys.KeyOf);

        // What a field written on this path reads differently from one never written: a clean
        // value that hides a taint, and a taint in an object this method built. A taint in any
        // other field is stored for the program, so both paths read it, and a clean value with
        // nothing to hide reads clean on both. A state for each of those ran async bodies into
        // the state budget.
        private string FieldSignature(TaintKeys keys)
        {
            var fields = Fields.Where(field => HidingFields.Contains((null, field.Key)))
                .OrderBy(field => field.Key, StringComparer.Ordinal)
                .Select(field => $"{field.Key}:{keys.KeyOf(field.Value)}")
                .Concat(InstanceFields.Where(field => field.Value.Taint is not null || HidingFields.Contains((field.Key.Origin, field.Key.Field))).OrderBy(field => field.Key.Origin).ThenBy(field => field.Key.Field, StringComparer.Ordinal)
                    .Select(field => string.Create(
                        CultureInfo.InvariantCulture,
                        $"{field.Key.Origin}.{field.Key.Field}:{keys.KeyOf(field.Value.Taint)}")));
            var signature = string.Join(',', fields);
            return signature.Length == 0 ? string.Empty : ";F=" + signature;
        }
    }

    private sealed partial class AssemblySummaryState(List<AssemblySummaryTaint?> stack,
        Dictionary<int, AssemblySummaryTaint?> locals, Dictionary<int, AssemblySummaryTaint?> arguments)
        : IFlowState<AssemblySummaryState, AssemblySummaryTaint>, IReferenceState<AssemblySummaryTaint>
    {
        public IlRegionState<AssemblySummaryTaint> Regions { get; private init; } = new();

        public List<AssemblySummaryTaint?> Stack { get; } = stack;
        public Dictionary<int, AssemblySummaryTaint?> Locals { get; } = locals;
        public Dictionary<int, AssemblySummaryTaint?> Arguments { get; } = arguments;

        // The construction that produced each stack value (the IL offset of its newobj or
        // ldftn), and the same for locals and arguments: an Invoke is only rewritten to the
        // method's own ldftn target when its receiver is the delegate object a newobj in this
        // method built.
        public List<int?> Origins { get; private init; } = [.. stack.Select(_ => (int?)null)];
        public Dictionary<int, int> LocalOrigins { get; private init; } = [];
        public Dictionary<int, int> ArgumentOrigins { get; private init; } = [];

        // What this path stored in the fields the method also reads, by their metadata tokens.
        public Dictionary<int, AssemblySummaryTaint?> StoredFields { get; private init; } = [];

        // The delegate-construction sites (newobj offsets) this path reached: each took this
        // method's ldftn pointer as its last argument.
        public HashSet<int> DelegateCtorSites { get; private init; } = [];

        public void Push(AssemblySummaryTaint? taint) => Push(taint, null);

        public void Push(AssemblySummaryTaint? taint, int? origin)
        {
            Stack.Add(taint);
            Origins.Add(origin);
        }

        public AssemblySummaryTaint? Pop() => PopWithOrigin().Taint;

        public void ClearStack()
        {
            Stack.Clear();
            Origins.Clear();
        }

        public int? TopOrigin => Origins.Count > 0 ? Origins[^1] : null;

        public (AssemblySummaryTaint? Taint, int? Origin) PopWithOrigin()
        {
            if (Stack.Count == 0) return (null, null);
            var value = Stack[^1];
            Stack.RemoveAt(Stack.Count - 1);
            int? origin = null;
            if (Origins.Count > 0)
            {
                origin = Origins[^1];
                Origins.RemoveAt(Origins.Count - 1);
            }

            return (value, origin);
        }

        public AssemblySummaryState Clone() => new([.. Stack], new Dictionary<int, AssemblySummaryTaint?>(Locals), new Dictionary<int, AssemblySummaryTaint?>(Arguments))
        {
            Regions = Regions.Clone(),
            Origins = [.. Origins],
            LocalOrigins = new Dictionary<int, int>(LocalOrigins),
            ArgumentOrigins = new Dictionary<int, int>(ArgumentOrigins),
            StoredFields = new Dictionary<int, AssemblySummaryTaint?>(StoredFields),
            DelegateCtorSites = [.. DelegateCtorSites]
        };

        /// <summary>Points every copy of <paramref name="value" /> (by reference: one array object) at <paramref name="replacement" />.</summary>
        public void Replace(AssemblySummaryTaint value, AssemblySummaryTaint replacement)
        {
            for (var index = 0; index < Stack.Count; index++)
            {
                if (ReferenceEquals(Stack[index], value)) Stack[index] = replacement;
            }
            foreach (var slot in Locals.Where(pair => ReferenceEquals(pair.Value, value)).Select(pair => pair.Key).ToList()) Locals[slot] = replacement;
            foreach (var slot in Arguments.Where(pair => ReferenceEquals(pair.Value, value)).Select(pair => pair.Key).ToList()) Arguments[slot] = replacement;
            foreach (var field in StoredFields.Where(pair => ReferenceEquals(pair.Value, value)).Select(pair => pair.Key).ToList()) StoredFields[field] = replacement;
        }

        public string Signature() =>
            StackSignature(Stack, Origins, SummaryTaintSignature) +
            ";L=" + SlotSignature(Locals, LocalOrigins, SummaryTaintSignature) +
            ";A=" + SlotSignature(Arguments, ArgumentOrigins, SummaryTaintSignature) +
            Regions.Signature(SummaryTaintSignature) +
            (StoredFields.Count > 0 ? ";F=" + SlotSignature(StoredFields, [], SummaryTaintSignature) : string.Empty) +
            // Two paths whose delegate-construction sites differ, or that hold such a delegate
            // in different places, must not share a state: the Invoke rewrite reads both, so a
            // collapsed pair would answer by visit order. Other origins decide nothing in a
            // summary and stay out, so they add no states to the budget.
            (DelegateCtorSites.Count > 0 ? ";D=" + string.Join(',', DelegateCtorSites.Order()) + DelegateOriginSignature() : string.Empty);

        private string DelegateOriginSignature()
        {
            var builder = new System.Text.StringBuilder(";O=");
            for (var index = 0; index < Origins.Count; index++)
            {
                if (Origins[index] is { } origin && DelegateCtorSites.Contains(origin)) builder.Append(CultureInfo.InvariantCulture, $"s{index}:{origin},");
            }

            foreach (var (slot, origin) in LocalOrigins.Where(pair => DelegateCtorSites.Contains(pair.Value)).OrderBy(pair => pair.Key)) builder.Append(CultureInfo.InvariantCulture, $"l{slot}:{origin},");
            foreach (var (slot, origin) in ArgumentOrigins.Where(pair => DelegateCtorSites.Contains(pair.Value)).OrderBy(pair => pair.Key)) builder.Append(CultureInfo.InvariantCulture, $"a{slot}:{origin},");
            return builder.ToString();
        }
    }

    /// <summary>
    ///     What a summarized value derives from: the method's parameters (<see cref="ReceiverIndex" />
    ///     for <c>this</c>), the fields it read (<see cref="AssemblyFieldRef" />), and the sources
    ///     it called.
    /// </summary>
    private sealed record AssemblySummaryTaint(List<int> ParameterIndexes, List<AssemblyFieldRef>? Fields = null, List<DataFlowPattern>? Sources = null)
    {
        public bool IsEmpty => ParameterIndexes.Count == 0 && (Fields?.Count ?? 0) == 0 && (Sources?.Count ?? 0) == 0;
    }

    /// <summary>A field a summary reads or writes: its <see cref="FieldTaintKey" /> and its symbol (the per-method state key).</summary>
    /// <summary>
    ///     A field a summary reads or writes: its <see cref="FieldTaintKey" />, its symbol (the
    ///     per-method state key), and whether it is a member of the method's own receiver.
    /// </summary>
    private sealed record AssemblyFieldRef(string Key, string Symbol, bool OnReceiver = false);

    /// <summary>The summary index standing for the receiver (<c>this</c>) of an instance method.</summary>
    private const int ReceiverIndex = -1;

    private sealed record AssemblyTaint(List<string> NodeIds, List<string> TaintKinds, List<string> FieldPaths, int? LocalSlot = null, int? ArgumentSlot = null, List<string>? SanitizedFor = null)
    {
        /// <summary>The steps this value can have passed last. Its next step gets an edge from each of them.</summary>
        public List<string> LastSteps { get; init; } = NodeIds;

        /// <summary>
        ///     True for the marker pushed by <c>ldloca</c>/<c>ldarga</c>: the value is the address
        ///     of a local or argument, not a taint. A call with a by-ref parameter writes the
        ///     callee-side taint back through that address.
        /// </summary>
        public bool IsAddress => LocalSlot is not null || ArgumentSlot is not null;
        public static AssemblyTaint LocalAddress(int slot) => new([], [], [], LocalSlot: slot);
        public static AssemblyTaint ArgumentAddress(int slot) => new([], [], [], ArgumentSlot: slot);

        // Kept from one use to the next. A `with` copy would take them along, so make a new value instead.
        private HashSet<string>? _nodes;

        private HashSet<string>? _ends;

        private AssemblyTaint? _appended;

        private AssemblyTaint? _covered;

        public HashSet<string> Nodes => _nodes ??= NodeIds.ToHashSet(StringComparer.Ordinal);

        private HashSet<string> Ends => _ends ??= LastSteps.ToHashSet(StringComparer.Ordinal);

        /// <summary>Whether <paramref name="other" /> adds nothing to this value.</summary>
        public bool Covers(AssemblyTaint other)
        {
            // Paths that meet again and again mostly hold the same two values.
            if (ReferenceEquals(this, other) || ReferenceEquals(_covered, other)) return true;
            if (!CoversStepsOf(other)) return false;
            _covered = other;
            return true;
        }

        private bool CoversStepsOf(AssemblyTaint other) =>
            HoldsStepsOf(other) && other.LastSteps.TrueForAll(Ends.Contains);

        private bool HoldsStepsOf(AssemblyTaint other)
        {
            foreach (var nodeId in ReferenceEquals(NodeIds, other.NodeIds) ? [] : other.NodeIds)
            {
                if (!Nodes.Contains(nodeId)) return false;
            }

            foreach (var category in SanitizedFor ?? [])
            {
                if (!other.IsSanitizedFor(category)) return false;
            }

            return true;
        }

        /// <summary>Whether <paramref name="other" /> adds nothing, its kinds and field paths included.</summary>
        public bool CoversAllOf(AssemblyTaint other) => Covers(other) && HoldsKindsAndPathsOf(other);

        /// <summary>Whether <paramref name="other" /> adds nothing but where it was last.</summary>
        public bool HoldsAllOf(AssemblyTaint other) => HoldsStepsOf(other) && HoldsKindsAndPathsOf(other);

        private bool HoldsKindsAndPathsOf(AssemblyTaint other) =>
            other.TaintKinds.TrueForAll(HoldsKind) && other.FieldPaths.TrueForAll(HoldsPath);

        private bool HoldsKind(string kind) => TaintKinds.Contains(kind, StringComparer.OrdinalIgnoreCase);

        private bool HoldsPath(string path) => FieldPaths.Contains(path, StringComparer.OrdinalIgnoreCase);

        public AssemblyTaint Append(string nodeId)
        {
            if (LastSteps.Count == 1 && LastSteps[0] == nodeId)
            {
                return this;
            }

            // Each state that reaches an instruction appends the same step to the same value.
            if (_appended?.LastSteps[0] == nodeId)
            {
                return _appended;
            }

            var nodeIds = Nodes.Contains(nodeId) ? NodeIds : NodeIds.Concat([nodeId]).ToList();
            return _appended = new AssemblyTaint(nodeIds, TaintKinds, FieldPaths, SanitizedFor: SanitizedFor) { LastSteps = [nodeId] };
        }

        /// <summary>Whether a category-scoped sanitizer on every path of this value neutralized it for <paramref name="category" />.</summary>
        public bool IsSanitizedFor(string? category) =>
            category is not null && SanitizedFor is { Count: > 0 } sanitized && sanitized.Contains(category, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     The locals or arguments of a visit signature. A slot that holds neither a taint nor an
    ///     object this method built is left out: it reads the same as a slot never assigned, and
    ///     telling the two apart multiplied the states of a body with many branches.
    /// </summary>
    private static string SlotSignature<TTaint>(Dictionary<int, TTaint?> slots, Dictionary<int, int> origins, Func<TTaint?, string> taintSignature) where TTaint : class =>
        string.Join(',', slots.Where(slot => slot.Value is not null || origins.ContainsKey(slot.Key))
            .OrderBy(slot => slot.Key)
            .Select(slot => $"{slot.Key}:{taintSignature(slot.Value)}{ReferenceSignature(origins, slot.Key)}"));

    /// <summary>The stack of a visit signature, with the slot each reference on it points at.</summary>
    private static string StackSignature<TTaint>(List<TTaint?> stack, List<int?> origins,
        Func<TTaint?, string> taintSignature) where TTaint : class =>
        string.Join('|', stack.Select((taint, index) => origins[index] is { } origin && origin < 0
            ? string.Create(CultureInfo.InvariantCulture, $"{taintSignature(taint)}@{origin}")
            : taintSignature(taint)));

    /// <summary>Which slot a reference held in <paramref name="slot" /> points at.</summary>
    private static string ReferenceSignature(Dictionary<int, int> origins, int slot) =>
        origins.TryGetValue(slot, out var origin) && origin < 0
            ? string.Create(CultureInfo.InvariantCulture, $"@{origin}")
            : string.Empty;

    /// <summary>
    ///     A short key for each taint of one method body: two taints get the same key exactly when they
    ///     passed the same steps and are sanitized for the same categories. A value can have passed
    ///     thousands of steps, so they are compared as sets and not written out.
    /// </summary>
    private sealed class TaintKeys
    {
        // By object: no code changes a taint after it is made.
        private readonly Dictionary<AssemblyTaint, string> _byTaint = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<HashSet<string>, int> _bySteps = new(HashSet<string>.CreateSetComparer());

        public string KeyOf(AssemblyTaint? taint)
        {
            if (taint is null)
            {
                return "_";
            }

            if (!_byTaint.TryGetValue(taint, out var key))
            {
                _byTaint[taint] = key = MakeKey(taint);
            }

            return key;
        }

        private string MakeKey(AssemblyTaint taint)
        {
            // Address markers must stay distinguishable in the visit signature or two states
            // pointing at different slots collapse into one and a local loses its write.
            if (taint.IsAddress)
            {
                return $"addr:{taint.LocalSlot ?? -1}:{taint.ArgumentSlot ?? -1}";
            }

            if (!_bySteps.TryGetValue(taint.Nodes, out var steps))
            {
                _bySteps[taint.Nodes] = steps = _bySteps.Count;
            }

            var sanitized = (taint.SanitizedFor ?? []).Order(StringComparer.OrdinalIgnoreCase);
            return string.Create(CultureInfo.InvariantCulture, $"{steps}~{string.Join('+', sanitized)}");
        }
    }

    // Only parameters (and whether a source is held) tell summary states apart: field reads are
    // on almost every path of an instance method, and telling states apart by them ran large
    // package bodies into the state budget. A field read joins whichever state reaches it first.
    private static string SummaryTaintSignature(AssemblySummaryTaint? taint) =>
        taint is null || taint.ParameterIndexes.Count == 0 && (taint.Sources?.Count ?? 0) == 0 ? "_"
        : string.Join('+', taint.ParameterIndexes.Order()) + (taint.Sources is { Count: > 0 } ? "s" : string.Empty);
}
