using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Text;

namespace Depscan.DataFlow;

// Where control goes after an instruction, exception handling included, for the two abstract
// interpreters of the IL data-flow pass (method bodies and method summaries). Exception tables
// come from inspected assemblies and are untrusted: an offset that names no instruction gives no
// successor, and what a path remembers about regions is bounded.
public static partial class DataFlowAnalyzer
{
    /// <summary>An interpreter state the control flow can copy, join and enter a handler with.</summary>
    private interface IFlowState<TState, TTaint> where TTaint : class
    {
        IlRegionState<TTaint> Regions { get; }
        TState Clone();

        /// <summary>Empties the evaluation stack and everything kept parallel to it.</summary>
        void ClearStack();

        void Push(TTaint? taint);

        /// <summary>The slots the state holds, the measure of what processing it costs.</summary>
        int SlotCount { get; }

        /// <summary>Whether the two refer to the same places wherever both hold a value.</summary>
        bool Agrees(TState other);

        /// <summary>Joins <paramref name="other" /> into this state; whether it grew.</summary>
        bool Join(TState other);
    }

    /// <summary>A <c>leave</c> on its way to its target through the finally blocks it exits, innermost first.</summary>
    private readonly record struct PendingLeave(int[] Finallys, int Position, int Target)
    {
        /// <summary>The region of the finally block that is running.</summary>
        public int Region => Finallys[Position];
    }

    /// <summary>
    ///     What a path remembers about exception regions: the exception object that entered each
    ///     catch or filter handler it is in, where something reads it again, and the leaves whose
    ///     finally blocks are running. An entry is dropped as soon as control is outside its
    ///     handler, so paths that have left the handlers compare equal.
    /// </summary>
    private sealed class IlRegionState<TTaint> where TTaint : class
    {
        /// <summary>Nested finally blocks a path follows; a leave past it goes straight to its target.</summary>
        private const int MaxPendingLeaves = 64;

        private Dictionary<int, TTaint>? _caught;
        private List<PendingLeave>? _leaves;

        public bool CanLeave => _leaves is null || _leaves.Count < MaxPendingLeaves;

        public PendingLeave? Running => _leaves is { Count: > 0 } ? _leaves[^1] : null;

        public TTaint? Caught(int region) => _caught?.GetValueOrDefault(region);

        public void Catch(int region, TTaint? exception)
        {
            if (exception is null) _caught?.Remove(region);
            else (_caught ??= [])[region] = exception;
        }

        public void Enter(PendingLeave leave)
        {
            // One finally block runs once at a time; only a malformed table asks for it again.
            _leaves ??= [];
            _leaves.RemoveAll(other => other.Region == leave.Region);
            _leaves.Add(leave);
        }

        public void Finish() => _leaves?.RemoveAt(_leaves.Count - 1);

        /// <summary>The finally blocks a path is in the middle of leaving through, empty for none.</summary>
        public string LeaveKey => _leaves is { Count: > 0 }
            ? string.Join(',', _leaves.Select(leave => $"{leave.Region}:{leave.Position}:{leave.Target}"))
            : string.Empty;

        /// <summary>Joins what another path caught; whether that added anything.</summary>
        public bool Join(IlRegionState<TTaint> other, Func<TTaint?, TTaint?, TTaint?> join)
        {
            var grown = false;
            foreach (var (region, exception) in other._caught ?? [])
            {
                var held = Caught(region);
                var union = join(held, exception);
                if (!ReferenceEquals(union, held))
                {
                    Catch(region, union);
                    grown = true;
                }
            }

            return grown;
        }

        /// <summary>Drops what belongs to handlers that <paramref name="offset" /> is outside of.</summary>
        public void Prune(int offset, IlExceptionRegions regions)
        {
            // Asked after every transition; the helper keeps the common case free of the closures below.
            if (_caught is { Count: > 0 } || _leaves is { Count: > 0 }) RemoveOutside(offset, regions);
        }

        private void RemoveOutside(int offset, IlExceptionRegions regions)
        {
            if (_caught is { Count: > 0 })
            {
                foreach (var region in _caught.Keys.Where(region => !regions.IsHandling(region, offset)).ToList())
                {
                    _caught.Remove(region);
                }
            }

            _leaves?.RemoveAll(leave => !regions.IsInHandler(leave.Region, offset));
        }

