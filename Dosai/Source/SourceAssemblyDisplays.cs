using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Depscan.Source;

/// <summary>
///     The compilations a pipeline builds with a project's own assembly name (the alias plans
///     of issue #157, so an <c>[assembly: InternalsVisibleTo]</c> keeps granting them access,
///     and the binding compilations an aliased <c>&lt;ProjectReference&gt;</c> needs) must not
///     name themselves in any output field: every compilation of a tree renders under the
///     shared name its pipeline gives the family, exactly as a tree without alias plans does.
///     This map renders a renamed compilation's assembly and module symbols under the family
///     compilation's symbols.
/// </summary>
/// <remarks>
///     <para>
///         A compilation that references a renamed one sees its assembly through the symbol
///         Roslyn builds for that reference, which is a retargeting symbol of its own whenever
///         the two compilations' reference sets differ (an alias plan and the binding of the
///         project it references always do). That symbol is not the renamed compilation's
///         assembly, but it reports the same source locations, so a renamed compilation's own
///         syntax trees are recorded as well, and an assembly symbol the reference table misses
///         is matched by a source tree and its assembly name. Metadata assemblies have no source
///         trees and never match.
///     </para>
///     <para>
///         The tables are keyed by symbol and tree reference through
///         <see cref="ConditionalWeakTable{TKey,TValue}" />: the entries die with their
///         compilation, so a table needs no per-run reset, and the answer never depends on
///         which worker fills it. Every rename is recorded while the pipeline builds its
///         compilations, before any symbol is rendered, so a remembered miss stays a miss.
///     </para>
/// </remarks>
internal static class SourceAssemblyDisplays
{
    private sealed record Renamed(string Name, IAssemblySymbol SharedAssembly, IModuleSymbol? SharedModule);

    private sealed record Resolution(Renamed? Renamed);

    private static readonly ConditionalWeakTable<IAssemblySymbol, IAssemblySymbol> AssemblyByRenamed = new();
    private static readonly ConditionalWeakTable<IModuleSymbol, IModuleSymbol> ModuleByRenamed = new();
    private static readonly ConditionalWeakTable<SyntaxTree, List<Renamed>> RenamedByTree = new();
    private static readonly ConditionalWeakTable<IAssemblySymbol, Resolution> ResolutionByAssembly = new();
    private static readonly object TreeLock = new();
    private static volatile bool _anyTreeRecorded;

    /// <summary>
    ///     Renders <paramref name="renamed" />'s assembly and module under
    ///     <paramref name="shared" />'s names. Call once per renamed compilation, while the
    ///     pipeline builds its compilations.
    /// </summary>
    /// <param name="renamed">The compilation that carries a project's own assembly name.</param>
    /// <param name="shared">The family compilation whose names every output field shows.</param>
    /// <param name="ownTrees">The renamed compilation's own trees, without the implicit-usings tree every compilation shares.</param>
    internal static void RenameToShared(Compilation renamed, Compilation shared, IEnumerable<SyntaxTree> ownTrees)
    {
        var sharedModule = shared.Assembly.Modules.FirstOrDefault();
        AssemblyByRenamed.TryAdd(renamed.Assembly, shared.Assembly);
        if (renamed.Assembly.Modules.FirstOrDefault() is { } renamedModule && sharedModule is not null)
        {
            ModuleByRenamed.TryAdd(renamedModule, sharedModule);
        }

        var entry = new Renamed(renamed.Assembly.Name, shared.Assembly, sharedModule);
        lock (TreeLock)
        {
            foreach (var tree in ownTrees)
            {
                var entries = RenamedByTree.GetOrCreateValue(tree);
                if (!entries.Exists(existing => string.Equals(existing.Name, entry.Name, StringComparison.Ordinal)))
                {
                    entries.Add(entry);
                    _anyTreeRecorded = true;
                }
            }
        }
    }

    /// <summary>The shared compilation's symbol behind a renamed one, else null.</summary>
    internal static ISymbol? Shared(ISymbol symbol) => symbol switch
    {
        IAssemblySymbol assembly => SharedAssembly(assembly),
        IModuleSymbol module => SharedModule(module),
        _ => null
    };

    /// <summary>The display string of an assembly symbol, under the shared name for a renamed one.</summary>
    internal static string? AssemblyDisplay(IAssemblySymbol? assembly) => assembly is null
        ? null
        : (SharedAssembly(assembly) ?? assembly).ToDisplayString();

    /// <summary>The display string of a module symbol, under the shared name for a renamed one.</summary>
    internal static string? ModuleDisplay(IModuleSymbol? module) => module is null
        ? null
        : (SharedModule(module) ?? module).ToDisplayString();

    /// <summary>The name of an assembly symbol, under the shared name for a renamed one.</summary>
    internal static string? Name(IAssemblySymbol? assembly) => assembly is null
        ? null
        : (SharedAssembly(assembly) ?? assembly).Name;

    private static IAssemblySymbol? SharedAssembly(IAssemblySymbol assembly) =>
        AssemblyByRenamed.TryGetValue(assembly, out var shared) ? shared : ByTree(assembly)?.SharedAssembly;

    private static IModuleSymbol? SharedModule(IModuleSymbol module)
    {
        if (ModuleByRenamed.TryGetValue(module, out var shared))
        {
            return shared;
        }

        return module.ContainingAssembly is { } assembly ? ByTree(assembly)?.SharedModule : null;
    }

    /// <summary>The renamed compilation an assembly symbol of another compilation's reference stands for, remembered per symbol.</summary>
    private static Renamed? ByTree(IAssemblySymbol assembly) => _anyTreeRecorded
        ? ResolutionByAssembly.GetValue(assembly, static symbol => new Resolution(FindByTree(symbol))).Renamed
        : null;

    private static Renamed? FindByTree(IAssemblySymbol assembly)
    {
        foreach (var location in assembly.Locations)
        {
            if (location.SourceTree is not { } tree)
            {
                continue;
            }

            lock (TreeLock)
            {
                if (RenamedByTree.TryGetValue(tree, out var entries)
                    && entries.Find(entry => string.Equals(entry.Name, assembly.Name, StringComparison.Ordinal)) is { } renamed)
                {
                    return renamed;
                }
            }
        }

        return null;
    }
}
