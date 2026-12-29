namespace Depscan.DataFlow;

/// <summary>
///     How often a fixpoint may come back to one method. A method is analyzed again whenever something it
///     read has changed, and it may have to come back once for each thing it reads: a flow through many
///     methods or fields then settles whatever their order. The analyzed code is untrusted, so the visits
///     to a method end when they have cost <paramref name="maxWork" />, but not before <see cref="MinVisits" />.
///     Each method has its own allowance, so one that is written to be slow takes nothing from the others.
/// </summary>
internal sealed class RevisitLimit(long maxWork)
{
    public const int MinVisits = 10;

    /// <summary>For the source pass, in characters: a body of 200 can be walked a thousand times.</summary>
    public const long MaxSourceWork = 200_000;

    /// <summary>For the assembly pass, in instructions and in slots of the states they start from.</summary>
    public const long MaxAssemblyWork = 3_000_000;

    private double _visits;
    private long _work;

    /// <summary>Whether the method was left before what it reads stopped changing.</summary>
    public bool IsStopped { get; private set; }

    /// <summary>Counts a visit, or the share of one that walks a part; false when the allowance is used up.</summary>
    public bool TryVisit(double share = 1)
    {
        if (_visits >= MinVisits && _work >= maxWork)
        {
            IsStopped = true;
            return false;
        }

        _visits += share;
        return true;
    }

    public void Spend(long work) => _work += work;

    /// <summary>What to report when methods were left before they settled; null when all of them settled.</summary>
    public static string? Diagnostic(string pass, IEnumerable<RevisitLimit> limits)
    {
        var stopped = limits.Count(limit => limit.IsStopped);
        return stopped == 0
            ? null
            : string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{pass}: {stopped} method(s) still changed when the limit on repeated visits was reached; ") +
              "flows through them may be missing.";
    }
}
