using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

// What the summaries of the source pass know about the variables of the body they walk.
public static partial class DataFlowAnalyzer
{
    private sealed partial class DataFlowSummaryCollector
    {
        /// <summary>
        ///     What each local and assigned parameter of a body derives from, and which parameters it stored in
        ///     which members. A summary has to see through <c>var cmd = "run " + c; Process.Start(cmd);</c>,
        ///     which names no parameter at the sink. Every assignment adds, so a branch only adds too.
        /// </summary>
        private sealed class BodyValues
        {
            private readonly Dictionary<ISymbol, Derivation> _locals = new(SymbolEqualityComparer.Default);
            private readonly Dictionary<string, HashSet<int>> _members = new(StringComparer.Ordinal);
            private readonly HashSet<ISymbol> _readLocals = new(SymbolEqualityComparer.Default);
            private readonly HashSet<string> _readMembers = new(StringComparer.Ordinal);

            /// <summary>Whether something grew after it was read, so an earlier read saw too little.</summary>
            public bool GrewAfterRead { get; set; }

            public void AddLocal(ISymbol local, Derivation derivation)
            {
                if (!_locals.TryGetValue(local, out var held))
                {
                    _locals[local] = held = new Derivation();
                }

                GrewAfterRead |= held.UnionWith(derivation) && _readLocals.Contains(local);
            }

            public bool TryReadLocal(ISymbol local, [NotNullWhen(true)] out Derivation? derivation)
            {
                _readLocals.Add(local);
                return _locals.TryGetValue(local, out derivation);
            }

            public void AddMember(string member, IReadOnlySet<int> parameters)
            {
                if (parameters.Count == 0)
                {
                    return;
                }

                if (!_members.TryGetValue(member, out var held))
                {
                    _members[member] = held = [];
                }

                var before = held.Count;
                held.UnionWith(parameters);
                GrewAfterRead |= held.Count > before && _readMembers.Contains(member);
            }

            public bool TryReadMember(string member, [NotNullWhen(true)] out HashSet<int>? parameters)
            {
                _readMembers.Add(member);
                return _members.TryGetValue(member, out parameters);
            }
        }

        /// <summary>
        ///     Walks a body, and again while a value grew after it was read, when the body can run a statement
        ///     before one that stands above it: a loop, a jump, or a function that is called later. Every
        ///     walk counts against the method's <see cref="RevisitLimit" />.
        /// </summary>
        private void WalkUntilSettled(IOperation body, Action walk)
        {
            walk();
            if (_currentMethod is null) return;
            var visits = GetSummary(_currentMethod).Visits;
            visits.Spend(body.Syntax.Span.Length);
            if (!_values.GrewAfterRead || !RunsOutOfOrder(body)) return;
            while (_values.GrewAfterRead && visits.TryVisit())
            {
                _values.GrewAfterRead = false;
                walk();
                visits.Spend(body.Syntax.Span.Length);
            }
        }

        private static bool RunsOutOfOrder(IOperation body) => body.Descendants().Any(part => part is
            ILoopOperation or IAnonymousFunctionOperation or ILocalFunctionOperation or
            IBranchOperation { BranchKind: BranchKind.GoTo });

        /// <summary>The variables and members a deconstruction writes, through nested tuples.</summary>
        private static IEnumerable<IOperation> DeconstructionTargets(IOperation target) => Strip(target) switch
        {
            ITupleOperation tuple => tuple.Elements.SelectMany(DeconstructionTargets),
            IDeclarationExpressionOperation declaration => DeconstructionTargets(declaration.Expression),
            var single => [single]
        };

        /// <summary>
        ///     A member the callee hands to a sink reaches it with what this method stored there before the
        ///     call. A static member needs no receiver, any other is the callee's only on the same object.
        /// </summary>
        private void RecordSinkMembers(DataFlowMethodSummary caller, DataFlowMethodSummary callee, bool onOwnReceiver)
        {
            foreach (var member in callee.ReceiverSinkMembers.Where(member => IsShared(member, onOwnReceiver)).ToList())
            {
                if (!_values.TryReadMember(member, out var parameters))
                {
                    continue;
                }

                foreach (var parameter in parameters)
                {
                    AddUnique(caller.SinkParameterIndexes, parameter);
                }

                AddAll(caller.SinkCategories, callee.SinkCategories);
            }
        }

        /// <summary>What a callee stores of its argument in a member is what this method stored there.</summary>
        private void RecordCalleeMemberWrites(DataFlowMethodSummary callee, int argument, Derivation derivation,
            bool onOwnReceiver)
        {
            if (callee.MemberWrites.TryGetValue(argument, out var members))
            {
                foreach (var member in members.Where(member => IsShared(member, onOwnReceiver)))
                {
                    _values.AddMember(member, derivation.Parameters);
                }
            }
        }

        private static bool IsShared(string member, bool onOwnReceiver) =>
            onOwnReceiver || member.StartsWith(GlobalMemberPrefix, StringComparison.Ordinal);
    }
}
