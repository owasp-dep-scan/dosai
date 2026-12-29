using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using CSharpSyntax = Microsoft.CodeAnalysis.CSharp.Syntax;
using CSharpSyntaxKind = Microsoft.CodeAnalysis.CSharp.SyntaxKind;
using VisualBasicSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Depscan.DataFlow;

// Exception flow of the source pass. A try hands its catch clauses the taint of what can raise an
// exception inside it, by two rules that stand apart: a `throw` hands over the thrown value, and a
// call or object creation hands over its arguments and receiver. An indexer, a property setter, a
// user-defined operator, a `foreach` and an `await` are calls too, and so are the other constructs
// that UnwrittenCallOperands.cs lists. What a nested try collects reaches
// the enclosing tries as well, since exception types are not compared, and that covers `throw;`.
public static partial class DataFlowAnalyzer
{
    /// <summary>
    ///     Whether a method is one that <see cref="NeverRaisesItsOperands" /> names, for the source pass.
    /// </summary>
    private static bool CannotRaiseItsOperands(ISymbol member) =>
        member is IMethodSymbol { ContainingType: { } type } method &&
        NeverRaisesItsOperands(new CalledMember(Describe(type), method.Name,
            (method.ReducedFrom ?? method).Parameters.Select(parameter => Describe(parameter.Type)).ToList()));

    /// <summary>Whether <see cref="OnlyWritesOut" /> holds for an argument of a call, for the source pass.</summary>
    private static bool IsOnlyWrittenOut(IMethodSymbol target, IParameterSymbol? parameter, IOperation value)
    {
        if (parameter is null || target.ContainingType?.SpecialType != SpecialType.System_String) return false;

        var method = new CalledMember(Describe(target.ContainingType), target.Name,
            target.Parameters.Select(candidate => Describe(candidate.Type)).ToList());
        return UnboxedValuesOf(value).All(written => written.Type is { } type &&
            OnlyWritesOut(method, parameter.Ordinal, Describe(type)));
    }

    private static IEnumerable<IOperation> UnboxedValuesOf(IOperation argument) => argument switch
    {
        IArrayCreationOperation { Initializer.ElementValues: var values } => values.Select(WithoutBoxing),
        ICollectionExpressionOperation { Elements: var elements } => elements.Select(WithoutBoxing),
        IConversionOperation { Operand: ICollectionExpressionOperation { Elements: var elements } } =>
            elements.Select(WithoutBoxing),
        _ => [WithoutBoxing(argument)]
    };

    private static IOperation WithoutBoxing(IOperation value)
    {
        while (value is IConversionOperation
               {
                   OperatorMethod: null, Type.SpecialType: SpecialType.System_Object
               } boxed)
        {
            value = boxed.Operand;
        }

        return value;
    }

    /// <summary>A type as <see cref="NeverRaisesItsOperands" /> reads it.</summary>
    private static OperandShape Describe(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array) return OperandShape.Of(Describe(array.ElementType).Name + "[]");

        // The metadata name of an anonymous type is only given when it is compiled.
        if (type.IsAnonymousType) return OperandShape.Of(AnonymousTypeName);

