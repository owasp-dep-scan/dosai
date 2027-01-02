using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

// Property accessors in the source pass: a read calls the getter and an assignment calls the setter, so both
// passes over a body treat them as they treat the calls that are written out.
public static partial class DataFlowAnalyzer
{
    /// <summary>The value that an assignment passes to a setter.</summary>
    private static CallArgument SetterArgument(IMethodSymbol setter, IOperation value) =>
        new(setter.Parameters.Length - 1, value, value.Syntax, setter.Parameters.LastOrDefault());

    private static bool IsAssigned(IPropertyReferenceOperation property)
    {
        IOperation target = property;
        while (target.Parent is IConversionOperation conversion) target = conversion;
        return target.Parent is ISimpleAssignmentOperation assignment && assignment.Target == target;
    }

    private sealed partial class DataFlowSummaryCollector
    {
        public override void VisitPropertyReference(IPropertyReferenceOperation operation)
        {
            if (!IsAssigned(operation) && operation.Property.GetMethod is { } getter)
            {
                PropagateCalleeSummary(getter, [], IsOwnReceiver(operation.Instance));
                IndexCaller(getter);
            }

            base.VisitPropertyReference(operation);
        }

        private void PropagateSetterSummary(IMethodSymbol setter, IOperation value, IOperation? instance)
        {
            PropagateCalleeSummary(setter, [SetterArgument(setter, value)], IsOwnReceiver(instance));
            IndexCaller(setter);
        }
    }

    private sealed partial class DataFlowOperationWalker
    {
        public override void VisitPropertyReference(IPropertyReferenceOperation operation)
        {
            if (!IsAssigned(operation) && operation.Property.GetMethod is { } getter)
            {
                ProcessReceiverMemberSink(operation, getter, operation.Instance);
            }

            base.VisitPropertyReference(operation);
        }

        /// <summary>
        ///     Whether the setter hands the value to every sink that it hands the property to. Any other setter may
        ///     read the value back where its summary does not follow it, and finds it only after the store.
        /// </summary>
        private bool StoreRepeatsSetterFlow(ISimpleAssignmentOperation assignment)
        {
            if (Strip(assignment.Target) is not IPropertyReferenceOperation { Property: var property } ||
                property.SetMethod is not { } setter || !TryGetSummary(setter, out var summary) ||
                !summary.ParameterSinkCategories.TryGetValue(setter.Parameters.Length - 1, out var ofValue) ||
                GetTaint(assignment.Value) is null)
            {
                return false;
            }

            var member = property.IsStatic ? GlobalMemberPrefix + MemberName(property) : MemberName(property);
            return !summary.MemberSinkCategories.TryGetValue(member, out var ofProperty) ||
                   ofProperty.All(ofValue.Contains);
        }

        private void ProcessSetterSummarySink(IOperation operation, IMethodSymbol setter, IOperation value,
            IOperation? instance)
        {
            if (TryGetSummary(setter, out var summary) && summary.SinkParameterIndexes.Count > 0)
            {
                ProcessInterproceduralSink(operation, setter, [SetterArgument(setter, value)], [GetTaint(value)]);
            }

            ProcessReceiverMemberSink(operation, setter, instance);
        }
    }
}