        public IlRegionState<TTaint> Clone() => new()
        {
            _caught = _caught is { Count: > 0 } ? new Dictionary<int, TTaint>(_caught) : null,
            _leaves = _leaves is { Count: > 0 } ? [.. _leaves] : null
        };

        /// <summary>The part of a state's visit signature, empty for a path that remembers nothing.</summary>
        public string Signature(Func<TTaint?, string> taintSignature)
        {
            if (_caught is not { Count: > 0 } && _leaves is not { Count: > 0 })
            {
                return string.Empty;
            }

            var builder = new StringBuilder(";R=");
            foreach (var (region, taint) in _caught?.OrderBy(pair => pair.Key) ?? Enumerable.Empty<KeyValuePair<int, TTaint>>())
            {
                builder.Append(region).Append(':').Append(taintSignature(taint)).Append(',');
            }

            foreach (var leave in _leaves ?? [])
            {
                builder.Append('>').Append(leave.Region).Append(':').Append(leave.Target);
            }

            return builder.ToString();
        }
    }

    /// <summary>The questions both interpreters ask of a body's exception table. A lower index is an inner region (ECMA-335 I.12.4.2.5).</summary>
    private sealed class IlExceptionRegions(IReadOnlyList<ExceptionRegion> regions)
    {
        public int Count => regions.Count;

        public ExceptionRegion this[int region] => regions[region];

        private static bool Within(int offset, int start, int length) => offset >= start && offset - start < length;

        public bool IsInTry(int region, int offset) => Within(offset, regions[region].TryOffset, regions[region].TryLength);

        public bool IsInHandler(int region, int offset) => Within(offset, regions[region].HandlerOffset, regions[region].HandlerLength);

        /// <summary>Whether <paramref name="offset" /> is in the handler or, for a filtered catch, in the filter before it.</summary>
        public bool IsHandling(int region, int offset) =>
            IsInHandler(region, offset) || regions[region].Kind == ExceptionRegionKind.Filter && IsInFilter(region, offset);

        private bool IsInFilter(int region, int offset) => offset >= regions[region].FilterOffset && offset < regions[region].HandlerOffset;

        public bool Covers(int offset)
        {
            for (var region = 0; region < regions.Count; region++)
            {
                if (IsInTry(region, offset)) return true;
            }

            return false;
        }

        /// <summary>The finally blocks a jump from <paramref name="from" /> to <paramref name="to" /> exits, innermost first.</summary>
        public IEnumerable<int> ExitedFinallys(int from, int to) =>
            Enumerable.Range(0, regions.Count)
                .Where(region => regions[region].Kind == ExceptionRegionKind.Finally && IsInTry(region, from) && !IsInTry(region, to))
                .OrderBy(region => regions[region].TryLength);

        /// <summary>The finally or fault region whose handler holds <paramref name="offset" /> most closely, or -1.</summary>
        public int EnclosingFinally(int offset) => Innermost(region =>
            regions[region].Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault && IsInHandler(region, offset), region => regions[region].HandlerOffset);

        /// <summary>The catch handler, filtered or not, that holds <paramref name="offset" /> most closely, or -1.</summary>
        public int EnclosingCatch(int offset) => Innermost(region =>
            regions[region].Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter && IsInHandler(region, offset), region => regions[region].HandlerOffset);

        /// <summary>The filtered catch whose filter the <c>endfilter</c> at <paramref name="offset" /> ends, or -1.</summary>
        public int FilterEndedAt(int offset) => Innermost(region =>
            regions[region].Kind == ExceptionRegionKind.Filter && IsInFilter(region, offset), region => regions[region].FilterOffset);

        private int Innermost(Func<int, bool> holds, Func<int, int> start)
        {
            var found = -1;
            for (var region = 0; region < regions.Count; region++)
            {
                if (holds(region) && (found < 0 || start(region) > start(found))) found = region;
            }

            return found;
        }
    }

