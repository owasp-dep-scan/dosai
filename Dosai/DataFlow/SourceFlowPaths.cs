using Depscan.Source;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Depscan.DataFlow;

// The order in which the source pass walks a method that reads its input. Every branch starts from what held
// before it, the values are joined where paths meet, and a loop is walked again while its end brings something
// new to its start.
public static partial class DataFlowAnalyzer
{
    private sealed partial class DataFlowOperationWalker
    {
        // A value that had more last steps than this gets one step where its paths meet. Otherwise a variable
        // that is assigned in many branches gives an edge for every pair of its assignments.
        private const int MaxOpenSteps = 8;

        private readonly FlowState _flow = new();
        private readonly RevisitLimit _repeats = BeginRoot(graph);
        private readonly Dictionary<ILabelSymbol, JumpTarget> _exits = new(SymbolEqualityComparer.Default);
        private readonly List<FinallyBlock> _finallyBlocks = [];
        private FunctionBody? _function;

        private static RevisitLimit BeginRoot(DataFlowGraphBuilder graph)
        {
            var repeats = new RevisitLimit(RevisitLimit.MaxSourceWork);
            graph.BeginRoot(repeats);
            return repeats;
        }

        /// <summary>A place that jumps go to, and what they bring there.</summary>
        private sealed class JumpTarget(FlowFork from, int finallyDepth)
        {
            public FlowFork From { get; } = from;
            public int FinallyDepth { get; } = finallyDepth;
            public Arrivals Jumps { get; } = new(from);
            public FlowPath Arrived => Jumps.Path;

            /// <summary>What had arrived when the walk came by; null while it has not.</summary>
            public FlowPath? Seen { get; set; }
        }

        private sealed class FinallyBlock(FlowFork from, TextSpan statement)
        {
            public FlowFork From { get; } = from;

            /// <summary>Whether a jump to the label stays inside the try statement.</summary>
            public bool Holds(ILabelSymbol label) =>
                label.Locations.Any(location => statement.Contains(location.SourceSpan));

            /// <summary>The jumps that leave the try statement, which run the block on their way.</summary>
            public Dictionary<JumpTarget, Arrivals> Leaving { get; } = [];
        }

        private sealed class FunctionBody(FlowFork start, int finallyDepth, bool isRoot, bool hasErrorJumps)
        {
            /// <summary>Whether nothing follows the function, so that what it returns with is of no use.</summary>
            public bool IsRoot { get; } = isRoot;

            /// <summary>Whether Visual Basic's <c>On Error</c> goes on after a statement that failed.</summary>
            public bool HasErrorJumps { get; } = hasErrorJumps;

            public JumpTarget Return { get; } = new(start, finallyDepth);
            public Dictionary<ILabelSymbol, JumpTarget> Labels { get; } = new(SymbolEqualityComparer.Default);
        }

        // Joining

        private FlowPath Join(FlowPath first, FlowPath second, SyntaxNode at)
        {
            if (first.IsReachable != second.IsReachable) return first.IsReachable ? first : second;
            if (second.Changes.Count == 0 && first.Changes.Count == 0) return first;

            var changes = new Dictionary<string, (HeldValue Before, HeldValue After)>(StringComparer.Ordinal);
            foreach (var (key, change) in first.Changes.Concat(second.Changes))
            {
                if (!changes.ContainsKey(key))
                {
                    changes[key] = (change.Before, Join([first.Of(key, second), second.Of(key, first)], at));
                }
            }

            return new FlowPath(changes, first.IsReachable);
        }

        private HeldValue Join(List<HeldValue> values, SyntaxNode at)
        {
            var taints = new List<TaintTrace>();
            foreach (var value in values)
            {
                if (value.Taint is { } taint && !taints.Exists(known => ReferenceEquals(known, taint)))
                {
                    taints.Add(taint);
                }
            }

            if (taints.Count == 0) return values.TrueForAll(value => value.IsClean) ? HeldValue.Clean : default;
            return new HeldValue(taints.Count == 1 ? taints[0] : JoinTaints(taints, at), IsClean: false);
        }

