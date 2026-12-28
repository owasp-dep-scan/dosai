using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

public static partial class DataFlowAnalyzer
{
    private readonly record struct ChainLink(IMethodSymbol Method, IEnumerable<IOperation> Operands, IOperation Before);

    /// <summary>
    ///     What a call, an indexer or an operator hands over for the chain of its own kind before it. A link
    ///     that can raise has done so itself, and reading each whole prefix again would cost the square of the
    ///     chain's length. A link that raises nothing has left its operands to the next one.
    /// </summary>
    private static IEnumerable<IOperation> OperandsNotYetHandedOver(IOperation value,
        Func<IOperation, ChainLink?> linkOfTheKind)
    {
        while (linkOfTheKind(value) is { } link)
        {
            if (!CannotRaiseItsOperands(link.Method))
            {
                yield break;
            }

            foreach (var operand in link.Operands)
            {
                yield return operand;
            }

            value = link.Before;
        }

        yield return value;
    }

    private static ChainLink? CallAfterCall(IOperation value) =>
        value is IInvocationOperation { Instance: IInvocationOperation before } call
            ? new ChainLink(call.TargetMethod, call.Arguments.Select(argument => argument.Value), before)
            : null;

    private static ChainLink? OperatorAfterOperator(IOperation value) =>
        value is IBinaryOperation
        {
            OperatorMethod: { } method, LeftOperand: IBinaryOperation { OperatorMethod: not null } before
        } binary
            ? new ChainLink(method, [binary.RightOperand], before)
            : null;

    // A property between two indexers, as Shelf in rooms[0].Shelf["a"], goes with the one before it.
    private static ChainLink? IndexerAfterIndexer(IOperation value) =>
        value is IPropertyReferenceOperation
        {
            Instance: IPropertyReferenceOperation { Arguments.IsEmpty: false } indexer
        } property
            ? LinkOf(property.Arguments.IsEmpty ? indexer : property)
            : null;

    private static ChainLink? LinkOf(IPropertyReferenceOperation indexer) =>
        indexer is { Property.GetMethod: { } getter, Instance: { } before }
            ? new ChainLink(getter, indexer.Arguments.Select(argument => argument.Value), before)
            : null;
}
