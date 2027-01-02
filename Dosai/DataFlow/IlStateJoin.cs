using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace Depscan.DataFlow;

// The worklist of the two IL interpreters. It hands out a state for each path until the method's
// state budget is used up. It then starts the method again and keeps a few states for each join
// point, an instruction that paths can meet at. Paths whose references, objects and delegates
// agree are joined into one state, the union of what they bring, queued again only when that
// grew. Paths that disagree stay apart, up to a number of states for each point. Beyond it they
// are joined too: the slot then refers to no known place, so a write through it changes nothing
// and a call through it is not followed, which the run reports. The run is also bounded by the
// work it does, so it ends on any IL and may then be incomplete, which it reports too.
public static partial class DataFlowAnalyzer
{
    /// <summary>The states a join point keeps apart before it joins states that disagree.</summary>
    private const int MaxStatesPerJoinPoint = 8;

    /// <summary>
    ///     The work a joined run may do, counted as the slots of each state it processes. Inspected
    ///     IL is untrusted, so the run is bounded.
    /// </summary>
    private const long MaxJoinedWork = 20_000_000;

    /// <summary>Where paths can meet: the targets of branches and the starts of handlers and filters.</summary>
    private static HashSet<int> IlJoinPoints(IReadOnlyList<AssemblyInstruction> instructions,
        IReadOnlyDictionary<int, int> instructionIndexByOffset, IReadOnlyList<ExceptionRegion> regions)
    {
        var offsets = regions.Select(region => region.HandlerOffset)
            .Concat(regions.Where(region => region.Kind == ExceptionRegionKind.Filter)
                .Select(region => region.FilterOffset));
        var points = offsets.Select(offset => instructionIndexByOffset.GetValueOrDefault(offset, -1)).ToHashSet();
        foreach (var instruction in instructions)
        {
            if (instruction.OpCode == OpCodes.Switch && instruction.Operand is int[] targets)
            {
                points.UnionWith(targets.Select(target =>
                    instructionIndexByOffset.GetValueOrDefault(instruction.NextOffset + target, -1)));
            }
            else if (TryGetBranchTargetIndex(instruction, instructionIndexByOffset, out var target))
            {
                points.Add(target);
            }
        }

        return points;
    }

    private sealed class IlWorklist<TState, TTaint>(Func<HashSet<int>> joinPoints, Action<int> spend)
        where TState : IFlowState<TState, TTaint>
        where TTaint : class
    {
        private sealed class Joined(int index, TState state)
        {
            public int Index { get; } = index;
            public TState State { get; } = state;
            public bool IsQueued { get; set; }
        }

        private readonly Queue<(int Index, TState State)> _paths = new();
        private readonly Queue<Joined> _grown = new();
        private Dictionary<(int Index, string Leaves), List<Joined>>? _joined;
        private HashSet<int> _points = [];
        private long _work;

        /// <summary>Whether the method is being finished with joined states.</summary>
        public bool IsJoining => _joined is not null;

        /// <summary>Whether the joined run reached its bound, which leaves the method cut short.</summary>
        public bool IsCutShort => _work >= MaxJoinedWork && (_paths.Count > 0 || _grown.Count > 0);

        /// <summary>Whether states that refer to different places were joined into one.</summary>
        public bool LostPlaces { get; private set; }

        /// <summary>Drops the paths and starts again from <paramref name="entry" />, joining states.</summary>
        public void JoinFrom(TState entry)
        {
            _paths.Clear();
            _joined = [];
            _points = joinPoints();
            _points.Add(0);
            Enqueue((0, entry));
        }

        public void Enqueue((int Index, TState State) item)
        {
            if (_joined is null || !_points.Contains(item.Index))
            {
                _paths.Enqueue(item);
                return;
            }

            // Two paths with different leaves pending go on to different places, so they stay apart.
            var key = (item.Index, item.State.Regions.LeaveKey);
            if (!_joined.TryGetValue(key, out var states))
            {
                _joined[key] = states = [];
            }

            var held = Agreeing(states, item.State);
            if (held is null && states.Count < MaxStatesPerJoinPoint)
            {
                states.Add(held = new Joined(item.Index, item.State));
            }
            else
            {
                LostPlaces |= held is null;
                held ??= states[^1];
                if (!held.State.Join(item.State))
                {
                    return;
                }
            }

            if (!held.IsQueued)
            {
                held.IsQueued = true;
                _grown.Enqueue(held);
            }
        }

        private static Joined? Agreeing(List<Joined> states, TState state)
        {
            foreach (var held in states)
            {
                if (held.State.Agrees(state))
                {
                    return held;
                }
            }

            return null;
        }

        public bool TryDequeue(out int index, out TState state)
        {
            (index, state) = (0, default!);
            if (_work >= MaxJoinedWork)
            {
                return false;
            }

            if (_paths.TryDequeue(out var path))
            {
                (index, state) = path;
            }
            else if (_grown.TryDequeue(out var held))
            {
                held.IsQueued = false;
                (index, state) = (held.Index, held.State.Clone());
            }
            else
            {
                return false;
            }

            var work = 1 + state.SlotCount;
            spend(work);
            _work += _joined is null ? 0 : work;
            return true;
        }
    }

