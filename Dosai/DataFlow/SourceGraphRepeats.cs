using Microsoft.CodeAnalysis;

namespace Depscan.DataFlow;

// What the graph of the source pass keeps for code that is walked again, and for values with several sources.
public static partial class DataFlowAnalyzer
{
    private sealed partial class DataFlowGraphBuilder
    {
        // A sink that a value of many branches reaches gives this many slices, as many as the assembly pass keeps
        // states apart where paths meet.
        private const int MaxSourcesPerSink = 8;

        private readonly Dictionary<(SyntaxNode Syntax, string Kind, string Name, string? Symbol), DataFlowNode>
            _nodesOfRoot = [];

        private readonly HashSet<(string Source, string Sink)> _sliceSites = [];
        private readonly Dictionary<string, string> _sourceSites = new(StringComparer.Ordinal);
        private readonly List<RevisitLimit> _repeatLimits = [];
        private int _repeats;
        private int _sinksWithMoreSources;

        /// <summary>Starts the walk of another body, whose nodes no earlier walk made.</summary>
        public void BeginRoot(RevisitLimit repeats)
        {
            _nodesOfRoot.Clear();
            _repeatLimits.Add(repeats);
        }

        /// <summary>While code is walked again, each place in it keeps the node it has.</summary>
        public RepeatScope Repeat(bool isRepeated)
        {
            if (isRepeated) _repeats++;
            return new RepeatScope(this, isRepeated);
        }

        public readonly struct RepeatScope(DataFlowGraphBuilder graph, bool isRepeated) : IDisposable
        {
            public void Dispose()
            {
                if (isRepeated) graph._repeats--;
            }
        }

        public DataFlowNode NodeOf(string id) => _nodesById[id];

        /// <summary>The sources that values start from, one for each place in the code.</summary>
        public List<string> StartsOf(IEnumerable<TaintTrace> traces) =>
            traces.SelectMany(StartsOf).DistinctBy(SourceSiteOf, StringComparer.Ordinal).ToList();

        private IReadOnlyList<string> StartsOf(TaintTrace trace) => trace.Starts ??
            [trace.NodeIds.Find(id => _nodesById.TryGetValue(id, out var node) && node.IsSource) ?? trace.NodeIds[0]];

        /// <summary>
        ///     Keeps one source more than a sink gives slices for, which is enough to know that there are others, and
        ///     the steps the kept ones lead to. A method with many branches would else copy all of them at each.
        /// </summary>
        public TaintTrace LimitStarts(TaintTrace joined)
        {
            if (joined.Starts is not { Count: > MaxSourcesPerSink } starts) return joined;
            var kept = starts.Take(MaxSourcesPerSink + 1).ToList();
            var steps = ReachedFrom(kept, joined.NodeIds.ToHashSet(StringComparer.Ordinal));
            steps.UnionWith(joined.LastSteps);
            return joined with { NodeIds = joined.NodeIds.FindAll(steps.Contains), Starts = kept };
        }

        private string SourceSiteOf(string id) => _sourceSites.GetValueOrDefault(id, id);

        public void AddSlice(TaintTrace trace, DataFlowNode sinkNode, DataFlowPattern? sinkPattern,
            string? sinkArgument, int sinkArgumentIndex)
        {
            var starts = StartsOf(trace);
            if (starts.Count > MaxSourcesPerSink) _sinksWithMoreSources++;
            foreach (var start in starts.Take(MaxSourcesPerSink))
            {
                AddSlice(trace, start, sinkNode, sinkPattern, sinkArgument, sinkArgumentIndex);
            }
        }

        /// <summary>
        ///     The steps of a slice that starts from one of several sources: without those that only the other
        ///     sources lead to.
        /// </summary>
        private List<string> StepsFrom(string start, TaintTrace trace)
        {
            var steps = trace.NodeIds;
            var starts = StartsOf(trace);
            if (starts.Count == 1) return steps;
            var all = steps.ToHashSet(StringComparer.Ordinal);
            var others = ReachedFrom(starts.Where(other => other != start), all);
            others.ExceptWith(ReachedFrom([start], all));
            return steps.FindAll(step => !others.Contains(step));
        }

        private HashSet<string> ReachedFrom(IEnumerable<string> starts, HashSet<string> among)
        {
            var reached = starts.ToHashSet(StringComparer.Ordinal);
            var pending = new Stack<string>(reached);
            while (pending.TryPop(out var id))
            {
                foreach (var edge in _outgoingEdgesBySource.GetValueOrDefault(id, []))
                {
                    if (among.Contains(edge.TargetId) && reached.Add(edge.TargetId)) pending.Push(edge.TargetId);
                }
            }

            return reached;
        }

        public IEnumerable<string> WalkDiagnostics()
        {
            if (RevisitLimit.Diagnostic("Source method bodies", _repeatLimits) is { } unsettled) yield return unsettled;
            if (_sinksWithMoreSources > 0)
            {
                yield return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{_sinksWithMoreSources} sink(s) in source take a value with more than {MaxSourcesPerSink} ") +
                    "sources; the others have no slice of their own.";
            }
        }
    }
}
