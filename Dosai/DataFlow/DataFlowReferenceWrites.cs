using Depscan.Reports;
using Depscan.Source;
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
        ///     A call that takes a parameter or local of this method by reference may write it: with what
        ///     the other arguments carry, or with the sources the callee writes. A validator writes a
        ///     clean value.
        /// </summary>
        private void RecordByReferenceWrites(IOperation call, IMethodSymbol target,
            IReadOnlyList<CallArgument> arguments, IOperation? receiver)
        {
            if (_currentMethod is null ||
                !arguments.Any(argument => argument.Parameter is { RefKind: RefKind.Out or RefKind.Ref }) ||
                IsSanitizerCall(call))
            {
                return;
            }

            TryGetCalleeSummary(target, out var callee);
            foreach (var argument in arguments)
            {
                if (argument.Parameter is not { RefKind: RefKind.Out or RefKind.Ref } ||
                    WrittenVariable(argument.Value) is not { } written)
                {
                    continue;
                }

                var derivation = DeriveOtherOperands(arguments, receiver);
                var parameter = written as IParameterSymbol;
                var index = parameter is null ? -1 : ParameterIndex(_currentMethod, parameter);
                if (callee?.OutSourceCategories.TryGetValue(argument.Index, out var categories) == true)
                {
                    var confidence = callee.OutSourceConfidence.GetValueOrDefault(argument.Index, "Medium");
                    derivation.AddSources(categories, confidence);
                    if (parameter is not null) RecordPassedOnSources(parameter, index, categories, confidence);
                }

                if (parameter is not null)
                {
                    RecordPassedOnInputs(parameter, index, target, callee, argument.Index, arguments, derivation);
                }

                if (ReceiverMemberOf(argument.Value, _currentMethod) is { } member)
                {
                    RecordMemberWrite(member, derivation);
                }
                else
                {
                    DeriveLocal(written, derivation);
                }
            }
        }

        private static ISymbol? WrittenVariable(IOperation argument) =>
            Strip(argument) is IParameterReferenceOperation { Parameter: var parameter }
                ? parameter
                : DeclaredOrReferencedLocals(argument).FirstOrDefault();

        /// <summary>
        ///     The parameters a call writes into a parameter of this method that its own caller sees: those
        ///     the callee's summary names, and for a method without source every other operand.
        /// </summary>
        private void RecordPassedOnInputs(IParameterSymbol written, int index, IMethodSymbol target,
            DataFlowMethodSummary? callee, int calleeIndex, IReadOnlyList<CallArgument> arguments, Derivation others)
        {
            if (index < 0 || written.RefKind is not (RefKind.Out or RefKind.Ref))
            {
                return;
            }

            if (target.DeclaringSyntaxReferences.IsEmpty)
            {
                AddOutInputs(GetSummary(_currentMethod!), index, others.Parameters);
            }
            else if (callee is not null && callee.OutParameterInputs.TryGetValue(calleeIndex, out var inputs))
            {
                foreach (var argument in arguments.Where(argument => inputs.Contains(argument.Index)))
                {
                    AddOutInputs(GetSummary(_currentMethod!), index, Derive(argument.Value).Parameters);
                }
            }
        }

        private static void AddOutInputs(DataFlowMethodSummary summary, int index, IEnumerable<int> parameters)
        {
            if (!summary.OutParameterInputs.TryGetValue(index, out var inputs))
            {
                summary.OutParameterInputs[index] = inputs = [];
            }

            inputs.UnionWith(parameters);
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

    private sealed partial class DataFlowOperationWalker
    {
        private string WrittenKey(CallArgument argument, ISymbol written) =>
            IsCapturedConstructorParameter(Strip(argument.Value)) ? TaintKey(argument.Value)! : SymbolKey(written);

        /// <summary>A value that a callee passes back through an argument, with a step for that argument.</summary>
        private TaintTrace PassedOut(TaintTrace taint, CallArgument argument, ISymbol written)
        {
            var name = argument.Parameter?.Name ?? "out";
            var node = graph.AddNode("OutArgument", name, argument.Syntax, model, basePath, sourceFilePath,
                _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null,
                symbol: written.ToDisplayString(), typeName: GetSymbolType(written),
                code: SafeSyntaxText.Text(argument.Syntax));
            graph.AddEdges(taint.LastSteps, node.Id, "OutArgument", argument.Syntax, sourceFilePath, name);
            return taint.Append(node.Id);
        }

        /// <summary>
        ///     The source that a callee writes through this argument. A sibling argument fed from a source says
        ///     nothing about one that only receives a literal.
        /// </summary>
        private TaintTrace? PassedOutSource(DataFlowMethodSummary? summary, CallArgument argument, ISymbol written)
        {
            if (summary is null || !summary.OutSourceCategories.TryGetValue(argument.Index, out var categories) ||
                categories.Count == 0)
            {
                return null;
            }

            var pattern = new DataFlowPattern
            {
                Target = DataFlowPatternTarget.Source,
                Kind = DataFlowPatternKind.Method,
                Pattern = summary.Method,
                Category = categories[0],
                // The confidence of the write itself, so that one of Low keeps demoting its slices (issue #167).
                Confidence = summary.OutSourceConfidence.GetValueOrDefault(argument.Index, "Medium"),
                Description = "Out parameter seeded from a source-matched write in the callee summary"
            };
            var node = graph.AddNode("Source", written.Name, argument.Syntax, model, basePath, sourceFilePath,
                _currentMethod, isSource: true, isSink: false, matchedPatterns: [pattern], category: categories[0],
                symbol: written.ToDisplayString(), typeName: GetSymbolType(written),
                code: SafeSyntaxText.Text(argument.Syntax));
            return new TaintTrace([node.Id], [categories[0]], []);
        }
    }
}
