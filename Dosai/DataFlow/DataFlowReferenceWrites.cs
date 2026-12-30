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
        ///     from (<c>Console.ReadLine()!.Length</c>, a local that holds one). And the members in it, whose
        ///     value the call site knows. A bool holds a decision about them and not their value, as in
        ///     <see cref="VisitReturn" />.
        /// </summary>
        private void RecordOutOrigins(DataFlowMethodSummary summary, int index, IOperation value)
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

            AddOutMembers(summary, index, derived.MembersLeft);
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
                if (argument.Parameter is not { RefKind: RefKind.Out or RefKind.Ref })
                {
                    continue;
                }

                var derivation = DeriveOtherOperands(arguments, receiver);
                var known = callee is null
                    ? new Derivation()
                    : WrittenBy(callee, argument.Index, arguments, IsOwnReceiver(receiver));
                if (Strip(argument.Value) is IParameterReferenceOperation
                    {
                        Parameter: { RefKind: RefKind.Out or RefKind.Ref } parameter
                    })
                {
                    // A method without source may write what any of its other operands carries.
                    RecordHandedBack(parameter, target.DeclaringSyntaxReferences.IsEmpty ? derivation : known);
                }

                derivation.UnionWith(known);
                // Every method sees what a field holds, so a field takes only what the callee is known to write.
                var isField = HolderOf(argument.Value) is IMemberReferenceOperation;
                Store(argument.Value, () => isField ? known : derivation);
            }
        }

        /// <summary>
        ///     What a callee's summary says that it writes to one argument, or puts into the object that the
        ///     argument refers to, as this method sees it.
        /// </summary>
        private Derivation WrittenBy(DataFlowMethodSummary callee, int index, IReadOnlyList<CallArgument> arguments,
            bool onOwnReceiver)
        {
            var written = new Derivation();
            if (callee.OutParameterInputs.TryGetValue(index, out var inputs))
            {
                foreach (var argument in arguments.Where(argument => inputs.Contains(argument.Index)))
                {
                    written.UnionWith(Derive(argument.Value));
                }
            }

            if (callee.OutMembers.TryGetValue(index, out var members))
            {
                written.AddMembers(members.Where(member => IsShared(member.Key, onOwnReceiver)));
            }

            if (callee.OutSourceCategories.TryGetValue(index, out var categories))
            {
                written.AddSources(categories, callee.OutSourceConfidence.GetValueOrDefault(index, "Medium"));
            }

            return written;
        }

        /// <summary>
        ///     What this method's caller finds after the call in a by-reference argument, or in the object that
        ///     another one refers to.
        /// </summary>
        private void RecordHandedBack(IParameterSymbol parameter, Derivation value)
        {
            var index = ParameterIndex(_currentMethod!, parameter);
            if (index < 0)
            {
                return;
            }

            var summary = GetSummary(_currentMethod!);
            AddOutInputs(summary, index, value.ParametersLeft);
            AddOutMembers(summary, index, value.MembersLeft);
            if (value.SourcesLeft.Count == 0)
            {
                return;
            }

            AddOutSources(summary, index, value.SourcesLeft, value.SourceConfidence);
            if (parameter.RefKind is RefKind.Out or RefKind.Ref)
            {
                AddUnique(summary.OutParameterIndexes, index);
            }
        }

        private static void AddOutMembers(DataFlowMethodSummary summary, int index, HashSet<ReceiverMember> members)
        {
            if (members.Count == 0)
            {
                return;
            }

            if (!summary.OutMembers.TryGetValue(index, out var held))
            {
                summary.OutMembers[index] = held = [];
            }

            AddAll(held, members);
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
    }

    private sealed partial class DataFlowOperationWalker
    {
        private string WrittenKey(CallArgument argument, ISymbol written) =>
            IsCapturedConstructorParameter(Strip(argument.Value)) ? TaintKey(argument.Value)! : SymbolKey(written);

        // A read asks first what the member holds on its own receiver, and a method of the object asks for that alone.
        private void TaintWritten(CallArgument argument, string key, TaintTrace taint)
        {
            if (TaintKey(argument.Value) is { } onReceiver && onReceiver != key &&
                (IsOutParameter(argument.Parameter) || _flow.TaintOf(onReceiver) is null))
            {
                _flow.Taint(onReceiver, taint);
            }

            _flow.Taint(key, taint);
        }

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

        /// <summary>What the callee hands out through one argument of its receiver's members or static ones.</summary>
        private TaintTrace? HandedOutTaint(DataFlowMethodSummary? summary, CallArgument argument, IOperation? receiver)
        {
            if (summary is null || !summary.OutMembers.TryGetValue(argument.Index, out var members))
            {
                return null;
            }

            var receiverKey = ReceiverKeyFor(receiver);
            return Combine(members.Select(member => _flow.TaintOf(MemberKeyAt(member.Key, receiverKey))));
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
