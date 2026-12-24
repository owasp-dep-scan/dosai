using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using CSharpSyntax = Microsoft.CodeAnalysis.CSharp.Syntax;
using VisualBasicSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Depscan;

// Exception flow of the source pass. A try hands its catch clauses the taint of what can raise an
// exception inside it, by two rules that stand apart: a `throw` hands over the thrown value, and a
// call or object creation hands over its arguments and receiver. An indexer, a property setter, a
// user-defined operator, a `foreach` and an `await` are calls too. What a nested try collects reaches
// the enclosing tries as well, since exception types are not compared, and that covers `throw;`.
public static partial class DataFlowAnalyzer
{
    /// <summary>
    ///     The <see cref="string" /> members, and the span over a whole string or array, that cannot
    ///     raise an exception carrying their operands. The IL pass applies the same list.
    /// </summary>
    private static bool CannotRaiseItsOperands(ISymbol member) =>
        member.ContainingType?.SpecialType == SpecialType.System_String &&
        member.Name is "op_Equality" or "op_Inequality" or "Equals" or "IsNullOrEmpty" or "IsNullOrWhiteSpace" or "Length" or "Concat" ||
        member is IMethodSymbol { Name: "AsSpan", ContainingType: { Name: "MemoryExtensions", ContainingNamespace.Name: "System" } } span && (span.ReducedFrom ?? span).Parameters.Length == 1;

    /// <summary>
    ///     The getters that throw what the work behind them threw: <c>Task.Result</c> and
    ///     <c>Lazy.Value</c>. Both passes ask, the IL pass with a type name that has an arity.
    /// </summary>
    private static bool RethrowsStoredException(string containingType, string getter) =>
        getter == "get_Result" && containingType.StartsWith("System.Threading.Tasks.", StringComparison.Ordinal) ||
        getter == "get_Value" && (containingType == "System.Lazy" || containingType.StartsWith("System.Lazy`", StringComparison.Ordinal) || containingType.StartsWith("System.Lazy<", StringComparison.Ordinal));

    /// <summary>Whether a call that did not bind is written as a call or an object creation and may raise its operands.</summary>
    private static bool IsUnboundCallThatMayRaise(SemanticModel model, IOperation operation)
    {
        if (operation.Syntax is not (CSharpSyntax.InvocationExpressionSyntax or CSharpSyntax.BaseObjectCreationExpressionSyntax or
            VisualBasicSyntax.InvocationExpressionSyntax or VisualBasicSyntax.ObjectCreationExpressionSyntax))
        {
            return false;
        }

        var candidates = model.GetSymbolInfo(operation.Syntax).CandidateSymbols;
        return candidates.IsEmpty || !candidates.All(CannotRaiseItsOperands);
    }

    /// <summary>Whether an operand is a function written in place, whose body does not run where it is passed.</summary>
    private static bool IsInlineFunction(IOperation operand)
    {
        while (operand is IConversionOperation or IDelegateCreationOperation or IArgumentOperation)
        {
            operand = operand.ChildOperations.FirstOrDefault()!;
        }

        return operand is IAnonymousFunctionOperation;
    }

    /// <summary>
    ///     Whether the receiver of a call is worth reading for what it raises. In a fluent chain the
    ///     inner calls hand over their own operands, and reading each whole prefix again would cost
    ///     the square of the chain's length.
    /// </summary>
    private static bool IsReadAsReceiver(IOperation receiver) => receiver is not IInvocationOperation { Instance: IInvocationOperation };

    /// <summary>
    ///     What an operation that calls a method without being written as a call hands to the
    ///     handlers. A getter without parameters and an implicit conversion hand over nothing,
    ///     as in the IL pass (<see cref="OperandsHandedToHandlers" />). The left end of a chain
    ///     of indexers or operators is left to its inner links, as <see cref="IsReadAsReceiver" />
    ///     leaves that of a chain of calls.
    /// </summary>
    private static IEnumerable<IOperation> OperandsOfUnwrittenCall(IOperation operation)
    {
        switch (operation)
        {
            case IPropertyReferenceOperation property when property.Property.ContainingType?.SpecialType != SpecialType.System_String:
                var written = ImplicitCalls.Access(property).Writes && property.Property.SetMethod is not null;
                if (property.Arguments.IsEmpty && !written &&
                    !(property.Property.GetMethod is { } getter && RethrowsStoredException(getter.ContainingType.OriginalDefinition.ToDisplayString(), getter.Name)))
                {
                    return [];
                }

                var operands = property.Arguments.Select(argument => argument.Value);
                if (property.Instance is { } instance && instance is not IPropertyReferenceOperation { Instance: IPropertyReferenceOperation { Arguments.IsEmpty: false } })
                {
                    operands = operands.Append(instance);
                }

                return written && property.Parent is IAssignmentOperation assignment ? operands.Append(assignment.Value) : operands;
            case IBinaryOperation { OperatorMethod: { } method } binary when !CannotRaiseItsOperands(method):
                return binary.LeftOperand is IBinaryOperation { OperatorMethod: not null, LeftOperand: IBinaryOperation { OperatorMethod: not null } }
                    ? [binary.RightOperand]
                    : [binary.LeftOperand, binary.RightOperand];
            case IUnaryOperation { OperatorMethod: not null } unary:
                return [unary.Operand];
            case IConversionOperation { OperatorMethod: { Name: not "op_Implicit" } } conversion:
                return [conversion.Operand];
            case IIncrementOrDecrementOperation { OperatorMethod: not null } step:
                return [step.Target];
            case ICompoundAssignmentOperation { OperatorMethod: { } method } compound when !CannotRaiseItsOperands(method):
                return [compound.Target, compound.Value];
            case IForEachLoopOperation loop when loop.Collection is not { Type: IArrayTypeSymbol } and not IConversionOperation { IsImplicit: true, Operand.Type: IArrayTypeSymbol or { SpecialType: SpecialType.System_String } }:
                return [loop.Collection];
            case IAwaitOperation awaited:
                return [awaited.Operation];
            default:
                return [];
        }
    }

