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
        /// <summary>
        ///     Records the sources in a value that goes into a member of another object, those included that the
        ///     value takes from an object which assigned them itself, as in <c>session.User = login.User</c>.
        /// </summary>
        private void RecordOutsideWrite(ReceiverMember member, Derivation written)
        {
            if (memberFacts is null)
            {
                return;
            }

            memberFacts.AddSources(member.FromOutside, written.SourcesLeft, written.SourceConfidence);
            foreach (var read in written.Read)
            {
                memberFacts.AddReader(read, DescribeSymbol(_currentMethod!));
                if (memberFacts.SourcesOf(read) is { } held)
                {
                    memberFacts.AddSources(member.FromOutside, held.Categories, held.Confidence);
                }
            }
        }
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
