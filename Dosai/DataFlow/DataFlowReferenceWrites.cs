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

        // Not those of kind Code: rendering the text of each call in a chain costs the square of its length.
        private readonly DataFlowPattern[] _unscopedSanitizers = patterns.Sanitizers
            .Where(pattern => IsUnscopedSanitizer(pattern) && pattern.Kind != DataFlowPatternKind.Code).ToArray();

        /// <summary>
        ///     The sources in a value written to an <c>out</c> or <c>ref</c> parameter, which a call
        ///     site mints for its variable: those the value is, and those left in what it is computed
        ///     from (<c>Console.ReadLine()!.Length</c>, a local that holds one). A bool holds a decision
        ///     about a source and not the source, as in <see cref="VisitReturn" />.
        /// </summary>
        private void RecordOutSources(DataFlowMethodSummary summary, int index, IOperation value)
        {
            if (value.Type?.SpecialType == SpecialType.System_Boolean)
            {
                return;
            }

            var derived = Derive(value);
            var sources = MatchSourceExpression(value)
                .Where(pattern => !string.IsNullOrWhiteSpace(pattern.Category))
                .Select(pattern => (Category: pattern.Category!, pattern.Confidence))
                .Concat(derived.SourcesLeft
                    .Select(category => (Category: category, Confidence: derived.SourceConfidence)));
            foreach (var (category, confidence) in sources.ToList())
            {
                AddOutSources(summary, index, [category], confidence);
            }
        }

        private bool IsSanitizerCall(IOperation operation)
        {
            var called = operation switch
            {
                IInvocationOperation call => call.TargetMethod,
                IObjectCreationOperation creation => creation.Constructor,
                _ => null
            };
            return called is not null && MatchSymbol(called, operation.Syntax, _unscopedSanitizers).Any();
        }

        /// <summary>
        ///     Whether a condition in the value may put a source in a variable that the rest of the value reads,
        ///     as in <c>Console.ReadLine() is { } typed ? typed : ""</c>.
        /// </summary>
        private static bool WritesAVariable(IOperation value) => value.DescendantsAndSelf().Any(part => part is
            IAssignmentOperation or IDeclarationExpressionOperation or
            IDeclarationPatternOperation { DeclaredSymbol: not null } or
            IRecursivePatternOperation { DeclaredSymbol: not null } or
            IListPatternOperation { DeclaredSymbol: not null } or
            IArgumentOperation { Parameter.RefKind: RefKind.Out or RefKind.Ref });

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
                    var confidence = callee.OutSourceConfidence.GetValueOrDefault(argument.Index, "Medium");
                    derivation.AddSources(categories, confidence);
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
