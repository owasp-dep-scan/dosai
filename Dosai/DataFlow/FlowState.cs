namespace Depscan.DataFlow;

// What the variables and members of a method hold while the source pass walks it, path by path.
public static partial class DataFlowAnalyzer
{
    /// <summary>
    ///     What is known of one variable or member: the taint it holds, that it holds none although the object it
    ///     belongs to does, or nothing.
    /// </summary>
    private readonly record struct HeldValue(TaintTrace? Taint, bool IsClean)
    {
        public static readonly HeldValue Clean = new(null, IsClean: true);

        public bool IsSameAs(HeldValue other) => ReferenceEquals(Taint, other.Taint) && IsClean == other.IsClean;
    }

    /// <summary>What a way through the code changed since a <see cref="FlowFork" />, and whether it goes on.</summary>
    private sealed record FlowPath(
        Dictionary<string, (HeldValue Before, HeldValue After)> Changes, bool IsReachable)
    {
        public static FlowPath Unchanged(bool isReachable) => new([], isReachable);

        /// <summary>What a key holds at the end, given that the other path from the same fork changed it.</summary>
        public HeldValue Of(string key, FlowPath other) =>
            Changes.TryGetValue(key, out var change) ? change.After : other.Changes[key].Before;
    }

    /// <summary>A point in a walk that it can return to.</summary>
    private readonly record struct FlowFork(int Position, bool IsReachable, int Touched);

    /// <summary>What jumps bring to one place, joined as they come.</summary>
    private sealed class Arrivals(FlowFork from)
    {
        public FlowFork From { get; } = from;
        public FlowPath Path { get; private set; } = FlowPath.Unchanged(isReachable: false);

        /// <summary>How many of the state's writes the path includes.</summary>
        public int Touched { get; private set; } = from.Touched;

        public void Set(FlowPath path, int touched) =>
            (Path, Touched) = (path with { Changes = new(path.Changes, StringComparer.Ordinal) }, touched);

        /// <summary>
        ///     Joins the present values into the path. Only a key that was written since the last jump can hold
        ///     something that the path does not include, so many jumps to one place do not each copy the log. Of
        ///     those, a key is new to the path only when the way here wrote it: one that a branch wrote, which the
        ///     walk has left, holds what it held at the fork.
        /// </summary>
        public void Add(FlowState state, Func<HeldValue, HeldValue, HeldValue> join)
        {
            if (!state.IsReachable) return;
            if (Path.IsReachable)
            {
                var written = state.BeforeWritesSince(Touched);
                foreach (var key in state.TouchedSince(Touched))
                {
                    if (Path.Changes.TryGetValue(key, out var known))
                    {
                        Path.Changes[key] = (known.Before, join(known.After, state[key]));
                    }
                    else if (written.TryGetValue(key, out var held))
                    {
                        Path.Changes[key] = (held, join(held, state[key]));
                    }
                }
            }
            else
            {
                Path = state.PathSince(From);
            }

            Touched = state.TouchCount;
        }
    }

    /// <summary>The values that variables took inside a try block, any of which a handler may find.</summary>
    private sealed class PassedValues
    {
        private readonly Dictionary<string, (HeldValue Before, List<HeldValue> Taken)> _values =
            new(StringComparer.Ordinal);

        public IEnumerable<(string Key, HeldValue Before, List<HeldValue> Taken)> All =>
            _values.Select(entry => (entry.Key, entry.Value.Before, entry.Value.Taken));

        public void Add(string key, HeldValue before, params ReadOnlySpan<HeldValue> taken)
        {
            if (!_values.TryGetValue(key, out var held))
            {
                _values[key] = held = (before, []);
            }

            foreach (var value in taken)
            {
                if (held.Taken.Count == 0 || !held.Taken[^1].IsSameAs(value)) held.Taken.Add(value);
            }
        }

        public void AddAll(PassedValues other)
        {
            foreach (var (key, before, taken) in other.All) Add(key, before, [.. taken]);
        }
    }

    /// <summary>
    ///     The values at the point a walk has reached. A log of the changes takes the walk back to a fork, so a
    ///     branch costs what it changes and not what the method holds.
    /// </summary>
    private sealed class FlowState
    {
        private readonly Dictionary<string, HeldValue> _values = new(StringComparer.Ordinal);
        private readonly List<(string Key, HeldValue Before, int Number)> _log = [];
        private readonly Stack<PassedValues> _watches = new();

        // Every write and every step back, which the log forgets.
        private readonly LastWrites _touched = new();

        // Every member key (`member@receiver`) that was ever set, by its receiver.
        private readonly Dictionary<string, HashSet<string>> _memberKeysByReceiver = new(StringComparer.Ordinal);

