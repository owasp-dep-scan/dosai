using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

// Fields and properties that a method assigns on another object than its own, as in `session.User = typed`.
public static partial class DataFlowAnalyzer
{
    /// <summary>
    ///     The field or property of an object that an expression names. Not one of the framework, such as the text
    ///     of a control, nor one of a tuple or an anonymous type, which are also used by code that has nothing to do
    ///     with the method that assigns them.
    /// </summary>
    private static ReceiverMember? TreeMemberOf(IOperation operation) =>
        operation is IMemberReferenceOperation { Instance: not null, Member: var member } &&
        member is IFieldSymbol or IPropertySymbol { IsIndexer: false } &&
        !member.DeclaringSyntaxReferences.IsEmpty &&
        member.ContainingType is { IsAnonymousType: false, IsTupleType: false }
            ? MemberOf(member)
            : null;

    private sealed partial class DataFlowSummaryCollector
    {
        private void RecordOutsideWrite(ReceiverMember member, Derivation written)
        {
            if (memberFacts is not null)
            {
                memberFacts.AddSources(member.FromOutside, SourcesLeftIn(written));
                memberFacts.StoredArguments.Store(DescribeSymbol(_currentMethod!), written.ParametersLeft, member);
                memberFacts.StoredArguments.Copy(written.Read, member);
            }
        }

        private void RecordPassedArguments(IMethodSymbol callee, IReadOnlyList<CallArgument> arguments)
        {
            if (callee.DeclaringSyntaxReferences.IsEmpty)
            {
                return;
            }

            var callerKey = DescribeSymbol(_currentMethod!);
            var calleeKey = DescribeSymbol(callee.OriginalDefinition);
            foreach (var argument in arguments)
            {
                RecordPassedArgument(callerKey, calleeKey, argument, Derive(argument.Value));
            }
        }

        private void RecordPassedArgument(string callerKey, string calleeKey, CallArgument argument, Derivation value)
        {
            if (memberFacts is null || value.IsEmpty)
            {
                return;
            }

            memberFacts.StoredArguments.PassOn(callerKey, value.ParametersLeft, calleeKey, argument.Index);
            memberFacts.StoredArguments.Pass(SourcesLeftIn(value), value.Read, calleeKey, argument.Index);
            if (argument.Parameter is { } parameter && PositionalProperty(parameter) is { } property)
            {
                RecordOutsideWrite(MemberOf(property), value);
            }
        }

        private static MemberSources SourcesLeftIn(Derivation value) =>
            new([.. value.SourcesLeft], value.SourceConfidence, Origin: null);
    }

    private sealed partial class DataFlowOperationWalker
    {
        /// <summary>
        ///     The sources that other methods assign to a member. One assigned on another object counts only where
        ///     a type also assigns a source to its own member of that name: without that, every use of a member
        ///     that one dialog fills would be a flow.
        /// </summary>
        private MemberSources? AssignedSources(ReceiverMember member) =>
            memberFacts?.SourcesOf(member) ??
            (memberFacts?.HasSourceByName(member) == true ? memberFacts.SourcesOf(member.FromOutside) : null);
    }
}
