using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Depscan.DataFlow;

/// <summary>
///     Keyed by a symbol's reference through a weak table, for the reasons in the remarks of
///     <see cref="Depscan.Source.SourceRenderCache" />.
/// </summary>
internal sealed class SymbolDescriptions
{
    // Each use of a member can have a symbol of its own, so a long text would be kept once for every use.
    internal const int LongestKept = 512;

    private readonly ConditionalWeakTable<ISymbol, string> _texts = new();
    private readonly Func<ISymbol, string> _render;

    public SymbolDescriptions(Func<ISymbol, string> render)
    {
        _render = render;
    }

    public string Of(ISymbol symbol)
    {
        if (_texts.TryGetValue(symbol, out var kept))
        {
            return kept;
        }

        var text = _render(symbol);
        if (text.Length <= LongestKept)
        {
            _texts.TryAdd(symbol, text);
        }

        return text;
    }
}