    /// <summary>
    ///     The union of two body values: <paramref name="held" /> itself when it already covers
    ///     <paramref name="other" />. An address marker is not a taint and stays as it is.
    /// </summary>
    private static AssemblyTaint? JoinTaint(AssemblyTaint? held, AssemblyTaint? other)
    {
        if (other is null || ReferenceEquals(held, other) || held is { IsAddress: true })
        {
            return held;
        }

        if (held is null || other.IsAddress)
        {
            return other;
        }

        return held.Covers(other) ? held : CombineAssemblyTaints([held, other]);
    }

    /// <summary>The union of two summary values.</summary>
    private static AssemblySummaryTaint? JoinTaint(AssemblySummaryTaint? held, AssemblySummaryTaint? other)
    {
        if (other is null || ReferenceEquals(held, other))
        {
            return held;
        }

        if (held is null || held.IsEmpty && !other.IsEmpty)
        {
            return other;
        }

        return Covers(held, other) ? held : CombineSummaryTaints([held, other]);
    }

    private static bool Covers(AssemblySummaryTaint held, AssemblySummaryTaint other)
    {
        foreach (var index in other.ParameterIndexes)
        {
            if (!held.ParameterIndexes.Contains(index)) return false;
        }

        foreach (var field in other.Fields ?? [])
        {
            if (!HoldsField(held, field.Key)) return false;
        }

        foreach (var source in other.Sources ?? [])
        {
            if (held.Sources?.Contains(source) != true) return false;
        }

        return true;
    }

    private static bool HoldsField(AssemblySummaryTaint taint, string key)
    {
        foreach (var field in taint.Fields ?? [])
        {
            if (field.Key == key) return true;
        }

        return false;
    }

    /// <summary>The slot an address marker names; a reference held as an origin is no marker.</summary>
    private static ByRefSlot? AddressOf<TTaint>(TTaint? taint) where TTaint : class =>
        taint is AssemblyTaint { IsAddress: true } marker ? TargetOf(marker, null) : null;

    /// <summary>
    ///     Whether two values refer to different places, so that a write through one of them must
    ///     not be taken for a write through the other. A path without an object agrees with one
    ///     that has one, and the slot then holds that object.
    /// </summary>
    private static bool Differ<TTaint>(TTaint? held, int? heldOrigin, TTaint? other, int? otherOrigin)
        where TTaint : class =>
        AddressOf(held) != AddressOf(other) || heldOrigin != otherOrigin &&
        !(heldOrigin is null && otherOrigin >= 0 || otherOrigin is null && heldOrigin >= 0);

    /// <summary>Joins one value and the place it refers to; whether either changed.</summary>
    private static bool JoinValue<TTaint>(ref TTaint? held, ref int? heldOrigin, TTaint? other, int? otherOrigin,
        Func<TTaint?, TTaint?, TTaint?> join) where TTaint : class
    {
        var differ = Differ(held, heldOrigin, other, otherOrigin);
        var union = differ
            ? join(AddressOf(held) is null ? held : null, AddressOf(other) is null ? other : null)
            : join(held, other);
        var origin = differ ? ByRefSlot.Conflicting : heldOrigin ?? otherOrigin;
        var changed = !ReferenceEquals(union, held) || origin != heldOrigin;
        (held, heldOrigin) = (union, origin);
        return changed;
    }