        var name = type.MetadataName;
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            name = $"{outer.MetadataName}.{name}";
        }

        if (type.ContainingNamespace is { IsGlobalNamespace: false } space)
        {
            name = $"{space.ToDisplayString()}.{name}";
        }

        var argument = type is INamedTypeSymbol { TypeArguments: [var first, ..] } ? Describe(first) : null;
        return OperandShape.Of(ArityMark.Replace(name, string.Empty), argument, type.TypeKind == TypeKind.Enum);
    }

    /// <summary>
    ///     Whether an operand is passed to an <c>out</c> parameter of a call that does not bind,
    ///     where only the C# keyword says so.
    /// </summary>
    private static bool IsWrittenAsOut(IOperation operand)
    {
        // Parentheses and `!` are not operations, so the operand may be written inside them.
        var written = operand.Syntax;
        while (written.Parent is CSharpSyntax.ParenthesizedExpressionSyntax or CSharpSyntax.PostfixUnaryExpressionSyntax
               {
                   RawKind: (int)CSharpSyntaxKind.SuppressNullableWarningExpression
               })
        {
            written = written.Parent;
        }

        return written.Parent is CSharpSyntax.ArgumentSyntax
        {
            RefKindKeyword.RawKind: (int)CSharpSyntaxKind.OutKeyword
        };
    }

    /// <summary>
    ///     Whether a parameter is an <c>out</c> one. Visual Basic calls it <c>ByRef</c> and keeps
    ///     the metadata flag, or in source the attribute, apart.
    /// </summary>
    private static bool IsOutParameter(IParameterSymbol? parameter)
    {
        if (parameter is not { RefKind: RefKind.Ref, Language: LanguageNames.VisualBasic })
        {
            return parameter is { RefKind: RefKind.Out };
        }

        var declared = parameter.OriginalDefinition;
        if (!declared.DeclaringSyntaxReferences.IsEmpty)
        {
            return declared.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.OutAttribute");
        }

        var module = declared.ContainingModule?.GetMetadata()?.GetMetadataReader();
        var handle = MetadataTokens.EntityHandle(declared.MetadataToken);
        return module is not null && handle is { Kind: HandleKind.Parameter, IsNil: false } &&
            IsOutOnly(module.GetParameter((ParameterHandle)handle).Attributes);
    }

    /// <summary>
    ///     Whether the callee only writes the parameter: <c>[In, Out]</c> on a <c>ref</c> one sets both
    ///     flags.
    /// </summary>
    private static bool IsOutOnly(ParameterAttributes attributes) =>
        (attributes & (ParameterAttributes.In | ParameterAttributes.Out)) == ParameterAttributes.Out;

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
                graph.AddEdges(caught.LastSteps, node.Id, "ExceptionAssignment", syntax, sourceFilePath, symbol.Name);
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

        private void HandOverCallTaint(IOperation call, IMethodSymbol? target,
            IReadOnlyList<CallArgument> arguments, IReadOnlyList<TaintTrace?> argumentTaints, IOperation? instance)
        {
            if (_thrown is null || target is null)
            {
                return;
            }

            var usesOwnProvider = UsesOwnFormatProvider(call);
            if (!usesOwnProvider && CannotRaiseItsOperands(target))
            {
                return;
            }

            for (var index = 0; index < argumentTaints.Count; index++)
            {
                if (!IsOutParameter(arguments[index].Parameter) && !IsInlineFunction(arguments[index].Value)
                    && (usesOwnProvider
                        || !IsOnlyWrittenOut(target, arguments[index].Parameter, arguments[index].Value)))
                {
                    _thrown.Add(argumentTaints[index]);
                }
            }

            foreach (var operand in instance is null ? [] : OperandsNotYetHandedOver(instance, CallAfterCall))
            {
                _thrown.Add(GetTaint(operand));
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

            foreach (var operand in operation.ChildOperations
                .Where(operand => !IsInlineFunction(operand) && !IsWrittenAsOut(operand)))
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

        private void HandOverCallDerivation(IOperation call, IMethodSymbol? target,
            IEnumerable<IArgumentOperation> arguments, IOperation? instance)
        {
            if (_thrown is null || target is null)
            {
                return;
            }

            var usesOwnProvider = UsesOwnFormatProvider(call);
            if (!usesOwnProvider && CannotRaiseItsOperands(target))
            {
                return;
            }

            foreach (var argument in arguments
                .Where(argument => !IsOutParameter(argument.Parameter) && !IsInlineFunction(argument)
                    && (usesOwnProvider || !IsOnlyWrittenOut(target, argument.Parameter, argument.Value))))
            {
                _thrown.UnionWith(Derive(argument.Value));
            }

            foreach (var operand in instance is null ? [] : OperandsNotYetHandedOver(instance, CallAfterCall))
            {
                _thrown.UnionWith(Derive(operand));
            }
        }

        private void HandOverUnboundCallDerivation(IOperation operation)
        {
            if (_thrown is null || !IsUnboundCallThatMayRaise(model, operation))
            {
                return;
            }

            foreach (var operand in operation.ChildOperations
                .Where(operand => !IsInlineFunction(operand) && !IsWrittenAsOut(operand)))
            {
                _thrown.UnionWith(Derive(operand));
            }
        }
    }
}