    private sealed partial class DataFlowOperationWalker
    {
        // What the innermost try around the walk has collected for its catch clauses; null
        // outside every try, and inside a function body, which does not run where it stands.
        private ThrownValues? _thrown;

        // The value the clause about to be visited catches.
        private TaintTrace? _caught;

        private sealed class ThrownValues
        {
            // Every trace after the first only lengthens the node list the catch variable
            // carries, so a try full of tainted calls keeps a bounded number of them.
            private const int MaxTraces = 64;

            private readonly List<TaintTrace> _traces = [];
            private readonly HashSet<string> _nodeIds = new(StringComparer.Ordinal);

            public void Add(TaintTrace? trace)
            {
                if (trace is null || _traces.Count >= MaxTraces)
                {
                    return;
                }

                var adds = false;
                foreach (var nodeId in trace.NodeIds)
                {
                    adds |= _nodeIds.Add(nodeId);
                }

                if (adds)
                {
                    _traces.Add(trace);
                }
            }

            public TaintTrace? Combined() => Combine(_traces);
        }

        public override void VisitTry(ITryOperation operation)
        {
            var enclosing = _thrown;
            var thrown = operation.Catches.IsEmpty && enclosing is null ? null : new ThrownValues();
            _thrown = thrown;
            try
            {
                Visit(operation.Body);
            }
            finally
            {
                _thrown = enclosing;
            }

            var caught = thrown?.Combined();
            enclosing?.Add(caught);
            foreach (var clause in operation.Catches)
            {
                _caught = caught;
                Visit(clause);
            }

            Visit(operation.Finally);
        }

        public override void VisitCatchClause(ICatchClauseOperation operation)
        {
            var declaration = operation.ExceptionDeclarationOrExpression;
            var symbol = declaration switch
            {
                null => null,
                IVariableDeclaratorOperation declarator => declarator.Symbol,
                _ => GetReferencedSymbol(Strip(declaration))
            };
            if (symbol is null)
            {
                VisitFilterAndHandler(operation);
                return;
            }

            // Visual Basic may catch into a variable that already exists. It holds the exception
            // inside the clause, and keeps what it had when nothing was thrown.
            var existing = declaration is not IVariableDeclaratorOperation;
            var key = (existing ? TaintKey(declaration!) : null) ?? SymbolKey(symbol);
            var before = existing ? _taintedSymbols.GetValueOrDefault(key) : null;
            ForgetReceiver(key);
            if (_caught is { } caught)
            {
                var syntax = declaration!.Syntax;
                var node = graph.AddNode("Assignment", symbol.Name, syntax, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: symbol.ToDisplayString(), typeName: GetSymbolType(symbol), code: SyntaxText(syntax));
                graph.AddEdges(caught.NodeIds, node.Id, "ExceptionAssignment", syntax, sourceFilePath, symbol.Name);
                _taintedSymbols[key] = caught.Append(node.Id);
            }
            else
            {
                _taintedSymbols.Remove(key);
            }

            VisitFilterAndHandler(operation);
            if (before is not null)
            {
                _taintedSymbols[key] = Combine([before, _taintedSymbols.GetValueOrDefault(key)])!;
            }
        }

        private void VisitFilterAndHandler(ICatchClauseOperation operation)
        {
            // The runtime swallows what a filter raises.
            var enclosing = _thrown;
            _thrown = null;
            try
            {
                Visit(operation.Filter);
            }
            finally
            {
                _thrown = enclosing;
            }

            Visit(operation.Handler);
        }

        public override void VisitThrow(IThrowOperation operation)
        {
            if (operation.Exception is { } exception)
            {
                _thrown?.Add(GetTaint(exception));
            }

            base.VisitThrow(operation);
        }

