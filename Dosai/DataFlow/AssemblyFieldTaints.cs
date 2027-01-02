namespace Depscan.DataFlow;

// The taint that the IL pass stores for each field of the program, which carries a value from the
// method that stores it to every method that reads it.
public static partial class DataFlowAnalyzer
{
    /// <summary>The two attempts at a method's summary.</summary>
    private enum IlRun { ReceiverSummary, Summary }

    private sealed partial class AssemblyDataFlowContext
    {
        private readonly Dictionary<string, AssemblyTaint> _fieldTaints = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _fieldNodeIds = new(StringComparer.Ordinal);

        /// <summary>Which body reads which field, and the bodies that a newly tainted field brings back.</summary>
        public RevisitQueue<string> FieldReaders { get; } =
            new("Assembly method bodies", RevisitLimit.MaxAssemblyWork);

        /// <summary>
        ///     The attempts at a summary that used up their state budget. When the method is summarized again,
        ///     such an attempt starts where it ended up the last time, and does not walk all the paths first.
        /// </summary>
        public HashSet<(string AssemblyPath, int Token, IlRun Run)> OverBudget { get; } = [];

        private long _work;

        /// <summary>Counts the work of the interpreters.</summary>
        public void Spend(int work) => _work += work;

        /// <summary>The work counted since the last call.</summary>
        public long TakeWork()
        {
            var work = _work;
            _work = 0;
            return work;
        }

        public void RecordFieldTaint(string fieldKey, AssemblyTaint taint)
        {
            if (!_fieldTaints.TryGetValue(fieldKey, out var existing))
            {
                _fieldTaints[fieldKey] = ThroughField(fieldKey, taint);
                FieldReaders.Changed(fieldKey);
                return;
            }

            // Most stores run again and bring nothing new: they only need their edge to the field.
            if (existing.HoldsAllOf(taint))
            {
                if (_fieldNodeIds.TryGetValue(fieldKey, out var nodeId))
                {
                    AddStoreEdges(nodeId, taint.LastSteps);
                }

                return;
            }

            if (CombineAssemblyTaints([existing, taint]) is not { } combined || !Grows(existing, combined))
            {
                return;
            }

            _fieldTaints[fieldKey] = ThroughField(fieldKey, combined);
            if (TellsMore(existing, combined)) FieldReaders.Changed(fieldKey);
        }

        public bool TryGetFieldTaint(string fieldKey, out AssemblyTaint taint)
        {
            // A read of a field with no taint yet counts: a store analyzed after it brings the reader back.
            FieldReaders.Read(fieldKey);
            return _fieldTaints.TryGetValue(fieldKey, out taint!);
        }

        /// <summary>
        ///     The value with the field as its last step. Every store leads to that one step and every reader
        ///     starts from it, so the edges are as many as the stores and readers and not their product, and
        ///     a store that is analyzed after a reader still shows in what the reader's value has passed.
        /// </summary>
        private AssemblyTaint ThroughField(string fieldKey, AssemblyTaint taint)
        {
            var steps = taint.LastSteps.Where(_nodesById.ContainsKey).ToList();
            if (steps.Count == 0) return taint;
            if (!_fieldNodeIds.TryGetValue(fieldKey, out var nodeId))
            {
                nodeId = AddFieldNode(fieldKey, _nodesById[steps[0]]).Id;
                _fieldNodeIds[fieldKey] = nodeId;
            }

            AddStoreEdges(nodeId, steps);
            return taint.Append(nodeId);
        }

        private void AddStoreEdges(string nodeId, List<string> steps)
        {
            foreach (var step in steps.Where(step => step != nodeId && _nodesById.ContainsKey(step)))
            {
                var from = _nodesById[step];
                AddEdge(new DataFlowEdge
                {
                    Id = string.Empty,
                    SourceId = step,
                    TargetId = nodeId,
                    Kind = "AssemblyFieldStore",
                    Label = _nodesById[nodeId].Name,
                    Path = from.Path,
                    FileName = from.FileName,
                    LineNumber = from.LineNumber,
                    ColumnNumber = from.ColumnNumber
                });
            }
        }

        /// <summary>
        ///     The step for a field, in the place of the first step that leads to it. The store itself can be
        ///     in a callee, where a call in the application would seem to be part of a package's own flow.
        /// </summary>
        private DataFlowNode AddFieldNode(string fieldKey, DataFlowNode before)
        {
            var symbol = fieldKey[(fieldKey.IndexOf('\u001f') + 1)..];
            var node = new DataFlowNode
            {
                Id = $"dfn{++_nodeCounter}",
                Kind = "Field",
                Name = symbol[(symbol.LastIndexOf('.') + 1)..],
                Symbol = symbol,
                Code = TrimAssemblyCode(symbol),
                Path = before.Path,
                FileName = before.FileName,
                Namespace = before.Namespace,
                ClassName = before.ClassName,
                MethodName = before.MethodName,
                LineNumber = before.LineNumber,
                ColumnNumber = before.ColumnNumber,
                MethodIdentity = before.MethodIdentity,
                Evidence = before.Evidence,
                Properties = new Dictionary<string, string>(before.Properties)
            };
            result.Nodes.Add(node);
            _nodesById[node.Id] = node;
            return node;
        }

        /// <summary>
        ///     Whether a grown field value can make a flow that was not there: it lost a sanitizer or gained a
        ///     kind of taint. Another source or path does not: a flow is reported from the first source of its
        ///     value, with the steps of the first path that was found.
        /// </summary>
        private static bool TellsMore(AssemblyTaint existing, AssemblyTaint combined) =>
            (combined.SanitizedFor?.Count ?? 0) < (existing.SanitizedFor?.Count ?? 0) ||
            combined.TaintKinds.Count > existing.TaintKinds.Count;

        /// <summary>Whether a combined value holds something the stored one lacks.</summary>
        private static bool Grows(AssemblyTaint existing, AssemblyTaint combined) =>
            combined.NodeIds.Count != existing.NodeIds.Count ||
            combined.LastSteps.Count != existing.LastSteps.Count ||
            combined.TaintKinds.Count != existing.TaintKinds.Count ||
            combined.FieldPaths.Count != existing.FieldPaths.Count;
    }
}