    /// <summary>One method body's control flow, shared by the states of one interpreter.</summary>
    private sealed class IlControlFlow<TState, TTaint>(IReadOnlyList<AssemblyInstruction> instructions, IReadOnlyDictionary<int, int> instructionIndexByOffset, IReadOnlyList<ExceptionRegion> exceptionRegions)
        where TState : IFlowState<TState, TTaint>
        where TTaint : class
    {
        private enum Kind { Jump, Handler, FilterDone, Leave, FinallyDone }

        private readonly record struct Transition(int Index, Kind Kind, int Region = -1, PendingLeave Pending = default);

        private readonly IlExceptionRegions _regions = new(exceptionRegions);
        private Dictionary<int, int[]>? _finallysByLeave;
        private HashSet<int>? _readAgain;

        /// <summary>Whether a handler covers the instruction at <paramref name="index" />.</summary>
        public bool Covers(int index) => _regions.Covers(instructions[index].Offset);

        /// <summary>The exception object a <c>rethrow</c> at <paramref name="index" /> raises again.</summary>
        public TTaint? Rethrown(int index, TState state) =>
            _regions.EnclosingCatch(instructions[index].Offset) is var region and >= 0 ? state.Regions.Caught(region) : null;

        /// <summary>
        ///     Queues the successors of the instruction at <paramref name="index" />, handlers
        ///     first. <paramref name="state" /> is the state after the instruction; the last
        ///     successor takes it over and the others get copies.
        ///     <paramref name="exception" /> is what the instruction may hand to a handler, and
        ///     <paramref name="refine" /> adjusts the state of each successor that is no handler.
        /// </summary>
        public void Enqueue(int index, TState state, IlWorklist<TState, TTaint> worklist, TTaint? exception = null,
            Action<int, TState>? refine = null)
        {
            Transition? pending = null;
            foreach (var transition in Transitions(index, state))
            {
                if (pending is { } previous) Follow(previous, state.Clone(), worklist, exception, refine);
                pending = transition;
            }

            if (pending is { } last) Follow(last, state, worklist, exception, refine);
        }

        /// <summary>Queues the handlers alone, each with a copy of <paramref name="state" />.</summary>
        public void Raise(int index, TState state, IlWorklist<TState, TTaint> worklist, TTaint? exception)
        {
            foreach (var transition in Handlers(instructions[index].Offset))
            {
                Follow(transition, state.Clone(), worklist, exception, null);
            }
        }

        private IEnumerable<Transition> Handlers(int offset)
        {
            for (var region = 0; region < _regions.Count; region++)
            {
                if (!_regions.IsInTry(region, offset))
                {
                    continue;
                }

                if (_regions[region].Kind == ExceptionRegionKind.Filter && instructionIndexByOffset.TryGetValue(_regions[region].FilterOffset, out var filterIndex))
                {
                    yield return new Transition(filterIndex, Kind.Handler, region);
                }
                else if (instructionIndexByOffset.TryGetValue(_regions[region].HandlerOffset, out var handlerIndex))
                {
                    yield return new Transition(handlerIndex, Kind.Handler, region);
                }
            }
        }

        private IEnumerable<Transition> Transitions(int index, TState state)
        {
            var instruction = instructions[index];
            foreach (var handler in Handlers(instruction.Offset))
            {
                yield return handler;
            }

            if (instruction.OpCode == OpCodes.Endfilter)
            {
                var region = _regions.FilterEndedAt(instruction.Offset);
                if (region >= 0 && instructionIndexByOffset.TryGetValue(_regions[region].HandlerOffset, out var handlerIndex))
                {
                    yield return new Transition(handlerIndex, Kind.FilterDone, region);
                }
            }
            else if (instruction.OpCode == OpCodes.Endfinally)
            {
                // A finally block an exception entered ends the path: no leave is pending for it.
                if (state.Regions.Running is { } running && running.Region == _regions.EnclosingFinally(instruction.Offset))
                {
                    var next = running.Position + 1;
                    yield return new Transition(next < running.Finallys.Length ? HandlerIndex(running.Finallys[next]) : running.Target,
                        Kind.FinallyDone, Pending: running with { Position = next });
                }
            }
            else if (instruction.OpCode == OpCodes.Leave || instruction.OpCode == OpCodes.Leave_S)
            {
                if (TryGetBranchTargetIndex(instruction, instructionIndexByOffset, out var target))
                {
                    var finallys = state.Regions.CanLeave ? FinallysOf(index, target) : [];
                    yield return finallys.Length > 0
                        ? new Transition(HandlerIndex(finallys[0]), Kind.Leave, Pending: new PendingLeave(finallys, 0, target))
                        : new Transition(target, Kind.Leave);
                }
            }
            else
            {
                foreach (var successor in NormalSuccessors(index, instructions, instructionIndexByOffset))
                {
                    yield return new Transition(successor, Kind.Jump);
                }
            }
        }

        /// <summary>Only asked for regions <see cref="FinallysOf" /> kept, whose handler starts an instruction.</summary>
        private int HandlerIndex(int region) => instructionIndexByOffset[_regions[region].HandlerOffset];

        private int[] FinallysOf(int leaveIndex, int targetIndex)
        {
            _finallysByLeave ??= [];
            if (!_finallysByLeave.TryGetValue(leaveIndex, out var finallys))
            {
                finallys = _regions.ExitedFinallys(instructions[leaveIndex].Offset, instructions[targetIndex].Offset)
                    .Where(region => instructionIndexByOffset.ContainsKey(_regions[region].HandlerOffset))
                    .ToArray();
                _finallysByLeave[leaveIndex] = finallys;
            }

            return finallys;
        }

        /// <summary>
        ///     Whether a handler's exception object is read after other instructions: by the
        ///     <c>endfilter</c> before the handler or by a <c>rethrow</c> in it. Only those are
        ///     remembered, so an ordinary catch adds nothing to the states it is compared by.
        /// </summary>
        private bool IsReadAgain(int region)
        {
            _readAgain ??= instructions.Where(instruction => instruction.OpCode == OpCodes.Rethrow)
                .Select(instruction => _regions.EnclosingCatch(instruction.Offset))
                .ToHashSet();
            return _regions[region].Kind == ExceptionRegionKind.Filter || _readAgain.Contains(region);
        }

        private void Follow(Transition transition, TState state, IlWorklist<TState, TTaint> worklist,
            TTaint? exception, Action<int, TState>? refine)
        {
            switch (transition.Kind)
            {
                case Kind.Handler:
                    state.ClearStack();
                    if (_regions[transition.Region].Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter)
                    {
                        state.Push(exception);
                        if (IsReadAgain(transition.Region)) state.Regions.Catch(transition.Region, exception);
                    }

                    break;
                case Kind.FilterDone:
                    state.ClearStack();
                    state.Push(state.Regions.Caught(transition.Region));
                    break;
                case Kind.Leave:
                    state.ClearStack();
                    if (transition.Pending.Finallys is not null) state.Regions.Enter(transition.Pending);
                    break;
                case Kind.FinallyDone:
                    state.ClearStack();
                    state.Regions.Finish();
                    if (transition.Pending.Position < transition.Pending.Finallys.Length) state.Regions.Enter(transition.Pending);
                    break;
            }

            if (transition.Index >= 0 && transition.Index < instructions.Count)
            {
                state.Regions.Prune(instructions[transition.Index].Offset, _regions);
            }

            if (transition.Kind == Kind.Jump) refine?.Invoke(transition.Index, state);
            worklist.Enqueue((transition.Index, state));
        }
    }