        private TaintTrace JoinTaints(List<TaintTrace> taints, SyntaxNode at)
        {
            var joined = graph.LimitStarts(Combine(taints)! with { Starts = graph.StartsOf(taints) });
            if (joined.LastSteps.Count <= MaxOpenSteps) return joined;

            var last = graph.NodeOf(joined.LastSteps[^1]);
            var node = graph.AddNode("Join", last.Name, at, model, basePath, sourceFilePath, _currentMethod,
                isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: last.Symbol,
                typeName: last.Type, code: last.Name);
            graph.AddEdges(joined.LastSteps, node.Id, "Join", at, sourceFilePath, last.Name);
            return joined.Append(node.Id);
        }

        /// <summary>The taint of what an assignment leaves of the old value and what it adds.</summary>
        private TaintTrace? EitherTaint(IOperation assignment, IOperation target, IOperation value) =>
            Join([new HeldValue(GetTaint(target), IsClean: false), new HeldValue(GetTaint(value), IsClean: false)],
                assignment.Syntax).Taint;

        /// <summary>Whether a path brings a flow that the other one did not have.</summary>
        private bool BringsMore(FlowPath than, FlowPath path)
        {
            if (path.IsReachable && !than.IsReachable) return true;
            return path.Changes.Any(change =>
            {
                var before = than.Changes.TryGetValue(change.Key, out var known) ? known.After : change.Value.Before;
                return IsMore(before, change.Value.After);
            });
        }

        private bool IsMore(HeldValue before, HeldValue after)
        {
            if (after.Taint is not { } taint) return before.IsClean && !after.IsClean;
            if (ReferenceEquals(before.Taint, taint)) return false;
            return before.Taint is not { } known ||
                   taint.TaintKinds.Except(known.TaintKinds, StringComparer.OrdinalIgnoreCase).Any() ||
                   known.SanitizedFor?.Any(category => !taint.IsSanitizedFor(category)) == true ||
                   graph.StartsOf([known, taint]).Count > graph.StartsOf([known]).Count;
        }

        // Branches

        /// <summary>Walks what may be skipped.</summary>
        private void VisitOptional(IOperation? operation)
        {
            if (operation is null) return;
            var fork = _flow.Fork();
            Visit(operation);
            var walked = _flow.TakePathSince(fork);
            _flow.Follow(Join(FlowPath.Unchanged(fork.IsReachable), walked, operation.Syntax));
        }

        public override void VisitConditional(IConditionalOperation operation)
        {
            var guardedWhenTrue = GetSanitizedGuardKeys(operation.Condition, whenConditionIsTrue: true).ToList();
            var guardedWhenFalse = GetSanitizedGuardKeys(operation.Condition, whenConditionIsTrue: false).ToList();
            var fork = _flow.Fork();
            var (whenTrue, whenFalse) = VisitCondition(operation.Condition);

            _flow.Follow(whenTrue);
            TrustValidated(guardedWhenTrue, operation.Condition, isWorthReporting: true);
            Visit(operation.WhenTrue);
            var first = _flow.TakePathSince(fork);

            _flow.Follow(whenFalse);
            TrustValidated(guardedWhenFalse, operation.Condition,
                isWorthReporting: operation.WhenFalse is not null || !first.IsReachable);
            Visit(operation.WhenFalse);
            var second = _flow.TakePathSince(fork);
            _flow.Follow(Join(first, second, operation.Syntax));
        }

        /// <summary>
        ///     What a validator accepted holds no taint on this path. A flow that this ends, where code follows
        ///     that would have had it, is negative evidence.
        /// </summary>
        private void TrustValidated(List<string> keys, IOperation condition, bool isWorthReporting)
        {
            foreach (var key in keys.Distinct(StringComparer.Ordinal))
            {
                if (isWorthReporting && _flow.TaintOf(key) is { } taint)
                {
                    graph.RecordSanitizedGuard(taint, condition.Syntax, sourceFilePath);
                }

                _flow.Clean(key);
            }
        }

