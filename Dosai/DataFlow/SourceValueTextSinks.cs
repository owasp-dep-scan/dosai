using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

// The sinks that only the text of an assigned value shows.
public static partial class DataFlowAnalyzer
{
    private sealed partial class DataFlowOperationWalker
    {
        private void ProcessValueTextSink(ISymbol assigned, IOperation value, TaintTrace taint)
        {
            var matchedSinkPatterns = MatchValueText(value);
            if (matchedSinkPatterns.Count == 0) return;

            var valueText = SyntaxText(value.Syntax);
            var sinkNode = graph.AddNode("Sink", GetOperationName(value), value, model, basePath, sourceFilePath,
                _currentMethod, isSource: false, isSink: true, matchedPatterns: matchedSinkPatterns,
                category: matchedSinkPatterns[0].Category, symbol: GetOperationSymbol(value),
                typeName: Normalize(value.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ??
                                    string.Empty),
                code: valueText);
            graph.AddEdges(taint.LastSteps, sinkNode.Id, "SinkExpression", value.Syntax, sourceFilePath, assigned.Name);
            graph.AddSlice(taint, sinkNode, matchedSinkPatterns[0], valueText, 0);
        }

        /// <summary>
        ///     The sink patterns that match the text of a value and of no call in it. The walk comes to each call
        ///     by itself and knows there which argument is tainted, so a match here would report the flow twice.
        /// </summary>
        private List<DataFlowPattern> MatchValueText(IOperation value)
        {
            if (_patternIndex.SinkCodeLike.Count == 0) return [];
            var matched = MatchCode(SyntaxText(value.Syntax), SinkCodeFor(value)).ToList();
            if (matched.Count == 0) return matched;

            foreach (var call in value.DescendantsAndSelf().Where(IsJudgedWhenVisited))
            {
                var callText = call is IInvalidOperation
                    ? BoundedSinkText(call.Syntax, SyntaxText)
                    : SyntaxText(call.Syntax);
                matched.RemoveAll(pattern => PatternMatches(callText, pattern));
                if (matched.Count == 0) break;
            }

            return matched;
        }

        /// <summary>
        ///     Whether the visit of an operation matches it with the sinks. That of a created object reads the
        ///     arguments and not the initializer, and that of a late-bound call needs a candidate.
        /// </summary>
        private bool IsJudgedWhenVisited(IOperation operation) => operation switch
        {
            IInvocationOperation or IInvalidOperation => true,
            IObjectCreationOperation creation => InitializerTaints(creation.Initializer).All(taint => taint is null),
            IDynamicInvocationOperation or IDynamicObjectCreationOperation =>
                ClassifyUnbound(operation, lateBound: true) is { Candidates.Count: > 0 },
            _ => false
        };
    }
}
