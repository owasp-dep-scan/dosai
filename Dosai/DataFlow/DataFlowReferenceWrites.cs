using Depscan.Reports;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

// What the summaries of the source pass know about writes through by-reference parameters.
public static partial class DataFlowAnalyzer
{
    private sealed partial class DataFlowSummaryCollector
    {
        private ParameterOverwrites? _overwrites;

        private ParameterOverwrites Overwrites => _overwrites ??= new ParameterOverwrites();

        /// <summary>
        ///     The sources in a value written to an <c>out</c> or <c>ref</c> parameter, which a call
        ///     site mints for its variable: those the value is, and those it is computed from
        ///     (<c>Console.ReadLine()!.Length</c>, a local that holds one).
        /// </summary>
        private void RecordOutSources(DataFlowMethodSummary summary, int index, IOperation value)
        {
            var derived = Derive(value);
            var sources = MatchSourceExpression(value)
                .Where(pattern => !string.IsNullOrWhiteSpace(pattern.Category))
                .Select(pattern => (Category: pattern.Category!, pattern.Confidence))
                .Concat(derived.Sources.Select(category => (Category: category, Confidence: derived.SourceConfidence)));
            foreach (var (category, confidence) in sources.ToList())
            {
                AddOutSources(summary, index, [category], confidence);
            }
        }

        private static void AddOutSources(DataFlowMethodSummary summary, int index, IEnumerable<string> categories,
            string confidence)
        {
            if (!summary.OutSourceCategories.TryGetValue(index, out var held))
            {
                summary.OutSourceCategories[index] = held = [];
            }

            AddAll(held, categories);
            var known = summary.OutSourceConfidence.GetValueOrDefault(index, "Medium");
            summary.OutSourceConfidence[index] = TransparencyBuilder.LowerConfidence(known, confidence);
        }

        /// <summary>
        ///     A call that takes one of this method's parameters by reference may write it: with what
        ///     the other arguments carry, or with the sources the callee writes.
        /// </summary>
        private void RecordByReferenceWrites(IMethodSymbol target, IReadOnlyList<CallArgument> arguments,
            IOperation? receiver)
        {
            if (_currentMethod is null)
            {
                return;
            }

            TryGetCalleeSummary(target, out var callee);
            foreach (var argument in arguments)
            {
                if (argument.Parameter is not { RefKind: RefKind.Out or RefKind.Ref } ||
                    Strip(argument.Value) is not IParameterReferenceOperation { Parameter: var written })
                {
                    continue;
                }

                var derivation = DeriveOtherOperands(arguments, receiver);
                var index = ParameterIndex(_currentMethod, written);
                if (callee?.OutSourceCategories.TryGetValue(argument.Index, out var categories) == true)
                {
                    derivation.Sources.UnionWith(categories);
                    var confidence = callee.OutSourceConfidence.GetValueOrDefault(argument.Index, "Medium");
                    RecordPassedOnSources(written, index, categories, confidence);
                }

                DeriveLocal(written, derivation);
            }
        }

        private Derivation DeriveOtherOperands(IReadOnlyList<CallArgument> arguments, IOperation? receiver)
        {
            var derivation = Derive(receiver);
            foreach (var argument in arguments.Where(argument => argument.Parameter?.RefKind != RefKind.Out))
            {
                derivation.UnionWith(Derive(argument.Value));
            }

            return derivation;
        }

        /// <summary>A source the callee writes into a parameter of this method that its own caller sees.</summary>
        private void RecordPassedOnSources(IParameterSymbol written, int index, List<string> categories,
            string confidence)
        {
            if (index < 0 || written.RefKind is not (RefKind.Out or RefKind.Ref))
            {
                return;
            }

            var summary = GetSummary(_currentMethod!);
            AddUnique(summary.OutParameterIndexes, index);
            AddOutSources(summary, index, categories, confidence);
        }
    }
}