    /// <summary>
    ///     Joins two evaluation stacks from the bottom. Valid IL brings stacks of one depth to an
    ///     instruction. Broken IL may not, and the depth that arrived first is kept, since a loop
    ///     that pushes on every pass would otherwise grow the stack without end.
    /// </summary>
    private static bool JoinStack<TTaint>(List<TTaint?> stack, List<int?> origins, List<TTaint?> other,
        List<int?> otherOrigins, Func<TTaint?, TTaint?, TTaint?> join) where TTaint : class
    {
        var grown = false;
        for (var index = 0; index < Math.Min(stack.Count, other.Count); index++)
        {
            var (value, origin) = (stack[index], origins[index]);
            if (JoinValue(ref value, ref origin, other[index], otherOrigins[index], join))
            {
                (stack[index], origins[index]) = (value, origin);
                grown = true;
            }
        }

        return grown;
    }

    private static bool StacksAgree<TTaint>(List<TTaint?> stack, List<int?> origins, List<TTaint?> other,
        List<int?> otherOrigins) where TTaint : class
    {
        for (var index = 0; index < Math.Min(stack.Count, other.Count); index++)
        {
            if (Differ(stack[index], origins[index], other[index], otherOrigins[index])) return false;
        }

        return true;
    }

    /// <summary>The locals or the arguments of a state, and the places their values refer to.</summary>
    private readonly record struct Slots<TTaint>(Dictionary<int, TTaint?> Values, Dictionary<int, int> Origins)
        where TTaint : class
    {
        public bool Holds(int slot) => Values.ContainsKey(slot) || Origins.ContainsKey(slot);

        public int? OriginOf(int slot) => Origins.TryGetValue(slot, out var origin) ? origin : null;
    }

    private static bool SlotsAgree<TTaint>(Slots<TTaint> held, Slots<TTaint> other) where TTaint : class
    {
        foreach (var (slot, value) in other.Values)
        {
            if (held.Holds(slot) && Differ(held.Values.GetValueOrDefault(slot), held.OriginOf(slot), value,
                    other.OriginOf(slot))) return false;
        }

        foreach (var (slot, origin) in other.Origins)
        {
            if (!other.Values.ContainsKey(slot) && held.Holds(slot) &&
                Differ(held.Values.GetValueOrDefault(slot), held.OriginOf(slot), null, origin)) return false;
        }

        return true;
    }

    /// <summary>Joins two sets of slots. A slot one side lacks holds no value there.</summary>
    private static bool JoinSlots<TTaint>(Slots<TTaint> held, Slots<TTaint> other,
        Func<TTaint?, TTaint?, TTaint?> join) where TTaint : class
    {
        var grown = false;
        foreach (var (slot, value) in other.Values)
        {
            grown |= JoinSlot(held, slot, value, other.OriginOf(slot), join);
        }

        foreach (var (slot, origin) in other.Origins)
        {
            if (!other.Values.ContainsKey(slot)) grown |= JoinSlot(held, slot, null, origin, join);
        }

        return grown;
    }

    private static bool JoinSlot<TTaint>(Slots<TTaint> held, int slot, TTaint? other, int? otherOrigin,
        Func<TTaint?, TTaint?, TTaint?> join) where TTaint : class
    {
        var value = held.Values.GetValueOrDefault(slot);
        var origin = held.OriginOf(slot);
        if (!held.Holds(slot))
        {
            if (other is null && otherOrigin is null) return false;
            (value, origin) = (other, otherOrigin);
        }
        else if (!JoinValue(ref value, ref origin, other, otherOrigin, join))
        {
            return false;
        }

        held.Values[slot] = value;
        if (origin is { } place) held.Origins[slot] = place;
        return true;
    }

    private sealed partial class AssemblyMethodState
    {
        public int SlotCount => Stack.Count + Locals.Count + Arguments.Count + Fields.Count + InstanceFields.Count;

        private Slots<AssemblyTaint> LocalSlots => new(Locals, LocalOrigins);

        private Slots<AssemblyTaint> ArgumentSlots => new(Arguments, ArgumentOrigins);

        public bool Agrees(AssemblyMethodState other) =>
            StacksAgree(Stack, Origins, other.Stack, other.Origins) && SlotsAgree(LocalSlots, other.LocalSlots) &&
            SlotsAgree(ArgumentSlots, other.ArgumentSlots);