    /// <summary>Where an instruction continues when nothing is thrown and no handler is involved.</summary>
    private static IEnumerable<int> NormalSuccessors(int instructionIndex, IReadOnlyList<AssemblyInstruction> instructions, IReadOnlyDictionary<int, int> instructionIndexByOffset)
    {
        var instruction = instructions[instructionIndex];
        if (instruction.OpCode.FlowControl is FlowControl.Return or FlowControl.Throw)
        {
            yield break;
        }

        if (instruction.OpCode.FlowControl == FlowControl.Branch)
        {
            if (TryGetBranchTargetIndex(instruction, instructionIndexByOffset, out var target)) yield return target;
            yield break;
        }

        if (instruction.OpCode.FlowControl == FlowControl.Cond_Branch)
        {
            if (instruction.OpCode == OpCodes.Switch && instruction.Operand is int[] switchTargets)
            {
                foreach (var target in switchTargets)
                {
                    if (instructionIndexByOffset.TryGetValue(instruction.NextOffset + target, out var switchIndex)) yield return switchIndex;
                }
            }
            else if (TryGetBranchTargetIndex(instruction, instructionIndexByOffset, out var target))
            {
                yield return target;
            }
        }

        if (instructionIndex + 1 < instructions.Count)
        {
            yield return instructionIndex + 1;
        }
    }

