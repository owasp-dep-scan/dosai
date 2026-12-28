using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.VisualBasic;
using CSharpForEachStatement = Microsoft.CodeAnalysis.CSharp.Syntax.CommonForEachStatementSyntax;
using VisualBasicAwait = Microsoft.CodeAnalysis.VisualBasic.Syntax.AwaitExpressionSyntax;
using VisualBasicForEach = Microsoft.CodeAnalysis.VisualBasic.Syntax.ForEachBlockSyntax;

namespace Depscan.Source;

/// <summary>A method the compiler calls that no invocation, creation or accessor operation names.</summary>
/// <param name="Method">The method, an extension method in its static form.</param>
/// <param name="Syntax">The syntax that makes the compiler add the call.</param>
/// <param name="Construct">What the source wrote, for the row's evidence.</param>
/// <param name="Receiver">The static type the call is made on, when a virtual call may dispatch.</param>
internal readonly record struct ImplicitCall(IMethodSymbol Method, SyntaxNode Syntax, string Construct, ITypeSymbol? Receiver);

/// <summary>
///     The calls the compiler adds, as Roslyn reports them for C# and Visual Basic. The call graph
///     and the reach seeds of <c>--dependency-flows reachable</c> both read them here. A statement
///     that does not bind gives nothing.
/// </summary>
internal static class ImplicitCalls
{
    public static IEnumerable<ImplicitCall> For(IOperation operation, SemanticModel model) => operation switch
    {
        IUsingOperation statement => Disposals(statement.Resources, statement.IsAsynchronous, model),
        IUsingDeclarationOperation declaration => Disposals(declaration.DeclarationGroup, declaration.IsAsynchronous, model),
        IForEachLoopOperation loop => Enumeration(loop, model),
        IAwaitOperation awaited => Await(awaited, model),
        IDeconstructionAssignmentOperation assignment => Deconstruction(assignment, model),
        IRecursivePatternOperation { DeconstructSymbol: IMethodSymbol deconstruct } pattern => One(deconstruct, pattern.Syntax, "positional pattern", pattern.MatchedType),
        IListPatternOperation list => ListPattern(list),
        ISlicePatternOperation slice => Slice(slice),
        IImplicitIndexerReferenceOperation indexer => ImplicitIndexer(indexer),
        IWithOperation with => Copy(with),
        ICollectionExpressionOperation collection => Collection(collection, model),
        IVariableDeclaratorOperation declarator => Pinned(declarator),
        IConversionOperation conversion => One(conversion.OperatorMethod, conversion.Syntax, "user-defined conversion"),
        IBinaryOperation binary => Binary(binary),
        IUnaryOperation unary => One(unary.OperatorMethod, unary.Syntax, "user-defined operator"),
        IIncrementOrDecrementOperation step => One(step.OperatorMethod, step.Syntax, "user-defined operator"),
        ICompoundAssignmentOperation compound => Compound(compound),
        ICoalesceOperation coalesce => One(coalesce.ValueConversion.MethodSymbol, coalesce.Syntax, "user-defined conversion"),
        _ => []
    };

    /// <summary>
    ///     Which accessors a property or indexer reference runs. A plain or deconstruction
    ///     assignment only writes; a compound, coalescing or increment assignment reads and writes.
    /// </summary>
    public static (bool Reads, bool Writes) Access(IOperation reference)
    {
        var current = reference;
        var parent = reference.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            current = parent;
            parent = parent.Parent;
        }

