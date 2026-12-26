using System.Runtime.CompilerServices;
using Depscan.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Depscan.Source;

/// <summary>
///     Per-run memoization of every string rendered from a Roslyn symbol during source
///     analysis: method signatures, display strings, interface-name lists. One symbol can be
///     rendered thousands of times without it - a method's signature once per call site it
///     contains, its containing assembly and namespace once per member of its type - and each
///     render both costs CPU and leaves a duplicate string instance behind in
///     <see cref="MethodCalls" />, edges and nodes. Memoizing per symbol returns the same
///     string instance for the same symbol everywhere: downstream graphs hold one string per
///     distinct member instead of one per mention (issue #65 memory scaling).
/// </summary>
/// <remarks>
///     <para>
///         Keyed by symbol <b>reference</b> through <see cref="ConditionalWeakTable{TKey,TValue}" />,
///         deliberately not by <see cref="SymbolEqualityComparer" />. Two reasons. Roslyn's
///         symbol hash code is not cached on the symbol - it walks the containing-symbol chain
///         on every call - so a hash-keyed table made every lookup cost a namespace-chain walk
///         and measurably slowed the worker loop. And a strongly-keyed table is a retention
///         hazard: it pins every symbol ever rendered (and through constructed generics,
///         per-callsite instantiations) for the lifetime of the run; Roslyn's own caches are
///         weak for exactly this reason. Reference identity still dedups everything that
///         matters - one compilation hands out one instance per source and metadata symbol.
///     </para>
///     <para>
///         Created per <see cref="Dosai.GetSourceMethods" /> run and dropped with it. Thread-safe:
///         the per-file symbol loop runs on a worker team, and a value never depends on which
///         thread computed it - Roslyn rendering is deterministic for a fixed symbol and format.
///     </para>
/// </remarks>
internal sealed class SourceRenderCache
{
    private readonly ConditionalWeakTable<ISymbol, string> _displays = new();
    private readonly ConditionalWeakTable<IMethodSymbol, string> _signatures = new();
    private readonly ConditionalWeakTable<INamedTypeSymbol, List<string>> _interfaceNames = new();
    private readonly ConditionalWeakTable<ITypeSymbol, string> _normalizedTypeDisplays = new();
    private readonly ConditionalWeakTable<IMethodSymbol, string> _errorMessageDisplays = new();
    private readonly ConditionalWeakTable<IMethodSymbol, string> _nestedFunctionNames = new();

    /// <summary>Dosai's stable signature for a method symbol; see <see cref="Dosai.FormatMethodSignature" />.</summary>
    public string Signature(IMethodSymbol? methodSymbol) => methodSymbol is null
        ? string.Empty
        : _signatures.GetValue(methodSymbol, Dosai.FormatMethodSignature);

    /// <summary>
    ///     The default <c>ToDisplayString()</c> of a symbol, memoized. An assembly or module of a
    ///     compilation that carries its project's assembly name (an alias plan, or the binding
    ///     compilation an aliased project reference needs) renders under its family's shared
    ///     name, so no output field names the compilation.
    /// </summary>
    public string Display(ISymbol? symbol) => symbol is null ? string.Empty : _displays.GetValue(symbol, static s => SourceAssemblyDisplays.Shared(s) is { } shared ? shared.ToDisplayString() : s.ToDisplayString());

    /// <summary>The fully-qualified display of a type with <c>global::</c>/<c>Global.</c> prefixes stripped, memoized.</summary>
    public string NormalizedFullyQualified(ITypeSymbol? type) => type is null
        ? string.Empty
        : _normalizedTypeDisplays.GetValue(type, static t => Dosai.NormalizeSymbolName(t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));

    /// <summary>
    ///     The member name a call-graph node shows for a method: its symbol name, or for an
    ///     anonymous or local function the name its signature uses (<see cref="Dosai.NestedFunctionName" />),
    ///     which a lambda's empty name and a local function's scope-local one are not.
    /// </summary>
    public string MemberName(IMethodSymbol methodSymbol) => Dosai.IsNestedFunction(methodSymbol)
        ? _nestedFunctionNames.GetValue(methodSymbol, Dosai.NestedFunctionName)
        : methodSymbol.Name;

    /// <summary>The <see cref="SymbolDisplayFormat.CSharpErrorMessageFormat" /> display of a method, normalized, memoized.</summary>
    public string NormalizedErrorMessage(IMethodSymbol methodSymbol) => _errorMessageDisplays.GetValue(methodSymbol,
        static m => Dosai.NormalizeSymbolName(m.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));

    /// <summary>
    ///     Simple names of every interface a type implements, computed once per type and shared
    ///     by every member of that type. Never mutated after construction (all consumers read).
    ///     Null for a null type, like the <c>containingType?.AllInterfaces...ToList()</c> it
    ///     replaces: records serialize with null-omission, so an empty list here would add
    ///     <c>"ImplementedInterfaces": []</c> to every member without a containing type.
    /// </summary>
    public List<string>? InterfaceNames(INamedTypeSymbol? type) =>
        type is null ? null : _interfaceNames.GetValue(type, static t => t.AllInterfaces.Select(i => i.Name).ToList());
}
