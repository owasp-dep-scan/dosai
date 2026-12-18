using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan;

/// <summary>
///     What a program's source calls, reads and instantiates, named as metadata names it, for
///     <c>--dependency-flows reachable</c> to start its walk from: the part an application
///     assembly's instructions play on a built tree (issue #183). A call counts whether or not
///     a tainted value passes through it.
/// </summary>
internal sealed class SourceReachSeeds
{
    internal readonly record struct Call(string Type, string Member, int ParameterCount, bool IsVirtual);

    // What a `using` and a `foreach` call, which no operation names. The compiler can name them
    // for a statement that binds, which in an unbuilt tree it may not.
    private static readonly Call Disposal = new("System.IDisposable", "Dispose", 0, true);

    private static readonly Call AsyncDisposal = new("System.IAsyncDisposable", "DisposeAsync", 0, true);

    private static readonly Call[] Enumeration =
    [
        new("System.Collections.IEnumerable", "GetEnumerator", 0, true),
        new("System.Collections.IEnumerator", "MoveNext", 0, true),
        new("System.Collections.IEnumerator", "get_Current", 0, true),
        new("System.Collections.Generic.IEnumerable`1", "GetEnumerator", 0, true),
        new("System.Collections.Generic.IEnumerator`1", "get_Current", 0, true),
        Disposal
    ];

    private static readonly Call[] AsyncEnumeration =
    [
        new("System.Collections.Generic.IAsyncEnumerable`1", "GetAsyncEnumerator", 1, true),
        new("System.Collections.Generic.IAsyncEnumerator`1", "MoveNextAsync", 0, true),
        new("System.Collections.Generic.IAsyncEnumerator`1", "get_Current", 0, true),
        AsyncDisposal
    ];

    private readonly HashSet<Call> _calls = [];
    private readonly HashSet<(string Type, string Name)> _readFields = [];
    private readonly HashSet<string> _instantiatedTypes = new(StringComparer.Ordinal);

    public IReadOnlyCollection<Call> Calls => _calls;

    public IReadOnlyCollection<(string Type, string Name)> ReadFields => _readFields;

    public IReadOnlyCollection<string> InstantiatedTypes => _instantiatedTypes;

    /// <summary>
    ///     Records the base constructors that run without the source naming them. Every type the
    ///     program declares counts: a framework creates a controller that no source creates.
    /// </summary>
    public void AddBaseConstructors(Compilation compilation)
    {
        var types = new List<INamedTypeSymbol>();
        DispatchResolver.SourceIndex.CollectTypes(compilation.Assembly.GlobalNamespace, types);
        foreach (var constructor in types
                     .SelectMany(type => type.BaseType?.InstanceConstructors ?? [])
                     .Where(constructor => constructor.Parameters.All(parameter => parameter.IsOptional || parameter.IsParams)))
        {
            AddCall(constructor);
        }
    }

    public void Add(IOperation operation)
    {
        switch (operation)
        {
            case IInvocationOperation invocation:
                AddCall(invocation.TargetMethod);
                break;
            case IObjectCreationOperation creation:
                AddCall(creation.Constructor);
                AddInstantiated(creation.Type);
                break;
            case IMethodReferenceOperation reference:
                AddCall(reference.Method);
                break;
            case IPropertyReferenceOperation reference:
                AddAccessors(reference);
                break;
            case IEventReferenceOperation reference:
                AddCall(reference.Parent is IEventAssignmentOperation { Adds: false } ? null : reference.Event.AddMethod);
                AddCall(reference.Parent is IEventAssignmentOperation { Adds: true } ? null : reference.Event.RemoveMethod);
                break;
            case IFieldReferenceOperation { Field: { IsConst: false, ContainingType: { } declaringType } field } when IsInMetadata(field) && !IsAssigned(operation):
                _readFields.Add((MetadataName(declaringType), field.MetadataName));
                break;
            case ITypeOfOperation typeOf:
                AddInstantiated(typeOf.TypeOperand);
                break;
            case IUsingOperation { IsAsynchronous: true } or IUsingDeclarationOperation { IsAsynchronous: true }:
                _calls.Add(AsyncDisposal);
                break;
            case IUsingOperation or IUsingDeclarationOperation:
                _calls.Add(Disposal);
                break;
            case IForEachLoopOperation loop:
                _calls.UnionWith(IsAwaited(loop) ? AsyncEnumeration : Enumeration);
                break;
            default:
                AddCall(OperatorOf(operation));
                break;
        }
    }

