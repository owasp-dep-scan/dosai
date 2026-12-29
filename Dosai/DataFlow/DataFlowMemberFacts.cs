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
internal sealed record MemberSources(IReadOnlyList<string> Categories, string Confidence, MemberOrigin? Origin);

/// <summary>
///     Facts about fields and properties that hold across methods. A member assigned from a
///     source anywhere in the tree (a constructor storing an environment variable) is a source
///     wherever it is read, because the method that reads it cannot see the assignment.
/// </summary>
internal sealed class DataFlowMemberFacts
{
    private readonly Dictionary<string, MemberSources> _sources = new(StringComparer.Ordinal);
    private HashSet<string> _grown = new(StringComparer.Ordinal);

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

    public void AddSources(ReceiverMember member, IReadOnlyCollection<string> categories, string confidence)
    {
        if (categories.Count == 0)
        {
            return;
        }

        foreach (var fact in FactsWritten(member))
        {
            var held = _sources.GetValueOrDefault(fact) ?? new MemberSources([], "Medium", Origin: null);
            var all = held.Categories.Union(categories, StringComparer.Ordinal).ToList();
            if (all.Count > held.Categories.Count)
            {
                _grown.Add(fact);
            }

            _sources[fact] = held with
            {
                Categories = all,
                Confidence = TransparencyBuilder.LowerConfidence(held.Confidence, confidence)
            };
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
                found = found is null ? held : Join(found, held);
            }
        }

        return found;
    }

    /// <summary>Whether a member of that name took a source, whichever type declares it.</summary>
    public bool HasSourceByName(ReceiverMember member) => _sources.ContainsKey(OfAnyType(member));

    /// <summary>The facts that took a new source since the last call.</summary>
    public HashSet<string> TakeGrown()
    {
        var grown = _grown;
        _grown = new HashSet<string>(StringComparer.Ordinal);
        return grown;
    }

    private static MemberSources Join(MemberSources first, MemberSources second) => new(
        [.. first.Categories.Union(second.Categories, StringComparer.Ordinal)],
        TransparencyBuilder.LowerConfidence(first.Confidence, second.Confidence),
        first.Origin ?? second.Origin);

    // A value assigned through an interface may be read from every member of that name, and one assigned to any of them
    // may be read through the interface.
    private static string[] FactsWritten(ReceiverMember member) =>
        [member.IsOfInterface ? ThroughInterface(member) : member.Declared, OfAnyType(member)];

    private static string[] FactsRead(ReceiverMember member) =>
        member.IsOfInterface ? [OfAnyType(member)] : [member.Declared, ThroughInterface(member)];

    private static string ThroughInterface(ReceiverMember member) => $"interface:{member.Key}";

    private static string OfAnyType(ReceiverMember member) => $"any:{member.Key}";
}
