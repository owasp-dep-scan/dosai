namespace Depscan.DataFlow;

/// <summary>
///     The methods of an analysis pass that are to be visited again, by their position in the pass. A visit
///     notes the facts it reads (<see cref="Read" />), and a fact that changes brings its readers back
///     (<see cref="Changed" />). They come back in the order of the pass, sweep after sweep, until nothing they
///     read changes any more or <see cref="RevisitLimit" /> stops them, so the result does not depend on how
///     deep a chain of methods is or in which order they are declared.
/// </summary>
internal sealed class RevisitQueue<TFact>(string pass, long maxWork) where TFact : notnull
{
    private readonly Dictionary<TFact, HashSet<int>> _readers = [];
    private readonly PriorityQueue<int, (int Sweep, int Method)> _waiting = new();
    private readonly HashSet<int> _queued = [];
    private readonly Dictionary<int, RevisitLimit> _limits = [];
    private (int Sweep, int Method) _at = (0, -1);
    private bool _isVisiting;

    public string? Diagnostic => RevisitLimit.Diagnostic(pass, _limits.Values);

    /// <summary>Starts a visit: the facts read until <see cref="End" /> are read by this method.</summary>
    public void Begin(int method)
    {
        LimitOf(method).TryVisit();
        _at = (_at.Sweep, method);
        _isVisiting = true;
    }

    /// <summary>Ends a visit, which counts with the work it took.</summary>
    public void End(long work)
    {
        LimitOf(_at.Method).Spend(work);
        _isVisiting = false;
    }

    /// <summary>Starts a visit to the next waiting method; false when none is waiting.</summary>
    public bool TryBeginNext(out int method)
    {
        while (_waiting.TryDequeue(out method, out var at))
        {
            _queued.Remove(method);
            _at = at;
            if (!LimitOf(method).TryVisit()) continue;
            _isVisiting = true;
            return true;
        }

        return false;
    }

    private RevisitLimit LimitOf(int method)
    {
        if (!_limits.TryGetValue(method, out var limit)) _limits[method] = limit = new RevisitLimit(maxWork);
        return limit;
    }

    /// <summary>Notes that the method being visited depends on a fact. Outside a visit it does nothing.</summary>
    public void Read(TFact fact)
    {
        if (!_isVisiting) return;
        if (!_readers.TryGetValue(fact, out var readers)) _readers[fact] = readers = [];
        readers.Add(_at.Method);
    }

    /// <summary>Queues the readers of a fact.</summary>
    public void Changed(TFact fact)
    {
        foreach (var method in _readers.GetValueOrDefault(fact) ?? [])
        {
            if (_queued.Add(method))
            {
                _waiting.Enqueue(method, (method > _at.Method ? _at.Sweep : _at.Sweep + 1, method));
            }
        }
    }
}