    public void AddCall(IMethodSymbol? method)
    {
        if (method is null)
        {
            return;
        }

        foreach (var argument in method.TypeArguments)
        {
            AddInstantiated(argument);
        }

        // The body of an extension is in the static method that declares it in metadata.
        var target = method.AssociatedExtensionImplementation ?? method.ReducedFrom ?? method;
        if (target.ContainingType is not { } declaringType || !IsInMetadata(target))
        {
            return;
        }

        _calls.Add(new Call(MetadataName(declaringType), target.MetadataName, target.Parameters.Length, target.IsVirtual || target.IsAbstract || target.IsOverride));
        foreach (var parameter in target.Parameters)
        {
            AddInstantiated(parameter.Type);
        }
    }

    private void AddAccessors(IPropertyReferenceOperation reference)
    {
        var isAssigned = IsAssigned(reference);
        if (!isAssigned)
        {
            AddCall(reference.Property.GetMethod);
        }

        if (isAssigned || reference.Parent is ICompoundAssignmentOperation or ICoalesceAssignmentOperation or IIncrementOrDecrementOperation or ITupleOperation or IInvalidOperation)
        {
            AddCall(reference.Property.SetMethod);
        }
    }

    /// <summary>Whether a loop is an <c>await foreach</c>, which the operation says only for a statement that binds.</summary>
    private static bool IsAwaited(IForEachLoopOperation loop) =>
        loop.Syntax is CommonForEachStatementSyntax statement && statement.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword);

    /// <summary>Whether the reference is the target of a plain assignment, which does not read it.</summary>
    private static bool IsAssigned(IOperation reference) =>
        reference.Parent is ISimpleAssignmentOperation assignment && assignment.Target == reference;

    private static IMethodSymbol? OperatorOf(IOperation operation) => operation switch
    {
        IConversionOperation conversion => conversion.OperatorMethod,
        IBinaryOperation binary => binary.OperatorMethod,
        IUnaryOperation unary => unary.OperatorMethod,
        IIncrementOrDecrementOperation step => step.OperatorMethod,
        ICompoundAssignmentOperation compound => compound.OperatorMethod,
        _ => null
    };

    /// <summary>
    ///     Records a type with its type arguments and every type it derives from: a type of the
    ///     program's own is in no package, and the members it inherits can be.
    /// </summary>
    private void AddInstantiated(ITypeSymbol? type)
    {
        if (type is IArrayTypeSymbol array)
        {
            AddInstantiated(array.ElementType);
            return;
        }

        if (type is not INamedTypeSymbol named)
        {
            return;
        }

        foreach (var argument in named.TypeArguments)
        {
            AddInstantiated(argument);
        }

        for (var current = named; current is not null; current = current.BaseType)
        {
            _instantiatedTypes.Add(MetadataName(current));
        }
    }

    private static bool IsInMetadata(ISymbol symbol) => symbol.Locations.Any(location => location.IsInMetadata);

    /// <summary>A type's name as the reach index keys it: the nesting chain joined by dots, arity markers kept (<c>Ns.Outer.Box`1</c>).</summary>
    private static string MetadataName(INamedTypeSymbol type)
    {
        var name = type.MetadataName;
        for (var declaring = type.ContainingType; declaring is not null; declaring = declaring.ContainingType)
        {
            name = $"{declaring.MetadataName}.{name}";
        }

        return type.ContainingNamespace is { IsGlobalNamespace: false } containing ? $"{containing.ToDisplayString()}.{name}" : name;
    }
}
