using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Depscan.DataFlow;

// The rounds that settle the method summaries of the source pass after each method was walked once.
public static partial class DataFlowAnalyzer
{
    /// <summary>What the rounds share: the summaries, who calls whom, and each body and initializer.</summary>
    private sealed record SourceSummaryTables(
        string Path,
        DataFlowPatternSet Patterns,
        Dictionary<string, DataFlowMethodSummary> Summaries,
        Dictionary<string, HashSet<string>> Callers,
        Dictionary<string, (IOperation Root, SemanticModel Model)> Roots,
        List<(EqualsValueClauseSyntax Root, SemanticModel Model)> Initializers,
        DataFlowMemberFacts MemberFacts)
    {
        public DataFlowSummaryCollector CollectorFor(SemanticModel model) =>
            new(model, Path, Summaries, Patterns, Callers, Roots, MemberFacts);
    }

    /// <summary>
    ///     Walks the callers of each summary that grew, and the readers of each member that took a new source,
    ///     until nothing grows. Facts only ever grow, so this ends; the limit bounds how long it takes. A
    ///     member initializer is nobody's callee, so all of them are walked again once the methods settled.
    /// </summary>
    private static string? SettleSourceSummaries(SourceSummaryTables tables)
    {
        var grown = new HashSet<string>(tables.Summaries.Keys, StringComparer.Ordinal);
        var grownMembers = tables.MemberFacts.TakeGrown();
        do
        {
            SettleMethods(tables, grown, grownMembers);
            foreach (var (root, model) in tables.Initializers)
            {
                tables.CollectorFor(model).VisitMemberInitializer(root);
            }

            grown = new HashSet<string>(StringComparer.Ordinal);
            grownMembers = tables.MemberFacts.TakeGrown();
        } while (grownMembers.Count > 0);

        tables.MemberFacts.StoredArguments.AddSourcesTo(tables.MemberFacts);
        return RevisitLimit.Diagnostic("Source method summaries",
            tables.Summaries.Values.Select(summary => summary.Visits));
    }

    private static void SettleMethods(SourceSummaryTables tables, HashSet<string> grown,
        HashSet<string> grownMembers)
    {
        while (grown.Count > 0 || grownMembers.Count > 0)
        {
            var waiting = UsersOf(grown, tables.Callers);
            waiting.UnionWith(UsersOf(grownMembers, tables.MemberFacts.Readers));
            grown = new HashSet<string>(StringComparer.Ordinal);
            foreach (var method in waiting)
            {
                if (tables.Roots.TryGetValue(method, out var body) && MayWalkAgain(tables, method) &&
                    GrowsWhenWalked(tables, method, body))
                {
                    grown.Add(method);
                }
            }

            grownMembers = tables.MemberFacts.TakeGrown();
        }
    }

    private static bool MayWalkAgain(SourceSummaryTables tables, string method) =>
        !tables.Summaries.TryGetValue(method, out var summary) || summary.Visits.TryVisit();

    private static HashSet<string> UsersOf(IEnumerable<string> changed, Dictionary<string, HashSet<string>> users)
    {
        var affected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in changed)
        {
            if (users.TryGetValue(key, out var found)) affected.UnionWith(found);
        }

        return affected;
    }

    private static bool GrowsWhenWalked(SourceSummaryTables tables, string method,
        (IOperation Root, SemanticModel Model) body)
    {
        var before = CellCountOf(tables.Summaries, method);
        tables.CollectorFor(body.Model).Visit(body.Root);
        return CellCountOf(tables.Summaries, method) != before;
    }

    private static int CellCountOf(Dictionary<string, DataFlowMethodSummary> summaries, string method) =>
        summaries.TryGetValue(method, out var summary) ? SummaryCellCount(summary) : 0;
}