        private void HandOverCallTaint(IMethodSymbol? target, IReadOnlyList<IArgumentOperation> arguments, IReadOnlyList<TaintTrace?> argumentTaints, IOperation? instance)
        {
            if (_thrown is null || target is null || CannotRaiseItsOperands(target))
            {
                return;
            }

            for (var index = 0; index < argumentTaints.Count; index++)
            {
                if (arguments[index].Parameter is not { RefKind: RefKind.Out } && !IsInlineFunction(arguments[index]))
                {
                    _thrown.Add(argumentTaints[index]);
                }
            }

            if (instance is not null && IsReadAsReceiver(instance))
            {
                _thrown.Add(GetTaint(instance));
            }
        }

        private void HandOverUnwrittenCallTaint(IOperation operation)
        {
            if (_thrown is null)
            {
                return;
            }

            foreach (var operand in OperandsOfUnwrittenCall(operation))
            {
                _thrown.Add(GetTaint(operand));
            }
        }

        private void HandOverUnboundCallTaint(IOperation operation)
        {
            if (_thrown is null || !IsUnboundCallThatMayRaise(model, operation))
            {
                return;
            }

            foreach (var operand in operation.ChildOperations.Where(operand => !IsInlineFunction(operand)))
            {
                _thrown.Add(GetTaint(operand));
            }
        }
    }

    private sealed partial class DataFlowSummaryCollector
    {
        // What the innermost try around the walk has collected; null outside every try and
        // inside a function body.
        private Derivation? _thrown;

        public override void Visit(IOperation? operation)
        {
            if (_thrown is not null && operation is not null)
            {
                foreach (var operand in OperandsOfUnwrittenCall(operation))
                {
                    _thrown.UnionWith(Derive(operand));
                }
            }

            base.Visit(operation);
        }

        public override void VisitTry(ITryOperation operation)
        {
            var enclosing = _thrown;
            var thrown = operation.Catches.IsEmpty && enclosing is null ? null : new Derivation();
            _thrown = thrown;
            try
            {
                Visit(operation.Body);
            }
            finally
            {
                _thrown = enclosing;
            }

            if (thrown is not null)
            {
                enclosing?.UnionWith(thrown);
                foreach (var clause in operation.Catches)
                {
                    var caught = clause.ExceptionDeclarationOrExpression switch
                    {
                        IVariableDeclaratorOperation declarator => declarator.Symbol,
                        ILocalReferenceOperation local => local.Local,
                        _ => null
                    };
                    if (caught is not null)
                    {
                        DeriveLocal(caught, thrown);
                    }
                }
            }

            foreach (var clause in operation.Catches)
            {
                Visit(clause);
            }

            Visit(operation.Finally);
        }

        public override void VisitCatchClause(ICatchClauseOperation operation)
        {
            var enclosing = _thrown;
            _thrown = null;
            try
            {
                Visit(operation.Filter);
            }
            finally
            {
                _thrown = enclosing;
            }

            Visit(operation.Handler);
        }

        public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
        {
            var enclosing = _thrown;
            _thrown = null;
            try
            {
                base.VisitAnonymousFunction(operation);
            }
            finally
            {
                _thrown = enclosing;
            }
        }

        public override void VisitThrow(IThrowOperation operation)
        {
            if (operation.Exception is { } exception)
            {
                _thrown?.UnionWith(Derive(exception));
            }

            base.VisitThrow(operation);
        }

        public override void VisitInvalid(IInvalidOperation operation)
        {
            HandOverUnboundCallDerivation(operation);
            base.VisitInvalid(operation);
        }

        public override void VisitDynamicInvocation(IDynamicInvocationOperation operation)
        {
            HandOverUnboundCallDerivation(operation);
            base.VisitDynamicInvocation(operation);
        }

        public override void VisitDynamicObjectCreation(IDynamicObjectCreationOperation operation)
        {
            HandOverUnboundCallDerivation(operation);
            base.VisitDynamicObjectCreation(operation);
        }

        private void HandOverCallDerivation(IMethodSymbol? target, IEnumerable<IArgumentOperation> arguments, IOperation? instance)
        {
            if (_thrown is null || target is null || CannotRaiseItsOperands(target))
            {
                return;
            }

            foreach (var argument in arguments.Where(argument => argument.Parameter is not { RefKind: RefKind.Out } && !IsInlineFunction(argument)))
            {
                _thrown.UnionWith(Derive(argument.Value));
            }

            if (instance is not null && IsReadAsReceiver(instance))
            {
                _thrown.UnionWith(Derive(instance));
            }
        }

        private void HandOverUnboundCallDerivation(IOperation operation)
        {
            if (_thrown is null || !IsUnboundCallThatMayRaise(model, operation))
            {
                return;
            }

            foreach (var operand in operation.ChildOperations.Where(operand => !IsInlineFunction(operand)))
            {
                _thrown.UnionWith(Derive(operand));
            }
        }
    }
}
