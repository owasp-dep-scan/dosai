using Depscan.Reports;
using Microsoft.CodeAnalysis;

namespace Depscan.DataFlow;

/// <summary>A field or property of the receiver, a constructor parameter it captured, or a static member.</summary>
/// <param name="Key">Its name in taint keys, which a receiver completes.</param>
/// <param name="Declared">Its name with the type that declares it, which tells members of one name apart.</param>
/// <param name="IsOfInterface">
///     Whether that type is an interface: a member of that name in any type may implement it.
/// </param>
internal readonly record struct ReceiverMember(string Key, string Declared, bool IsOfInterface)
{
    /// <summary>The same member as methods assign it on another object, which is known apart from the rest.</summary>
    public ReceiverMember FromOutside => new($"outside:{Key}", $"outside:{Declared}", IsOfInterface: false);
}

/// <summary>
///     Where a member initializer assigned a source (issue #131), with the initializer's own file: its path is
///     made relative to the tree where the node is written, so two files of one name stay apart. The source node
///     of a slice through that member stands there, where the assembly pass places it.
/// </summary>
internal sealed record MemberOrigin(string FilePath, SyntaxNode Anchor, IMethodSymbol? Owner);

/// <param name="Confidence">The lowest confidence of the patterns behind the categories (issue #167).</param>
internal sealed record MemberSources(IReadOnlyList<string> Categories, string Confidence, MemberOrigin? Origin)
{
    public static MemberSources None { get; } = new([], "Medium", Origin: null);

    public MemberSources With(MemberSources other) => new(
        [.. Categories.Union(other.Categories, StringComparer.Ordinal)],
        TransparencyBuilder.LowerConfidence(Confidence, other.Confidence),
        Origin ?? other.Origin);
}

/// <summary>
///     Facts about fields and properties that hold across methods. A member assigned from a
///     source anywhere in the tree (a constructor storing an environment variable) is a source
///     wherever it is read, because the method that reads it cannot see the assignment.
/// </summary>
internal sealed class DataFlowMemberFacts
{
    private readonly Dictionary<string, MemberSources> _sources = new(StringComparer.Ordinal);
    private readonly HashSet<string> _namesWithSource = new(StringComparer.Ordinal);
    private HashSet<string> _grown = new(StringComparer.Ordinal);

    public StoredArguments StoredArguments { get; } = new();

    /// <summary>The methods that read each fact, which a new source in it concerns.</summary>
    public Dictionary<string, HashSet<string>> Readers { get; } = new(StringComparer.Ordinal);

    public void AddReader(ReceiverMember member, string method)
    {
        foreach (var fact in FactsRead(member))
        {
            if (!Readers.TryGetValue(fact, out var readers))
            {
                Readers[fact] = readers = new HashSet<string>(StringComparer.Ordinal);
            }

            readers.Add(method);
        }
    }

    public void AddSources(ReceiverMember member, MemberSources sources)
    {
        if (sources.Categories.Count == 0)
        {
            return;
        }

        _namesWithSource.Add(NameOf(member));
        foreach (var fact in FactsWritten(member))
        {
            var held = _sources.GetValueOrDefault(fact, MemberSources.None);
            var all = _sources[fact] = held.With(sources);
            if (all.Categories.Count > held.Categories.Count)
            {
                _grown.Add(fact);
            }
        }
    }

    public void SetOrigin(ReceiverMember member, MemberOrigin origin)
    {
        foreach (var fact in FactsWritten(member))
        {
            if (_sources.TryGetValue(fact, out var held) && held.Origin is null)
            {
                _sources[fact] = held with { Origin = origin };
            }
        }
    }

    public MemberSources? SourcesOf(ReceiverMember member)
    {
        MemberSources? found = null;
        foreach (var fact in FactsRead(member))
        {
            if (_sources.TryGetValue(fact, out var held))
            {
                found = found?.With(held) ?? held;
            }
        }

        return found;
    }

    public MemberSources SourcesOf(IEnumerable<ReceiverMember> members) =>
        members.Select(SourcesOf).OfType<MemberSources>()
            .Aggregate(MemberSources.None, (all, sources) => all.With(sources));

    /// <summary>Whether a member of that name took a source, whichever type declares it and static or not.</summary>
    public bool HasSourceByName(ReceiverMember member) => _namesWithSource.Contains(NameOf(member));

    /// <summary>The facts that took a new source since the last call.</summary>
    public HashSet<string> TakeGrown()
    {
        var grown = _grown;
        _grown = new HashSet<string>(StringComparer.Ordinal);
        return grown;
    }

    // A value assigned through an interface may be read from every member of that name, and one assigned to any of them
    // may be read through the interface.
    private static string[] FactsWritten(ReceiverMember member) =>
        [member.IsOfInterface ? ThroughInterface(member) : member.Declared, OfAnyType(member)];

    private static string[] FactsRead(ReceiverMember member) =>
        member.IsOfInterface ? [OfAnyType(member)] : [member.Declared, ThroughInterface(member)];

    private static string ThroughInterface(ReceiverMember member) => $"interface:{member.Key}";

    private static string OfAnyType(ReceiverMember member) => $"any:{member.Key}";

    private static string NameOf(ReceiverMember member) =>
        member.Key.StartsWith(DataFlowAnalyzer.GlobalMemberPrefix, StringComparison.Ordinal)
            ? member.Key[DataFlowAnalyzer.GlobalMemberPrefix.Length..]
            : member.Key;
}