        /// <summary>False behind a jump, until another path comes in.</summary>
        public bool IsReachable { get; set; } = true;

        public HeldValue this[string key] => _values.GetValueOrDefault(key);

        public TaintTrace? TaintOf(string? key) => key is null ? null : this[key].Taint;

        public void Taint(string key, TaintTrace taint) => Assign(key, new HeldValue(taint, IsClean: false));

        public void Clean(string key) => Assign(key, HeldValue.Clean);

        public void Forget(string key) => Assign(key, default);

        public void Restore(string key, HeldValue value) => Assign(key, value);

        /// <summary>
        ///     An assignment of a value without taint. What a validator accepted stays clean: a parameter whose name
        ///     makes it a source would be one again without the mark.
        /// </summary>
        public void Overwrite(string key)
        {
            if (!this[key].IsClean) Forget(key);
        }

        public List<string> CleanMembersOf(string receiver) =>
            _memberKeysByReceiver.GetValueOrDefault(receiver)?.Where(key => this[key].IsClean).ToList() ?? [];

        /// <summary>A receiver that is assigned a new object loses what was known of the old one's members.</summary>
        public void ForgetMembersOf(string receiver)
        {
            if (!_memberKeysByReceiver.TryGetValue(receiver, out var keys)) return;
            foreach (var key in keys) Forget(key);
        }

        private void Assign(string key, HeldValue value)
        {
            if (_watches.TryPeek(out var watch)) watch.Add(key, this[key], value);
            Write(key, value);
            var at = key.IndexOf('@', StringComparison.Ordinal);
            if (at < 0) return;
            var receiver = key[(at + 1)..];
            if (!_memberKeysByReceiver.TryGetValue(receiver, out var keys))
            {
                _memberKeysByReceiver[receiver] = keys = new HashSet<string>(StringComparer.Ordinal);
            }

            keys.Add(key);
        }

        private void Write(string key, HeldValue value)
        {
            var before = this[key];
            if (before.IsSameAs(value)) return;
            Store(key, value);
            _log.Add((key, before, TouchCount));
        }

        public int TouchCount => _touched.Count;

        public List<string> TouchedSince(int count) => _touched.KeysSince(count);

        /// <summary>
        ///     The keys that the way here has written since that many writes, each with what it held before.
        /// </summary>
        public Dictionary<string, HeldValue> BeforeWritesSince(int count)
        {
            var held = new Dictionary<string, HeldValue>(StringComparer.Ordinal);
            for (var index = _log.Count - 1; index >= 0 && _log[index].Number > count; index--)
            {
                held[_log[index].Key] = _log[index].Before;
            }

            return held;
        }

        private void Store(string key, HeldValue value)
        {
            _touched.Add(key);
            if (value.IsSameAs(default))
            {
                _values.Remove(key);
            }
            else
            {
                _values[key] = value;
            }
        }

        public FlowFork Fork() => new(_log.Count, IsReachable, TouchCount);

        /// <summary>What changed since the fork.</summary>
        public FlowPath PathSince(FlowFork fork)
        {
            var changes = new Dictionary<string, (HeldValue Before, HeldValue After)>(StringComparer.Ordinal);
            for (var index = fork.Position; index < _log.Count; index++)
            {
                var (key, before, _) = _log[index];
                changes.TryAdd(key, (before, this[key]));
            }

            return new FlowPath(changes, IsReachable);
        }

        /// <summary>Goes back to the fork and gives what changed since.</summary>
        public FlowPath TakePathSince(FlowFork fork)
        {
            var path = PathSince(fork);
            foreach (var (key, change) in path.Changes) Store(key, change.Before);
            _log.RemoveRange(fork.Position, _log.Count - fork.Position);
            IsReachable = fork.IsReachable;
            return path;
        }

        /// <summary>Goes on from the end of a path that left from here.</summary>
        public void Follow(FlowPath path)
        {
            foreach (var (key, change) in path.Changes) Write(key, change.After);
            IsReachable = path.IsReachable;
        }

        /// <summary>Goes on from the end of a path from an earlier fork, without what the walk changed since.</summary>
        public void Arrive(FlowPath path, FlowFork from)
        {
            foreach (var (key, change) in PathSince(from).Changes)
            {
                if (!path.Changes.ContainsKey(key)) Write(key, change.Before);
            }

            Follow(path);
        }

        /// <summary>Notes every value that is assigned until the matching <see cref="StopWatching" />.</summary>
        public void Watch() => _watches.Push(new PassedValues());

        public PassedValues StopWatching()
        {
            var passed = _watches.Pop();
            if (_watches.TryPeek(out var enclosing)) enclosing.AddAll(passed);
            return passed;
        }
    }
}
