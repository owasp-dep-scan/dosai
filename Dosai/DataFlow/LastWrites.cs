namespace Depscan.DataFlow;

/// <summary>
///     The keys that were written, each at its last write. A method can write the same keys again and again, so the
///     writes that a later one makes useless are dropped now and then.
/// </summary>
internal sealed class LastWrites
{
    private const int SmallestRoom = 1_000;

    private readonly List<(string Key, int Number)> _writes = [];
    private readonly Dictionary<string, int> _last = new(StringComparer.Ordinal);

    /// <summary>How many writes there were, the dropped ones included.</summary>
    public int Count { get; private set; }

    public int KeptCount => _writes.Count;

    public void Add(string key)
    {
        _last[key] = ++Count;
        _writes.Add((key, Count));
        if (_writes.Count > 2 * _last.Count + SmallestRoom)
        {
            _writes.RemoveAll(write => !IsLast(write));
        }
    }

    /// <summary>The keys written since there were that many writes, in the order of their last one.</summary>
    public List<string> KeysSince(int count)
    {
        var first = _writes.Count;
        while (first > 0 && _writes[first - 1].Number > count)
        {
            first--;
        }

        return [.. _writes.Skip(first).Where(IsLast).Select(write => write.Key)];
    }

    private bool IsLast((string Key, int Number) write) => _last[write.Key] == write.Number;
}
