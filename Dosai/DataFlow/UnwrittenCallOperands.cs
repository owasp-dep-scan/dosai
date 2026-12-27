using Depscan.Source;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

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
            case IForEachLoopOperation loop when ImplicitCalls.Deconstructs(loop):
                return [loop.Collection];
            case IAwaitOperation awaited:
                return [awaited.Operation];
            default:
                return OperandsOfPatternOrRange(operation) ?? OperandsTurnedIntoText(operation);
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
        IListPatternOperation { IndexerSymbol: IPropertySymbol { ContainingType.SpecialType: not SpecialType.System_String } } list
            when list.Patterns.Any(pattern => pattern is not (IDiscardPatternOperation or ISlicePatternOperation)) => MatchedValue(list),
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
    ///     <see cref="FormattableString" /> calls none of them yet.
    /// </summary>
    private static IEnumerable<IOperation> OperandsTurnedIntoText(IOperation operation)
    {
        switch (operation)
        {
            case IInterpolatedStringOperation { Parent: not IConversionOperation { Type.SpecialType: SpecialType.None } } text:
                return text.Parts.OfType<IInterpolationOperation>().Select(part => part.Expression).Where(MayRaiseWhenFormatted);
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

    /// <summary>Whether writing a value as text runs a <c>ToString()</c> that could put the value into an exception.</summary>
    private static bool MayRaiseWhenFormatted(IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true, OperatorMethod: null } conversion)
        {
            value = conversion.Operand;
        }

        return value.Type is not { } type ||
            type.SpecialType != SpecialType.System_String && !PlainValueTypes.Contains($"{type.ContainingNamespace?.ToDisplayString()}.{type.MetadataName}");
    }
}