    /// <summary>
    ///     The taints a call may put into an exception it raises: those of its arguments and its
    ///     receiver, except the old value of an <c>out</c> argument, which the callee does not read.
    /// </summary>
    private static IEnumerable<TTaint> HandedOperands<TTaint>(MetadataReader reader, AssemblyInstruction instruction,
        List<TTaint?> stack, Func<TTaint?, TTaint?> resolve, AssemblyDataFlowContext context, OperandOrigins origins,
        int instructionIndex) where TTaint : class
    {
        var usesOwnProvider = UsesOwnFormatProvider(reader, instruction, context, origins, instructionIndex);
        var count = Math.Min(OperandsHandedToHandlers(reader, instruction, context, usesOwnProvider), stack.Count);
        for (var depth = count; depth > 0; depth--)
        {
            if (resolve(stack[^depth]) is { } taint && !IsOutArgument(reader, instruction, depth, context)
                && (usesOwnProvider
                    || !IsOnlyWrittenOut(reader, instruction, depth, context, origins, instructionIndex)))
            {
                yield return taint;
            }
        }
    }

    /// <summary>
    ///     Whether the operand <paramref name="depth" /> places below the top of the stack is passed to an
    ///     <c>out</c> parameter.
    /// </summary>
    private static bool IsOutArgument(MetadataReader reader, AssemblyInstruction instruction, int depth,
        AssemblyDataFlowContext context) =>
        instruction.OpCode != OpCodes.Calli && instruction.Operand is int token &&
        ResolveMember(reader, token) is { } member &&
        depth <= member.ParameterCount && context.IsOutParameter(reader, token, member, member.ParameterCount - depth);

    /// <summary>
    ///     Whether <see cref="OnlyWritesOut" /> holds for the operand <paramref name="depth" /> places
    ///     below the top of the stack, judged by every instruction that may have pushed it.
    /// </summary>
    private static bool IsOnlyWrittenOut(MetadataReader reader, AssemblyInstruction instruction, int depth,
        AssemblyDataFlowContext context, OperandOrigins origins, int instructionIndex)
    {
        if (instruction.Operand is not int token ||
            context.CalledMemberOf(reader, token, instruction.Constrained) is not { } called)
        {
            return false;
        }

        var parameter = called.Parameters.Count - depth;
        return WritesObjectsOut(called, parameter) &&
            origins.PushesPlainValue(instructionIndex, depth - 1,
                box => OnlyWritesOut(called, parameter, context.BoxedTypeOf(reader, box)));
    }

    /// <summary>
    ///     How many values on top of the stack the instruction may put into an exception it raises:
    ///     a call's arguments and receiver, and nothing for any other instruction, for a getter
    ///     without parameters that throws nothing stored, for an implicit conversion, or for a
    ///     member that raises no exception carrying its operands (<see cref="NeverRaisesItsOperands" />)
    ///     and uses no format provider of the program's own.
    /// </summary>
    private static int OperandsHandedToHandlers(MetadataReader reader, AssemblyInstruction instruction,
        AssemblyDataFlowContext context, bool usesOwnProvider)
    {
        if (instruction.OpCode == OpCodes.Calli)
        {
            return GetStackEffect(reader, instruction).Pop;
        }

        if (!IsCall(instruction.OpCode) ||
            instruction.Operand is not int token || ResolveMember(reader, token) is not { } member ||
            member.Name == "op_Implicit" || member.ParameterCount == 0 && member.Name.StartsWith("get_", StringComparison.Ordinal) && !RethrowsStoredException(member.ContainingType, member.Name))
        {
            return 0;
        }

        var called = context.CalledMemberOf(reader, token, instruction.Constrained);
        if (!usesOwnProvider && called is not null && NeverRaisesItsOperands(called))
        {
            return 0;
        }

        // The handler of an interpolated string holds the text of the parts before this one.
        var handsReceiver = member.HasThis && instruction.OpCode != OpCodes.Newobj &&
            !(called is not null && FrameworkInterpolationHandlers.Contains(called.Type.Name));
        return member.ParameterCount + (handsReceiver ? 1 : 0);
    }
}
