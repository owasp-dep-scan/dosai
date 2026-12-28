using Depscan.Source;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using VisualBasicSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Depscan.DataFlow;

// The operands that the source pass hands to a catch for a call the compiler adds. The IL pass sees
// the call itself (OperandsHandedToHandlers), and the two must give the same answer.
public static partial class DataFlowAnalyzer
{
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
                var accessor = written ? property.Property.SetMethod : property.Property.GetMethod;
                if (accessor is not null && CannotRaiseItsOperands(accessor))
                {
                    return [];
                }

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
            case IUnaryOperation { OperatorMethod: { } method } unary when !CannotRaiseItsOperands(method):
                return [unary.Operand];
            case IConversionOperation { OperatorMethod: { Name: not "op_Implicit" } method } conversion
                when !CannotRaiseItsOperands(method):
                return [conversion.Operand];
            case IIncrementOrDecrementOperation { OperatorMethod: { } method } step
                when !CannotRaiseItsOperands(method):
                return [step.Target];
            case ICompoundAssignmentOperation { OperatorMethod: { } method } compound when !CannotRaiseItsOperands(method):
                return [compound.Target, compound.Value];
            case IForEachLoopOperation loop when loop.Collection is not { Type: IArrayTypeSymbol } and not IConversionOperation { IsImplicit: true, Operand.Type: IArrayTypeSymbol or { SpecialType: SpecialType.System_String } }:
                return [loop.Collection];
            case IForEachLoopOperation loop when ImplicitCalls.Deconstructs(loop):
                return [loop.Collection];
            case IAwaitOperation awaited:
                return [awaited.Operation];
            default:
                return OperandsOfPatternOrRange(operation)
                    ?? OperandsOfAddedCall(operation)
                    ?? OperandsTurnedIntoText(operation);
        }
    }

    /// <summary>
    ///     The value a deconstruction, a positional or list pattern, an implicit index or a range is
    ///     applied to, when the compiler calls <c>Deconstruct</c>, an indexer or a slicing method on
    ///     it; null for any other operation. A character of a string is read without such a call.
    /// </summary>
    private static IEnumerable<IOperation>? OperandsOfPatternOrRange(IOperation operation) => operation switch
    {
        IDeconstructionAssignmentOperation assignment when ImplicitCalls.Deconstructs(assignment) => [assignment.Value],
        IRecursivePatternOperation { DeconstructSymbol: IMethodSymbol } => MatchedValue(operation),
        // On an object, a positional pattern reads through ITuple, whose indexer a discard skips.
        IRecursivePatternOperation { DeconstructSymbol: ITypeSymbol } pattern
            when pattern.DeconstructionSubpatterns.Any(part => part is not IDiscardPatternOperation) =>
            MatchedValue(operation),
        IListPatternOperation
        {
            IndexerSymbol: IPropertySymbol { ContainingType.SpecialType: not SpecialType.System_String }
        } list
            when list.Patterns.Any(pattern => pattern is not (IDiscardPatternOperation or ISlicePatternOperation)) =>
            MatchedValue(list),
        ISlicePatternOperation { Pattern: not (null or IDiscardPatternOperation) } => MatchedValue(operation),
        IImplicitIndexerReferenceOperation
        {
            IndexerSymbol: not IPropertySymbol { ContainingType.SpecialType: SpecialType.System_String }
        } indexer =>
            [indexer.Instance, indexer.Argument],
        // An array has no slicing method: the compiler calls RuntimeHelpers.GetSubArray.
        IArrayElementReferenceOperation
        {
            Indices: [{ Type: { Name: "Range", ContainingNamespace.Name: "System" } } range]
        } element =>
            [element.ArrayReference, range],
        _ => null
    };

    /// <summary>
    ///     What a <c>using</c> disposes, what <c>with</c> copies, and what Visual Basic converts,
    ///     compares or computes by a call; null for any other operation.
    /// </summary>
    private static IEnumerable<IOperation>? OperandsOfAddedCall(IOperation operation) => operation switch
    {
        IUsingOperation statement => DisposedResources(statement, statement.Resources),
        IUsingDeclarationOperation declaration => DisposedResources(declaration, declaration.DeclarationGroup),
        IWithOperation with when CallsOnTheCopy(with) => [with.Operand],
        ITupleBinaryOperation tuple => ComparedByOwnOperator(tuple.LeftOperand, tuple.RightOperand),
        ICollectionExpressionOperation collection when AddsByCall(collection.Type) =>
            collection.Elements.Select(element => element is ISpreadOperation spread ? spread.Operand : element),
        IConversionOperation conversion when ConvertsAtRunTime(conversion) => [conversion.Operand],
        IBinaryOperation late when IsLateBoundOperator(late, late.LeftOperand, late.RightOperand) =>
            [late.LeftOperand, late.RightOperand],
        IUnaryOperation late when IsLateBoundOperator(late, late.Operand) => [late.Operand],
        ICompoundAssignmentOperation late when IsLateBoundOperator(late, late.Target, late.Value) =>
            [late.Target, late.Value],
        ISwitchOperation choice when IsLateBoundSelect(choice) => [choice.Value],
        _ => null
    };

    /// <summary>
    ///     The resources a <c>using</c> disposes, when <see cref="ImplicitCalls" /> finds a method
    ///     it calls on them: each variable's initial value, or the expression in the parentheses.
    /// </summary>
    private static IEnumerable<IOperation> DisposedResources(IOperation statement, IOperation resources)
    {
        if (statement.SemanticModel is not { } model || !ImplicitCalls.For(statement, model).Any())
        {
            return [];
        }

        return resources is IVariableDeclarationGroupOperation group
            ? group.Declarations.SelectMany(declaration => declaration.Declarators)
                .Select(declarator => declarator.GetVariableInitializer()?.Value)
                .OfType<IOperation>()
            : [resources];
    }

    /// <summary>
    ///     Whether <c>with</c> calls a method on the copy or the value copied: the clone method of a
    ///     record class, or a property setter of a value type. An anonymous type is built anew.
    /// </summary>
    private static bool CallsOnTheCopy(IWithOperation with) =>
        // Only a record class can be copied this way, as itself or as what a type parameter stands for.
        with.Type is { IsReferenceType: true, IsAnonymousType: false } ||
        with.Type is { IsValueType: true } &&
        with.Initializer.Initializers.Any(part =>
            part is ISimpleAssignmentOperation { Target: IPropertyReferenceOperation });

    /// <summary>
    ///     The elements of a tuple <c>==</c> or <c>!=</c> that an operator compares which can put
    ///     them into an exception.
    /// </summary>
    private static IEnumerable<IOperation> ComparedByOwnOperator(IOperation left, IOperation right)
    {
        if (WithoutImplicitConversion(left) is ITupleOperation first &&
            WithoutImplicitConversion(right) is ITupleOperation second &&
            first.Elements.Length == second.Elements.Length)
        {
            return first.Elements.Zip(second.Elements)
                .SelectMany(pair => ComparedByOwnOperator(pair.First, pair.Second));
        }

        return HasRaisingEquality(left.Type) || HasRaisingEquality(right.Type) ? [left, right] : [];
    }

    private static IOperation WithoutImplicitConversion(IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true, OperatorMethod: null } conversion)
        {
            value = conversion.Operand;
        }

        return value;
    }

    /// <summary>Whether comparing two values of a type calls an operator that can raise them.</summary>
    internal static bool HasRaisingEquality(ITypeSymbol? type) =>
        HasRaisingEquality(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    private static bool HasRaisingEquality(ITypeSymbol? type, HashSet<ITypeSymbol> visitedTuples)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }

        if (type is INamedTypeSymbol { IsTupleType: true } tuple)
        {
            return visitedTuples.Add(tuple) &&
                tuple.TupleElements.Any(element => HasRaisingEquality(element.Type, visitedTuples));
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers("op_Equality").Concat(current.GetMembers("op_Inequality"))
                .Any(member => !CannotRaiseItsOperands(member)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Whether a collection expression fills its type by calls that take the elements: an
    ///     <c>Add</c> method or a collection builder. The framework's own collections are filled
    ///     without such a call.
    /// </summary>
    private static bool AddsByCall(ITypeSymbol? type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } named &&
        !(named.ContainingNamespace?.ToDisplayString() is { } space &&
          (space == "System" || space.StartsWith("System.", StringComparison.Ordinal)));

    /// <summary>
    ///     Whether Visual Basic converts a value by a call that can put it into an exception: from
    ///     a <c>String</c> or an <c>Object</c> to a number, <c>Boolean</c> or <c>Date</c>, and from an
    ///     <c>Object</c> to a <c>Char</c>, a <c>String</c> or a type parameter.
    ///     <c>DirectCast</c> and <c>TryCast</c> only check the type.
    /// </summary>
    private static bool ConvertsAtRunTime(IConversionOperation conversion)
    {
        if (conversion.OperatorMethod is not null || conversion.Syntax.Language != LanguageNames.VisualBasic ||
            conversion.Syntax is VisualBasicSyntax.DirectCastExpressionSyntax
                or VisualBasicSyntax.TryCastExpressionSyntax ||
            conversion.Operand.Type is not
                { SpecialType: SpecialType.System_String or SpecialType.System_Object } from ||
            conversion.Type is not { } to)
        {
            return false;
        }

        // A String becomes a nullable through the conversion to its value type, an Object by unboxing.
        var fromText = from.SpecialType == SpecialType.System_String;
        if (fromText &&
            to is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            to = nullable.TypeArguments[0];
        }

        // Taking the characters of a String raises nothing.
        if (fromText && (to.SpecialType == SpecialType.System_Char ||
                to is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Char }))
        {
            return false;
        }

        return to.TypeKind == TypeKind.Enum ||
            to.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_Double
                or SpecialType.System_DateTime ||
            !fromText && (to.SpecialType == SpecialType.System_String || to.TypeKind == TypeKind.TypeParameter);
    }

    /// <summary>
    ///     Whether Visual Basic runs an operator on an <c>Object</c> by a call. <c>Is</c> and
    ///     <c>IsNot</c> only compare references, and concatenation is handled with the other text.
    /// </summary>
    private static bool IsLateBoundOperator(IOperation operation, params IOperation[] operands)
    {
        if (operation.Syntax.Language != LanguageNames.VisualBasic ||
            operation is IBinaryOperation { OperatorMethod: not null } or IUnaryOperation { OperatorMethod: not null }
                or ICompoundAssignmentOperation { OperatorMethod: not null } ||
            // `Is` and `IsNot` are Equals and NotEquals; `=` on an Object is ObjectValueEquals.
            operation is IBinaryOperation
            {
                OperatorKind: BinaryOperatorKind.Concatenate
                    or BinaryOperatorKind.Equals
                    or BinaryOperatorKind.NotEquals
            })
        {
            return false;
        }

        return operands.Any(operand => operand.Type?.SpecialType == SpecialType.System_Object);
    }

    /// <summary>A Visual Basic <c>Select Case</c> on an <c>Object</c> compares it by a call.</summary>
    private static bool IsLateBoundSelect(ISwitchOperation choice) =>
        choice.Syntax.Language == LanguageNames.VisualBasic &&
        choice.Value.Type?.SpecialType == SpecialType.System_Object;

    /// <summary>The value that the <c>is</c> or <c>switch</c> around a pattern matches.</summary>
    private static IEnumerable<IOperation> MatchedValue(IOperation pattern)
    {
        for (var current = pattern.Parent; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case IIsPatternOperation match:
                    return [match.Value];
                case ISwitchExpressionOperation choice:
                    return [choice.Value];
                case ISwitchOperation choice:
                    return [choice.Value];
            }
        }

        return [];
    }

    /// <summary>
    ///     The operands of an interpolated string or a concatenation whose <c>ToString()</c> the
    ///     program may have written. An interpolated string that becomes a
    ///     <see cref="FormattableString" /> or <see cref="IFormattable" /> calls none of them yet;
    ///     every other conversion formats it first.
    /// </summary>
    private static IEnumerable<IOperation> OperandsTurnedIntoText(IOperation operation)
    {
        switch (operation)
        {
            case IInterpolatedStringOperation text when !IsFormattedLater(text):
                return text.Parts.OfType<IInterpolationOperation>()
                    .Select(part => part.Expression)
                    .Where(MayRaiseWhenFormatted);
            // Visual Basic concatenates an Object at run time, and the exception can name either operand.
            case IBinaryOperation
            {
                OperatorMethod: null, OperatorKind: BinaryOperatorKind.Concatenate,
                Type.SpecialType: SpecialType.System_Object
            } late:
                return [late.LeftOperand, late.RightOperand];
            case IBinaryOperation
            {
                OperatorMethod: null, OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Concatenate,
                Type.SpecialType: SpecialType.System_String
            } joined:
                return new[] { joined.LeftOperand, joined.RightOperand }.Where(MayRaiseWhenFormatted);
            case ICompoundAssignmentOperation
            {
                OperatorMethod: null, Type.SpecialType: SpecialType.System_String
            } appended:
                return new[] { appended.Value }.Where(MayRaiseWhenFormatted);
            default:
                return [];
        }
    }

    /// <summary>Whether an interpolated string is kept as its format and arguments, not written out.</summary>
    private static bool IsFormattedLater(IInterpolatedStringOperation text)
    {
        var parent = text.Parent;
        while (parent is IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        return parent is IConversionOperation
        {
            Type:
            {
                Name: "FormattableString" or "IFormattable",
                ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
            }
        };
    }

    /// <summary>
    ///     Whether writing a value as text runs a <c>ToString()</c> that could put the value into an
    ///     exception.
    /// </summary>
    private static bool MayRaiseWhenFormatted(IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true, OperatorMethod: null } conversion)
        {
            value = conversion.Operand;
        }

        return value.Type is not { } type || !Describe(type).IsPlainValueOrText;
    }
}