        public bool Join(AssemblyMethodState other)
        {
            var grown = JoinStack(Stack, Origins, other.Stack, other.Origins, JoinTaint);
            grown |= JoinSlots(LocalSlots, other.LocalSlots, JoinTaint);
            grown |= JoinSlots(ArgumentSlots, other.ArgumentSlots, JoinTaint);
            grown |= Regions.Join(other.Regions, JoinTaint);
            return grown | JoinObjects(other);
        }

        /// <summary>
        ///     Joins the fields, members and delegates of another state. A field that one side never
        ///     wrote reads what is stored for the program there, so a clean value written on the
        ///     other side only is dropped.
        /// </summary>
        private bool JoinObjects(AssemblyMethodState other)
        {
            var grown = DropCleanOnOneSide(Fields, other.Fields, static held => held is null) |
                        DropCleanOnOneSide(InstanceFields, other.InstanceFields, static held => held.Taint is null);
            foreach (var (field, value) in other.Fields)
            {
                var mine = Fields.TryGetValue(field, out var held);
                if (!mine && value is null) continue;
                var union = JoinTaint(held, value);
                if (mine && ReferenceEquals(union, held)) continue;
                Fields[field] = union;
                grown = true;
            }

            foreach (var (member, (value, key)) in other.InstanceFields)
            {
                var mine = InstanceFields.TryGetValue(member, out var held);
                if (!mine && value is null) continue;
                var union = JoinTaint(held.Taint, value);
                if (mine && ReferenceEquals(union, held.Taint)) continue;
                InstanceFields[member] = (union, key);
                grown = true;
            }

            foreach (var (site, target) in other.DelegateTargets)
            {
                grown |= DelegateTargets.TryAdd(site, target);
            }

            var hiding = HidingFields.Count;
            HidingFields.UnionWith(other.HidingFields);
            return grown | HidingFields.Count > hiding;
        }

        private static bool DropCleanOnOneSide<TKey, TValue>(Dictionary<TKey, TValue> held,
            Dictionary<TKey, TValue> other, Func<TValue, bool> isClean) where TKey : notnull
        {
            var dropped = false;
            // A dictionary may be changed by Remove while it is enumerated.
            foreach (var (key, value) in held)
            {
                if (isClean(value) && !other.ContainsKey(key)) dropped |= held.Remove(key);
            }

            return dropped;
        }
    }

    private sealed partial class AssemblySummaryState
    {
        public int SlotCount => Stack.Count + Locals.Count + Arguments.Count + StoredFields.Count;

        private Slots<AssemblySummaryTaint> LocalSlots => new(Locals, LocalOrigins);

        private Slots<AssemblySummaryTaint> ArgumentSlots => new(Arguments, ArgumentOrigins);

        public bool Agrees(AssemblySummaryState other) =>
            StacksAgree(Stack, Origins, other.Stack, other.Origins) && SlotsAgree(LocalSlots, other.LocalSlots) &&
            SlotsAgree(ArgumentSlots, other.ArgumentSlots);

        public bool Join(AssemblySummaryState other)
        {
            // One array taint held in several places stays one object, so a later store reaches all.
            Dictionary<(AssemblySummaryTaint?, AssemblySummaryTaint?), AssemblySummaryTaint?>? unions = null;
            AssemblySummaryTaint? Union(AssemblySummaryTaint? left, AssemblySummaryTaint? right)
            {
                if (unions is not null && unions.TryGetValue((left, right), out var known)) return known;
                var union = JoinTaint(left, right);
                if (!ReferenceEquals(union, left) && !ReferenceEquals(union, right))
                {
                    (unions ??= [])[(left, right)] = union;
                }

                return union;
            }

            var grown = JoinStack(Stack, Origins, other.Stack, other.Origins, Union);
            grown |= JoinSlots(LocalSlots, other.LocalSlots, Union);
            grown |= JoinSlots(ArgumentSlots, other.ArgumentSlots, Union);
            grown |= Regions.Join(other.Regions, Union);
            grown |= JoinSlots(new Slots<AssemblySummaryTaint>(StoredFields, []),
                new Slots<AssemblySummaryTaint>(other.StoredFields, []), Union);
            var sites = DelegateCtorSites.Count;
            DelegateCtorSites.UnionWith(other.DelegateCtorSites);
            return grown | DelegateCtorSites.Count > sites;
        }
    }
}