        return parent switch
        {
            ISimpleAssignmentOperation assignment when ReferenceEquals(assignment.Target, current) => (false, true),
            ICompoundAssignmentOperation compound when ReferenceEquals(compound.Target, current) => (true, true),
            ICoalesceAssignmentOperation coalesce when ReferenceEquals(coalesce.Target, current) => (true, true),
            IIncrementOrDecrementOperation => (true, true),
            ITupleOperation tuple when IsDeconstructionTarget(tuple) => (false, true),
            _ => (true, false)
        };
    }

    /// <summary>The accessors <paramref name="reference" /> calls on <paramref name="property" />, the getter first.</summary>
    public static IEnumerable<IMethodSymbol> Accessors(IOperation reference, IPropertySymbol property)
    {
        var (reads, writes) = Access(reference);
        // A property that returns a reference is written through what its getter returns.
        if ((reads || (property.SetMethod is null && (property.ReturnsByRef || property.ReturnsByRefReadonly))) && property.GetMethod is { } getter)
        {
            yield return getter;
        }

        if (writes && property.SetMethod is { } setter)
        {
            yield return setter;
        }
    }

    /// <summary>
    ///     The constructor of <paramref name="baseType" /> that a constructor with no initializer
    ///     calls: the parameterless one, else the only one whose parameters are all optional, else
    ///     the only one that takes a <c>params</c> list besides them.
    /// </summary>
    public static IMethodSymbol? ImplicitBaseConstructor(INamedTypeSymbol baseType, INamedTypeSymbol derived, Compilation compilation)
    {
        var applicable = baseType.InstanceConstructors
            .Where(constructor => constructor.Parameters.All(parameter => parameter.IsOptional || parameter.IsParams)
                                  && compilation.IsSymbolAccessibleWithin(constructor, derived))
            .ToList();
        return applicable.Find(constructor => constructor.Parameters.Length == 0)
               ?? Only(applicable.Where(constructor => constructor.Parameters.All(parameter => !parameter.IsParams)))
               ?? Only(applicable);
    }

    /// <summary>A record class's copy constructor, written or generated.</summary>
    public static IMethodSymbol? CopyConstructor(INamedTypeSymbol type) =>
        type is { IsRecord: true, IsReferenceType: true }
            ? type.InstanceConstructors.FirstOrDefault(constructor => constructor.Parameters.Length == 1
                && SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, type))
            : null;

    private static IMethodSymbol? Only(IEnumerable<IMethodSymbol> methods)
    {
        using var enumerator = methods.GetEnumerator();
        if (!enumerator.MoveNext())
        {
            return null;
        }

        var first = enumerator.Current;
        return enumerator.MoveNext() ? null : first;
    }

    private static IEnumerable<ImplicitCall> One(IMethodSymbol? method, SyntaxNode syntax, string construct, ITypeSymbol? receiver = null)
    {
        if (method is null)
        {
            return [];
        }

        return [new ImplicitCall(method.GetConstructedReducedFrom() ?? method, syntax, construct, receiver)];
    }

    private static bool IsDeconstructionTarget(ITupleOperation tuple)
    {
        IOperation outermost = tuple;
        while (outermost.Parent is ITupleOperation or IConversionOperation or IDeclarationExpressionOperation)
        {
            outermost = outermost.Parent;
        }

        return outermost.Parent is IDeconstructionAssignmentOperation assignment && ReferenceEquals(assignment.Target, outermost);
    }

    private static IEnumerable<ImplicitCall> Disposals(IOperation resources, bool isAsynchronous, SemanticModel model)
    {
        if (resources is IVariableDeclarationGroupOperation group)
        {
            foreach (var declaration in group.Declarations)
            {
                foreach (var declarator in declaration.Declarators)
                {
                    foreach (var call in Disposal(declarator.Symbol.Type, declarator.Syntax, isAsynchronous, model))
                    {
                        yield return call;
                    }
                }
            }

            yield break;
        }

        foreach (var call in Disposal(resources.Type, resources.Syntax, isAsynchronous, model))
        {
            yield return call;
        }
    }

    /// <summary>
    ///     The member a <c>using</c> calls: a ref struct's public pattern method, and for
    ///     <c>await using</c> the pattern method first, else the type's implementation of the
    ///     disposal interface.
    /// </summary>
    private static IEnumerable<ImplicitCall> Disposal(ITypeSymbol? type, SyntaxNode syntax, bool isAsynchronous, SemanticModel model)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }

        if (type is null or { TypeKind: TypeKind.Error })
        {
            return [];
        }

        var name = isAsynchronous ? "DisposeAsync" : "Dispose";
        var method = isAsynchronous || type.IsRefLikeType ? PatternMethod(type, name, syntax, model) : null;
        if (method is null)
        {
            var contract = model.Compilation.GetTypeByMetadataName(isAsynchronous ? "System.IAsyncDisposable" : "System.IDisposable");
            if (contract?.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault() is { } declared)
            {
                if (SymbolEqualityComparer.Default.Equals(type, contract) || type.AllInterfaces.Contains(contract, SymbolEqualityComparer.Default))
                {
                    method = type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct }
                        ? type.FindImplementationForInterfaceMember(declared) as IMethodSymbol
                        : declared;
                }
                else if (type is ITypeParameterSymbol parameter && parameter.ConstraintTypes.Any(constraint => SymbolEqualityComparer.Default.Equals(constraint, contract) || constraint.AllInterfaces.Contains(contract, SymbolEqualityComparer.Default)))
                {
                    method = declared;
                }
            }
        }

        return One(method, syntax, isAsynchronous ? "await using" : "using", type);
    }

    /// <summary>A public instance method, or an accessible one the type inherits, that takes no argument.</summary>
    private static IMethodSymbol? PatternMethod(ITypeSymbol type, string name, SyntaxNode syntax, SemanticModel model) =>
        model.LookupSymbols(syntax.SpanStart, type, name)
            .OfType<IMethodSymbol>()
            .FirstOrDefault(method => !method.IsStatic && method.DeclaredAccessibility == Accessibility.Public
                                      && method.Parameters.All(parameter => parameter.IsOptional || parameter.IsParams));

    private static IEnumerable<ImplicitCall> Enumeration(IForEachLoopOperation loop, SemanticModel model)
    {
        var syntax = loop.Collection.Syntax;
        var type = Unconverted(loop.Collection).Type;
        IMethodSymbol? getEnumerator = null, moveNext = null, current = null, dispose = null, elementConversion = null, currentConversion = null;
        Microsoft.CodeAnalysis.CSharp.AwaitExpressionInfo? moveNextAwait = null, disposeAwait = null;
        if (loop.Syntax is CSharpForEachStatement statement)
        {
            var info = model.GetForEachStatementInfo(statement);
            (getEnumerator, moveNext, current, dispose) = (info.GetEnumeratorMethod, info.MoveNextMethod, info.CurrentProperty?.GetMethod, info.DisposeMethod);
            (elementConversion, currentConversion) = (info.ElementConversion.MethodSymbol, info.CurrentConversion.MethodSymbol);
            if (info.IsAsynchronous)
            {
                (moveNextAwait, disposeAwait) = (info.MoveNextAwaitableInfo, info.DisposeAwaitableInfo);
            }
        }
        else if (loop.Syntax is VisualBasicForEach block)
        {
            var info = model.GetForEachStatementInfo(block);
            (getEnumerator, moveNext, current, dispose) = (info.GetEnumeratorMethod, info.MoveNextMethod, info.CurrentProperty?.GetMethod, info.DisposeMethod);
            (elementConversion, currentConversion) = (info.ElementConversion.MethodSymbol, info.CurrentConversion.MethodSymbol);
        }

        var enumerator = getEnumerator?.ReturnType;
        // Disposal is reported as the interface member for a class that implements it.
        if (dispose is { ContainingType.TypeKind: TypeKind.Interface } && enumerator is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } implementing
            && implementing.FindImplementationForInterfaceMember(dispose) is IMethodSymbol implementation)
        {
            dispose = implementation;
        }
        var construct = loop.IsAsynchronous ? "await foreach" : "foreach";
        var calls = One(getEnumerator, syntax, construct, type)
            .Concat(One(moveNext, syntax, construct, enumerator))
            .Concat(One(current, syntax, construct, enumerator))
            .Concat(One(dispose, syntax, construct, enumerator))
            .Concat(One(currentConversion, syntax, "user-defined conversion"))
            .Concat(One(elementConversion, syntax, "user-defined conversion"));
        if (moveNextAwait is { } next)
        {
            calls = calls.Concat(AwaitMembers(next.GetAwaiterMethod, next.IsCompletedProperty, next.GetResultMethod, syntax, moveNext?.ReturnType));
        }

        if (disposeAwait is { } disposed)
        {
            calls = calls.Concat(AwaitMembers(disposed.GetAwaiterMethod, disposed.IsCompletedProperty, disposed.GetResultMethod, syntax, dispose?.ReturnType));
        }

        if (loop.Syntax is ForEachVariableStatementSyntax deconstructing)
        {
            calls = calls.Concat(Deconstruction(model.GetDeconstructionInfo(deconstructing), deconstructing.Variable));
        }

        return calls;
    }

    private static IOperation Unconverted(IOperation operation)
    {
        while (operation is IConversionOperation { IsImplicit: true } conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    private static IEnumerable<ImplicitCall> Await(IAwaitOperation awaited, SemanticModel model)
    {
        var type = awaited.Operation.Type;
        if (awaited.Syntax is AwaitExpressionSyntax expression)
        {
            var info = model.GetAwaitExpressionInfo(expression);
            return AwaitMembers(info.GetAwaiterMethod, info.IsCompletedProperty, info.GetResultMethod, expression, type);
        }

        if (awaited.Syntax is VisualBasicAwait visualBasic)
        {
            var info = model.GetAwaitExpressionInfo(visualBasic);
            return AwaitMembers(info.GetAwaiterMethod, info.IsCompletedProperty, info.GetResultMethod, visualBasic, type);
        }

        return [];
    }

    private static IEnumerable<ImplicitCall> AwaitMembers(IMethodSymbol? getAwaiter, IPropertySymbol? isCompleted, IMethodSymbol? getResult, SyntaxNode syntax, ITypeSymbol? awaitedType) =>
        One(getAwaiter, syntax, "await", awaitedType)
            .Concat(One(isCompleted?.GetMethod, syntax, "await", getAwaiter?.ReturnType))
            .Concat(One(getResult, syntax, "await", getAwaiter?.ReturnType));

    /// <summary>
    ///     Whether a deconstruction, or the loop variable of a <c>foreach</c>, calls a <c>Deconstruct</c>
    ///     method.
    /// </summary>
    public static bool Deconstructs(IOperation operation) => operation is { SemanticModel: { } model } and
        (IDeconstructionAssignmentOperation or IForEachLoopOperation { Syntax: ForEachVariableStatementSyntax }) &&
        For(operation, model).Any(call => call.Construct == "deconstruction");

    private static IEnumerable<ImplicitCall> Deconstruction(IDeconstructionAssignmentOperation assignment, SemanticModel model) =>
        assignment.Syntax is AssignmentExpressionSyntax syntax ? Deconstruction(model.GetDeconstructionInfo(syntax), syntax) : [];

    private static IEnumerable<ImplicitCall> Deconstruction(DeconstructionInfo root, SyntaxNode syntax)
    {
        var pending = new Stack<DeconstructionInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var info = pending.Pop();
            foreach (var call in One(info.Method, syntax, "deconstruction", info.Method?.ReceiverType))
            {
                yield return call;
            }

            foreach (var call in One(info.Conversion?.MethodSymbol, syntax, "user-defined conversion"))
            {
                yield return call;
            }

            for (var index = info.Nested.IsDefault ? -1 : info.Nested.Length - 1; index >= 0; index--)
            {
                pending.Push(info.Nested[index]);
            }
        }
    }

    private static IEnumerable<ImplicitCall> ListPattern(IListPatternOperation list)
    {
        var calls = One((list.LengthSymbol as IPropertySymbol)?.GetMethod, list.Syntax, "list pattern", list.InputType);
        // A discard reads no element.
        return list.Patterns.Any(pattern => pattern is not (IDiscardPatternOperation or ISlicePatternOperation))
            ? calls.Concat(One((list.IndexerSymbol as IPropertySymbol)?.GetMethod, list.Syntax, "list pattern", list.InputType))
            : calls;
    }

    private static IEnumerable<ImplicitCall> Slice(ISlicePatternOperation slice) =>
        slice.Pattern is null or IDiscardPatternOperation
            ? []
            : One(slice.SliceSymbol as IMethodSymbol ?? (slice.SliceSymbol as IPropertySymbol)?.GetMethod, slice.Syntax, "slice pattern", slice.InputType);

    private static IEnumerable<ImplicitCall> ImplicitIndexer(IImplicitIndexerReferenceOperation indexer)
    {
        var receiver = indexer.Instance.Type;
        var calls = One((indexer.LengthSymbol as IPropertySymbol)?.GetMethod, indexer.Syntax, "implicit index or range", receiver);
        var accessed = indexer.IndexerSymbol switch
        {
            IMethodSymbol slice => [slice],
            IPropertySymbol property => Accessors(indexer, property),
            _ => []
        };
        return calls.Concat(accessed.SelectMany(method => One(method, indexer.Syntax, "implicit index or range", receiver)));
    }

    private static IEnumerable<ImplicitCall> Copy(IWithOperation with) =>
        with.Type is INamedTypeSymbol type ? One(CopyConstructor(type), with.Syntax, "with expression") : [];

    /// <summary>A collection expression's builder method, or the constructor and <c>Add</c> method it fills the collection with.</summary>
    private static IEnumerable<ImplicitCall> Collection(ICollectionExpressionOperation collection, SemanticModel model)
    {
        var calls = One(collection.ConstructMethod, collection.Syntax, "collection expression");
        if (collection.ConstructMethod is not { MethodKind: MethodKind.Constructor } || collection.Elements.IsEmpty || collection.Type is not { } type)
        {
            return calls;
        }

        var add = Only(model.LookupSymbols(collection.Syntax.SpanStart, type, "Add", includeReducedExtensionMethods: true)
            .OfType<IMethodSymbol>()
            .Where(method => !method.IsStatic && method.Parameters.Length == 1));
        return calls.Concat(One(add, collection.Syntax, "collection expression", type));
    }

    /// <summary>A <c>fixed</c> statement over a type with a <c>GetPinnableReference</c> method.</summary>
    private static IEnumerable<ImplicitCall> Pinned(IVariableDeclaratorOperation declarator)
    {
        if (declarator.Syntax is not VariableDeclaratorSyntax { Initializer.Value: { } value, Parent.Parent: FixedStatementSyntax }
            || declarator.SemanticModel is not { } model
            || model.GetTypeInfo(value).Type is not { } type
            || type is IArrayTypeSymbol or IPointerTypeSymbol
            || type.SpecialType == SpecialType.System_String)
        {
            return [];
        }

        return One(PatternMethod(type, "GetPinnableReference", value, model), value, "fixed statement", type);
    }

    /// <summary>An operator method, and for <c>&amp;&amp;</c> and <c>||</c> the <c>false</c> or <c>true</c> operator that decides them.</summary>
    private static IEnumerable<ImplicitCall> Binary(IBinaryOperation binary)
    {
        var calls = One(binary.OperatorMethod, binary.Syntax, "user-defined operator");
        var test = binary.OperatorKind switch
        {
            BinaryOperatorKind.ConditionalAnd => "op_False",
            BinaryOperatorKind.ConditionalOr => "op_True",
            _ => null
        };
        return test is null || binary.OperatorMethod is not { ContainingType: { } declaring }
            ? calls
            : calls.Concat(One(declaring.GetMembers(test).OfType<IMethodSymbol>().FirstOrDefault(), binary.Syntax, "user-defined operator"));
    }

    private static IEnumerable<ImplicitCall> Compound(ICompoundAssignmentOperation compound) =>
        One(compound.InConversion.MethodSymbol, compound.Syntax, "user-defined conversion")
            .Concat(One(compound.OperatorMethod, compound.Syntax, "user-defined operator"))
            .Concat(One(compound.OutConversion.MethodSymbol, compound.Syntax, "user-defined conversion"));
}
