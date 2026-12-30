using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

// What the summaries of the source pass know about the variables of the body they walk.
public static partial class DataFlowAnalyzer
{
    private sealed partial class DataFlowSummaryCollector
    {
        private readonly record struct Assignment(IOperation Target, IOperation Value);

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
            private readonly HashSet<ISymbol> _grownAfterRead = new(SymbolEqualityComparer.Default);
            private readonly Dictionary<ISymbol, HashSet<Assignment>> _assignmentsThatRead =
                new(SymbolEqualityComparer.Default);
            private int _readsRemembered;

            /// <summary>Whether something grew after it was read, so an earlier read saw too little.</summary>
            public bool GrewAfterRead { get; set; }

            /// <summary>Whether a loop or the body around what is walked is walked until nothing grows.</summary>
            public bool IsSettling { get; private set; }

            public Assignment? CurrentAssignment { get; set; }

            /// <summary>The length of the body in characters.</summary>
            public int Length { get; set; }

            public void BeginSettling()
            {
                IsSettling = true;
                _grownAfterRead.Clear();
                _assignmentsThatRead.Clear();
                _readsRemembered = 0;
            }

            public void EndSettling() => IsSettling = false;

            /// <summary>The assignments whose value read a variable that has grown since.</summary>
            public List<Assignment> TakeStaleAssignments()
            {
                var stale = _grownAfterRead
                    .SelectMany(local => _assignmentsThatRead.GetValueOrDefault(local) ?? [])
                    .Distinct()
                    .ToList();
                _grownAfterRead.Clear();
                return stale;
            }

            public void AddLocal(ISymbol local, Derivation derivation)
            {
                if (!_locals.TryGetValue(local, out var held))
                {
                    _locals[local] = held = new Derivation();
                }

                if (held.UnionWith(derivation) && _readLocals.Contains(local))
                {
                    GrewAfterRead = true;
                    _grownAfterRead.Add(local);
                }
            }

            public bool TryReadLocal(ISymbol local, [NotNullWhen(true)] out Derivation? derivation)
            {
                _readLocals.Add(local);
                if (IsSettling && CurrentAssignment is { } assignment)
                {
                    RememberRead(local, assignment);
                }

                return _locals.TryGetValue(local, out derivation);
            }

            // At most one read for each character of the body. What is not remembered waits for the next walk.
            private void RememberRead(ISymbol local, Assignment assignment)
            {
                if (_readsRemembered >= Length)
                {
                    return;
                }

                if (!_assignmentsThatRead.TryGetValue(local, out var assignments))
                {
                    _assignmentsThatRead[local] = assignments = [];
                }

                if (assignments.Add(assignment))
                {
                    _readsRemembered++;
                }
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

            /// <summary>
            ///     Leaves the sources in the variables that the next local function may share. The parameters
            ///     are numbered, and the next function has its own.
            /// </summary>
            public void ForgetParameters()
            {
                _members.Clear();
                foreach (var held in _locals.Values)
                {
                    held.ForgetParameters();
                }
            }
        }

        private void BeginBody(int length)
        {
            _values.Length = length;
            if (_currentMethod is not null)
            {
                memberFacts?.StoredArguments.BeginBody(DescribeSymbol(_currentMethod), length);
            }
        }

        private void WalkBody(IOperation body, Action walk)
        {
            BeginBody(body.Syntax.Span.Length);
            if (_currentMethod is not null)
            {
                GetSummary(_currentMethod).Visits.Spend(_values.Length);
            }

            if (RunsOutOfOrder(body))
            {
                WalkUntilSettled(body, walk);
            }
            else
            {
                walk();
            }
        }

        /// <summary>
        ///     Walks a part that can run a statement before one that stands above it, and again while a value grew
        ///     after it was read. A loop is settled where it stands, so what is assigned after it never reaches the
        ///     statements before it. The loops inside it are settled with it.
        /// </summary>
        private void WalkUntilSettled(IOperation part, Action walk)
        {
            if (_values.IsSettling)
            {
                walk();
                return;
            }

            _values.BeginSettling();
            var grew = _values.GrewAfterRead;
            bool sawTooLittle;
            do
            {
                _values.GrewAfterRead = false;
                walk();
                sawTooLittle = _values.GrewAfterRead;
                grew |= sawTooLittle;
                SettleAssignments();
            } while (sawTooLittle && TryRunAgain(part.Syntax.Span.Length));

            _values.GrewAfterRead = grew;
            _values.EndSettling();
        }

        /// <summary>
        ///     Runs the assignments again that read a variable before it grew, until there are none. A value that a
        ///     loop hands on through many variables would otherwise need a walk of the whole loop for each of them.
        /// </summary>
        private void SettleAssignments()
        {
            while (_values.TakeStaleAssignments() is { Count: > 0 } stale &&
                   TryRunAgain(stale.Sum(assignment => assignment.Value.Syntax.Span.Length)))
            {
                foreach (var (target, value) in stale)
                {
                    RecordWrite(target, value);
                }
            }
        }

        /// <summary>Counts another run against the method's <see cref="RevisitLimit" />, a part by its share.</summary>
        private bool TryRunAgain(int length)
        {
            if (_currentMethod is null)
            {
                return false;
            }

            var visits = GetSummary(_currentMethod).Visits;
            if (!visits.TryVisit(length < _values.Length ? (double)length / _values.Length : 1))
            {
                return false;
            }

            visits.Spend(length);
            return true;
        }

        private static bool RunsOutOfOrder(IOperation body) => body.Descendants().Any(part => part is
            IAnonymousFunctionOperation or ILocalFunctionOperation or
            IBranchOperation { BranchKind: BranchKind.GoTo });

        public override void VisitForLoop(IForLoopOperation operation) =>
            WalkUntilSettled(operation, () => base.VisitForLoop(operation));

        public override void VisitForToLoop(IForToLoopOperation operation) =>
            WalkUntilSettled(operation, () => base.VisitForToLoop(operation));

        public override void VisitWhileLoop(IWhileLoopOperation operation) =>
            WalkUntilSettled(operation, () => base.VisitWhileLoop(operation));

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
            foreach (var (member, reached) in callee.MemberSinkCategories
                         .Where(entry => IsShared(entry.Key, onOwnReceiver)).ToList())
            {
                if (!_values.TryReadMember(member, out var parameters))
                {
                    continue;
                }

                foreach (var parameter in parameters)
                {
                    RecordSinkParameter(caller, parameter, reached);
                }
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