        /// <summary>Walks a condition; gives the paths on which it is true and false from its start.</summary>
        private (FlowPath WhenTrue, FlowPath WhenFalse) VisitCondition(IOperation condition)
        {
            var fork = _flow.Fork();
            if (MaxDepthReached || !IsSplit(condition))
            {
                Visit(condition);
                var path = _flow.TakePathSince(fork);
                return (path, path);
            }

            BeforeVisit(condition);
            EnterDepth();
            try
            {
                return condition is IBinaryOperation binary
                    ? VisitShortCircuit(binary)
                    : VisitNegation((IUnaryOperation)condition);
            }
            finally
            {
                ExitDepth();
            }
        }

        private static bool IsSplit(IOperation condition) => condition is
            IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, OperatorMethod: null } or
            IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr };

        private (FlowPath WhenTrue, FlowPath WhenFalse) VisitNegation(IUnaryOperation negation)
        {
            var (whenTrue, whenFalse) = VisitCondition(negation.Operand);
            return (whenFalse, whenTrue);
        }

        private (FlowPath WhenTrue, FlowPath WhenFalse) VisitShortCircuit(IBinaryOperation operation)
        {
            var isAnd = operation.OperatorKind == BinaryOperatorKind.ConditionalAnd;
            var fork = _flow.Fork();
            var left = VisitCondition(operation.LeftOperand);
            var (goesOn, stops) = isAnd ? left : (left.WhenFalse, left.WhenTrue);

            _flow.Follow(goesOn);
            var right = VisitCondition(operation.RightOperand);
            var middle = _flow.Fork();
            _flow.Follow(right.WhenTrue);
            var whenTrue = _flow.PathSince(fork);
            _flow.TakePathSince(middle);
            _flow.Follow(right.WhenFalse);
            var whenFalse = _flow.TakePathSince(fork);
            return isAnd
                ? (whenTrue, Join(stops, whenFalse, operation.Syntax))
                : (Join(stops, whenTrue, operation.Syntax), whenFalse);
        }

        public override void VisitBinaryOperator(IBinaryOperation operation)
        {
            if (!IsSplit(operation))
            {
                base.VisitBinaryOperator(operation);
                return;
            }

            var (whenTrue, whenFalse) = VisitShortCircuit(operation);
            _flow.Follow(Join(whenTrue, whenFalse, operation.Syntax));
        }

        public override void VisitCoalesce(ICoalesceOperation operation)
        {
            Visit(operation.Value);
            VisitOptional(operation.WhenNull);
        }

        public override void VisitConditionalAccess(IConditionalAccessOperation operation)
        {
            Visit(operation.Operation);
            VisitOptional(operation.WhenNotNull);
        }

        /// <summary><c>a ??= b</c> leaves the value <c>a</c> had, or <c>b</c>.</summary>
        public override void VisitCoalesceAssignment(ICoalesceAssignmentOperation operation)
        {
            if (EitherTaint(operation, operation.Target, operation.Value) is { } taint)
            {
                AssignTargetTaint(operation.Target, taint, operation.Syntax, "Assignment");
            }

            Visit(operation.Target);
            VisitOptional(operation.Value);
        }

        // Switches

        public override void VisitSwitch(ISwitchOperation operation)
        {
            if (UnionSwitchAnalysis.Inspect(operation) is { } unionFinding)
            {
                graph.RecordUnionSwitch(unionFinding, sourceFilePath, GetTaint(operation.Value));
            }

            PropagateOperandTaintToPatternVariables(operation.Value, operation.Cases
                .SelectMany(@case => @case.Clauses.OfType<IPatternCaseClauseOperation>())
                .Select(clause => clause.Pattern));
            Visit(operation.Value);

            var fork = _flow.Fork();
            var exit = _exits[operation.ExitLabel] = new JumpTarget(fork, _finallyBlocks.Count);
            var entries = VisitClauses(operation, fork, out var after);
            for (var index = 0; index < operation.Cases.Length; index++)
            {
                var section = operation.Cases[index];
                _flow.Follow(entries[index]);
                foreach (var clause in section.Clauses)
                {
                    if (clause.Label is { } label) ArriveAt(label, section.Syntax);
                }

                foreach (var statement in section.Body) Visit(statement);
                after = Join(after, _flow.TakePathSince(fork), operation.Syntax);
            }

            _flow.Follow(Join(after, exit.Arrived, operation.Syntax));
            ForgetLocals(operation, operation.Locals);
        }

        /// <summary>
        ///     Walks what the cases compare, in order, since a <c>when</c> that fails goes on to the next one and may
        ///     have assigned something. Gives the path into each section and the path past all of them.
        /// </summary>
        private FlowPath[] VisitClauses(ISwitchOperation operation, FlowFork fork, out FlowPath after)
        {
            var next = FlowPath.Unchanged(fork.IsReachable);
            var entries = new FlowPath[operation.Cases.Length];
            for (var index = 0; index < entries.Length; index++)
            {
                entries[index] = FlowPath.Unchanged(isReachable: false);
                foreach (var clause in operation.Cases[index].Clauses)
                {
                    var guard = (clause as IPatternCaseClauseOperation)?.Guard;
                    var matched = VisitCase(next, guard is null ? clause : clause.ChildOperations.First(), guard, fork);
                    entries[index] = Join(entries[index], matched.Path, clause.Syntax);
                    next = matched.Next;
                }
            }

            var defaultIndex = operation.Cases.ToList().FindIndex(section =>
                section.Clauses.Any(clause => clause.CaseKind == CaseKind.Default));
            if (defaultIndex >= 0) entries[defaultIndex] = Join(entries[defaultIndex], next, operation.Syntax);
            var isExhaustive = defaultIndex >= 0 || SwitchCoverage.CoversAll(operation, model.Compilation);
            after = next with { IsReachable = next.IsReachable && !isExhaustive };
            return entries;
        }

        /// <summary>Walks a case; gives the path on which it matches and the one to the next case.</summary>
        private (FlowPath Path, FlowPath Next) VisitCase(FlowPath start, IOperation pattern, IOperation? guard,
            FlowFork fork)
        {
            _flow.Follow(start);
            Visit(pattern);
            if (guard is null) return (_flow.TakePathSince(fork), start);

            var (matches, fails) = VisitCondition(guard);
            var beforeGuard = _flow.Fork();
            _flow.Follow(fails);
            var next = Join(start, _flow.PathSince(fork), guard.Syntax);
            _flow.TakePathSince(beforeGuard);
            _flow.Follow(matches);
            return (_flow.TakePathSince(fork), next);
        }

        public override void VisitSwitchExpression(ISwitchExpressionOperation operation)
        {
            if (UnionSwitchAnalysis.Inspect(operation) is { } unionFinding)
            {
                graph.RecordUnionSwitch(unionFinding, sourceFilePath, GetTaint(operation.Value));
            }

            PropagateOperandTaintToPatternVariables(operation.Value, operation.Arms.Select(arm => arm.Pattern));
            Visit(operation.Value);
            var fork = _flow.Fork();
            var after = FlowPath.Unchanged(isReachable: false);
            var next = FlowPath.Unchanged(fork.IsReachable);
            foreach (var arm in operation.Arms)
            {
                (var matched, next) = VisitCase(next, arm.Pattern, arm.Guard, fork);
                _flow.Follow(matched);
                Visit(arm.Value);
                after = Join(after, _flow.TakePathSince(fork), operation.Syntax);
            }

            _flow.Follow(after);
        }

        // Loops

        /// <summary>
        ///     Walks a loop. A round starts at the head, leaves the walk at the end of the body and gives the path
        ///     on which the loop ends instead. The loop is walked again while its end brings more to its head.
        /// </summary>
        private void WalkRounds(SyntaxNode syntax, Func<FlowFork, FlowPath> round, params ILabelSymbol[] exits)
        {
            var fork = _flow.Fork();
            var head = FlowPath.Unchanged(fork.IsReachable);
            for (var isRepeated = false;; isRepeated = true)
            {
                foreach (var exit in exits) _exits[exit] = new JumpTarget(fork, _finallyBlocks.Count);
                _flow.Follow(head);
                FlowPath after;
                using (graph.Repeat(isRepeated))
                {
                    after = round(fork);
                }

                var next = Join(head, _flow.TakePathSince(fork), syntax);
                if (!BringsMore(head, next) || !_repeats.TryVisit())
                {
                    after = AfterRounds(after, head, next);
                    foreach (var exit in exits)
                    {
                        after = Join(after, AfterRounds(_exits[exit].Arrived, head, next), syntax);
                    }

                    _flow.Follow(after);
                    return;
                }

                _repeats.Spend(syntax.Span.Length);
                head = next;
            }
        }

        /// <summary>
        ///     A way out of a loop with the steps that a round before it can have added. A round that brings no new
        ///     source ends the walk, so a value that the way left as it was still lacks them.
        /// </summary>
        private static FlowPath AfterRounds(FlowPath way, FlowPath head, FlowPath next)
        {
            var changes = new Dictionary<string, (HeldValue Before, HeldValue After)>(way.Changes,
                StringComparer.Ordinal);
            foreach (var (key, change) in next.Changes)
            {
                if (way.Of(key, next).IsSameAs(head.Of(key, next)))
                {
                    changes[key] = change;
                }
            }

            return way with { Changes = changes };
        }

        private void WalkLoop(ILoopOperation loop, Func<FlowFork, FlowPath> round) =>
            WalkRounds(loop.Syntax, round, loop.ExitLabel);

        private void VisitLoopBody(ILoopOperation loop)
        {
            var fork = _flow.Fork();
            var next = _exits[loop.ContinueLabel] = new JumpTarget(fork, _finallyBlocks.Count);
            Visit(loop.Body);
            var end = _flow.TakePathSince(fork);
            _flow.Follow(Join(end, next.Arrived, loop.Syntax));
        }

        /// <summary>Walks a loop condition, goes on where the loop does and gives the path that ends it.</summary>
        private FlowPath VisitLoopCondition(IOperation? condition, bool endsWhen, FlowFork head)
        {
            if (condition is null) return FlowPath.Unchanged(isReachable: false);
            var fork = _flow.Fork();
            var (whenTrue, whenFalse) = VisitCondition(condition);
            var (ends, goesOn) = endsWhen ? (whenTrue, whenFalse) : (whenFalse, whenTrue);
            _flow.Follow(ends);
            var after = _flow.PathSince(head);
            _flow.TakePathSince(fork);
            _flow.Follow(goesOn);
            if (condition.ConstantValue is not { HasValue: true, Value: bool always }) return after;
            if (always != endsWhen) return after with { IsReachable = false };
            _flow.IsReachable = false;
            return after;
        }

        public override void VisitWhileLoop(IWhileLoopOperation operation) => WalkLoop(operation, head =>
        {
            FlowPath after;
            if (operation.ConditionIsTop)
            {
                after = VisitLoopCondition(operation.Condition, operation.ConditionIsUntil, head);
                VisitLoopBody(operation);
            }
            else
            {
                VisitLoopBody(operation);
                after = VisitLoopCondition(operation.Condition, operation.ConditionIsUntil, head);
            }

            Visit(operation.IgnoredCondition);
            return after;
        });

        public override void VisitForLoop(IForLoopOperation operation)
        {
            foreach (var statement in operation.Before) Visit(statement);
            WalkLoop(operation, head =>
            {
                var after = VisitLoopCondition(operation.Condition, endsWhen: false, head);
                VisitLoopBody(operation);
                foreach (var statement in operation.AtLoopBottom) Visit(statement);
                return after;
            });
            ForgetLocals(operation, operation.Locals);
        }

        public override void VisitForToLoop(IForToLoopOperation operation)
        {
            Visit(operation.LoopControlVariable);
            Visit(operation.InitialValue);
            Visit(operation.LimitValue);
            Visit(operation.StepValue);
            WalkLoop(operation, head =>
            {
                var after = _flow.PathSince(head);
                VisitLoopBody(operation);
                foreach (var variable in operation.NextVariables) Visit(variable);
                return after;
            });
        }

        /// <summary>Each round gives the loop variable another element, tainted when the collection is.</summary>
        public override void VisitForEachLoop(IForEachLoopOperation operation)
        {
            Visit(operation.Collection);
            var rows = ForEachLoopVariables(operation.LoopControlVariable).Select(SymbolKey).ToList();
            List<string> cleaned = [];
            WalkLoop(operation, head =>
            {
                var after = _flow.PathSince(head);
                rows.ForEach(row => BeginNextRow(row, after));
                AssignLoopVariables(operation);
                Visit(operation.LoopControlVariable);
                VisitLoopBody(operation);
                cleaned = rows.SelectMany(_flow.CleanMembersOf).ToList();
                foreach (var variable in operation.NextVariables) Visit(variable);
                return after;
            });
            // A loop that cleans a member of every row leaves none with what it held before.
            if (!_exits[operation.ExitLabel].Arrived.IsReachable)
            {
                cleaned.ForEach(ForgetMember);
            }

            ForgetLocals(operation, operation.Locals);
        }

        // Jumps

        public override void VisitBranch(IBranchOperation operation)
        {
            if (_exits.TryGetValue(operation.Target, out var exit))
            {
                JumpTo(exit);
            }
            else if (_function is { } function)
            {
                JumpTo(LabelOf(function, operation.Target));
            }
        }

        private JumpTarget LabelOf(FunctionBody function, ILabelSymbol label)
        {
            if (!function.Labels.TryGetValue(label, out var target))
            {
                var depth = _finallyBlocks.FindLastIndex(block => block.Holds(label)) + 1;
                function.Labels[label] = target = new JumpTarget(function.Return.From, depth);
            }

            return target;
        }

        private void JumpTo(JumpTarget target)
        {
            if (_finallyBlocks.Count > target.FinallyDepth)
            {
                var block = _finallyBlocks[^1];
                if (!block.Leaving.TryGetValue(target, out var leaving))
                {
                    block.Leaving[target] = leaving = new Arrivals(block.From);
                }

                AddJump(leaving);
            }
            else
            {
                AddJump(target.Jumps);
            }

            _flow.IsReachable = false;
        }

        private void AddJump(Arrivals arrivals) =>
            arrivals.Add(_flow, (known, value) => Join([known, value], _currentSyntax!));

        public override void VisitLabeled(ILabeledOperation operation)
        {
            ArriveAt(operation.Label, operation.Syntax);
            base.VisitLabeled(operation);
        }

        /// <summary>Adds what the jumps to a label bring to what the walk has when it comes by.</summary>
        private void ArriveAt(ILabelSymbol label, SyntaxNode syntax)
        {
            if (_function is not { } function) return;
            var target = LabelOf(function, label);
            target.Seen = target.Arrived with { Changes = new(target.Arrived.Changes, StringComparer.Ordinal) };
            // `On Error GoTo` and `Resume` jump without a statement that says so.
            _flow.IsReachable |= function.HasErrorJumps && function.Return.From.IsReachable;
            if (target.Arrived.IsReachable)
            {
                _flow.Arrive(Join(_flow.PathSince(target.From), target.Arrived, syntax), target.From);
            }
        }

        public override void VisitReturn(IReturnOperation operation)
        {
            ReturnTaint(operation);
            if (operation.Kind == OperationKind.YieldReturn || _function is not { } function) return;
            if (function.IsRoot)
            {
                _flow.IsReachable = false;
            }
            else
            {
                JumpTo(function.Return);
            }
        }

        /// <summary>
        ///     Walks the body of a function, and again while a jump backwards brings more to a label than it had
        ///     when the walk came by.
        /// </summary>
        private void WalkFunction(SyntaxNode syntax, Action walk)
        {
            var enclosing = _function;
            var start = _flow.Fork();
            var function = _function = new FunctionBody(start, _finallyBlocks.Count, isRoot: enclosing is null,
                hasErrorJumps: ParameterOverwrites.ResumesAfterErrors(syntax));
            try
            {
                WalkOnce(function, syntax, walk);
                while (function.Labels.Values.Any(label => label.Seen is { } seen && BringsMore(seen, label.Arrived)) &&
                       _repeats.TryVisit())
                {
                    _repeats.Spend(syntax.Span.Length);
                    _flow.TakePathSince(start);
                    using (graph.Repeat(isRepeated: true)) WalkOnce(function, syntax, walk);
                }
            }
            finally
            {
                _function = enclosing;
            }

            _flow.Follow(Join(_flow.TakePathSince(start), function.Return.Arrived, syntax));
        }

        /// <summary>Walks a body. <c>On Error</c> can bring any value the body passed to the labels in it.</summary>
        private void WalkOnce(FunctionBody function, SyntaxNode syntax, Action walk)
        {
            if (!function.HasErrorJumps)
            {
                walk();
                return;
            }

            PassedValues passed;
            _flow.Watch();
            try
            {
                walk();
            }
            finally
            {
                passed = _flow.StopWatching();
            }

            var raised = AnyOf(passed, function.Return.From, syntax);
            foreach (var label in function.Labels.Values)
            {
                label.Jumps.Set(Join(label.Arrived, raised, syntax), label.Jumps.Touched);
            }
        }

        // A function that is written in place runs any number of times, or never.
        private void WalkInlineFunction(IAnonymousFunctionOperation operation) =>
            WalkRounds(operation.Syntax, head =>
            {
                var after = _flow.PathSince(head);
                WalkFunction(operation.Syntax, () => base.VisitAnonymousFunction(operation));
                return after;
            });

        // Try statements

        public override void VisitTry(ITryOperation operation)
        {
            var fork = _flow.Fork();
            var exit = new JumpTarget(fork, _finallyBlocks.Count);
            // The target of Visual Basic's `Exit Try`.
            if (operation.ExitLabel is { } label) _exits[label] = exit;
            if (operation.Finally is { } last)
            {
                WalkWithFinally(operation, last, fork);
            }
            else
            {
                _flow.Follow(WalkTryAndCatches(operation, fork));
            }

            if (exit.Arrived.IsReachable)
            {
                _flow.Follow(Join(_flow.TakePathSince(fork), exit.Arrived, operation.Syntax));
            }
        }

        private void WalkWithFinally(ITryOperation operation, IBlockOperation last, FlowFork fork)
        {
            var block = new FinallyBlock(fork, operation.Syntax.Span);
            _finallyBlocks.Add(block);
            _flow.Watch();
            FlowPath end;
            PassedValues passed;
            try
            {
                end = WalkTryAndCatches(operation, fork);
            }
            finally
            {
                passed = _flow.StopWatching();
                _finallyBlocks.RemoveAt(_finallyBlocks.Count - 1);
            }

            _flow.Follow(AnyOf(passed, fork, operation.Syntax));
            var beforeLast = _flow.Fork();
            Visit(last);
            var change = _flow.TakePathSince(beforeLast);
            _flow.TakePathSince(fork);
            foreach (var (target, leaving) in block.Leaving)
            {
                FollowFinally(leaving.Path, last, change);
                if (_flow.IsReachable) JumpTo(target);
                _flow.TakePathSince(fork);
            }

            FollowFinally(end, last, change);
        }

        /// <summary>
        ///     Goes on through a <c>finally</c> block from one end of its <c>try</c> statement. What the block did
        ///     when it was walked with every value the statement passed takes the place of a walk that costs too much.
        /// </summary>
        private void FollowFinally(FlowPath path, IBlockOperation last, FlowPath change)
        {
            if (!path.IsReachable || change.Changes.Count == 0 || !_repeats.TryVisit())
            {
                FollowBoth(path, change);
                return;
            }

            _repeats.Spend(last.Syntax.Span.Length);
            _flow.Follow(path);
            using (graph.Repeat(isRepeated: true)) Visit(last);
        }

        private void FollowBoth(FlowPath first, FlowPath second)
        {
            _flow.Follow(first);
            _flow.Follow(second with { IsReachable = first.IsReachable && second.IsReachable });
        }

        /// <summary>A handler can start from any point of the block, so it starts with every value it passed.</summary>
        private FlowPath AnyOf(PassedValues passed, FlowFork fork, SyntaxNode at)
        {
            var changes = new Dictionary<string, (HeldValue Before, HeldValue After)>(StringComparer.Ordinal);
            foreach (var (key, before, taken) in passed.All)
            {
                changes[key] = (before, Join([before, .. taken], at));
            }

            return new FlowPath(changes, fork.IsReachable);
        }

        private FlowPath WalkTryAndCatches(ITryOperation operation, FlowFork fork)
        {
            var enclosing = _thrown;
            var thrown = operation.Catches.IsEmpty && enclosing is null ? null : new ThrownValues();
            _thrown = thrown;
            _flow.Watch();
            PassedValues passed;
            try
            {
                Visit(operation.Body);
            }
            finally
            {
                passed = _flow.StopWatching();
                _thrown = enclosing;
            }

            var end = _flow.TakePathSince(fork);
            var caught = thrown?.Combined();
            enclosing?.Add(caught);
            if (operation.Catches.IsEmpty) return end;
            var start = AnyOf(passed, fork, operation.Syntax);
            foreach (var clause in operation.Catches)
            {
                _flow.Follow(start);
                (_caught, _filtered) = (caught, null);
                Visit(clause);
                end = Join(end, _flow.TakePathSince(fork), operation.Syntax);
                if (_filtered is { } filtered)
                {
                    start = StartAfterFilter(start, filtered, fork, clause.Syntax);
                }
            }

            return end;
        }

        /// <summary>What the next clause starts with when the filter of the one before it may have refused.</summary>
        private FlowPath StartAfterFilter(FlowPath start, FlowPath filtered, FlowFork fork, SyntaxNode at)
        {
            _flow.Follow(start);
            _flow.Follow(Join(FlowPath.Unchanged(start.IsReachable), filtered, at));
            return _flow.TakePathSince(fork);
        }

        // Scopes

        public override void VisitUsing(IUsingOperation operation)
        {
            base.VisitUsing(operation);
            ForgetLocals(operation, operation.Locals);
        }

        /// <summary>
        ///     Ends the scope of C# locals, whose names other scopes of the method can use again. A Visual Basic
        ///     local keeps its value from one round of a loop to the next.
        /// </summary>
        private void ForgetLocals(IOperation scope, IEnumerable<ILocalSymbol> locals)
        {
            if (scope.Language != LanguageNames.CSharp) return;
            foreach (var local in locals)
            {
                _flow.CleanMembersOf(SymbolKey(local)).ForEach(_flow.Forget);
                _flow.Forget(SymbolKey(local));
            }
        }
    }
}
