using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Depscan;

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
///     The tables are keyed by symbol reference through <see cref="ConditionalWeakTable" />:
///     the mapped symbols die with their compilation, so a table needs no per-run reset, and
///     the answer never depends on which worker fills it.
/// </remarks>
internal static class SourceAssemblyDisplays
{
    private static readonly ConditionalWeakTable<IAssemblySymbol, IAssemblySymbol> AssemblyByRenamed = new();
    private static readonly ConditionalWeakTable<IModuleSymbol, IModuleSymbol> ModuleByRenamed = new();

    /// <summary>
    ///     Renders <paramref name="renamed" />'s assembly and module under
    ///     <paramref name="shared" />'s names. Call once per renamed compilation, while the
    ///     pipeline builds its compilations.
    /// </summary>
    internal static void RenameToShared(Compilation renamed, Compilation shared)
    {
        AssemblyByRenamed.TryAdd(renamed.Assembly, shared.Assembly);
        if (renamed.Assembly.Modules.FirstOrDefault() is { } renamedModule && shared.Assembly.Modules.FirstOrDefault() is { } sharedModule)
        {
            ModuleByRenamed.TryAdd(renamedModule, sharedModule);
        }
    }

    /// <summary>The shared compilation's symbol behind a renamed one, else null.</summary>
    internal static ISymbol? Shared(ISymbol symbol) => symbol switch
    {
        IAssemblySymbol assembly => AssemblyByRenamed.TryGetValue(assembly, out var shared) ? shared : null,
        IModuleSymbol module => ModuleByRenamed.TryGetValue(module, out var sharedModule) ? sharedModule : null,
        _ => null
    };

    /// <summary>The display string of an assembly symbol, under the shared name for a renamed one.</summary>
    internal static string? AssemblyDisplay(IAssemblySymbol? assembly) => assembly is null
        ? null
        : (AssemblyByRenamed.TryGetValue(assembly, out var shared) ? shared : assembly).ToDisplayString();

    /// <summary>The display string of a module symbol, under the shared name for a renamed one.</summary>
    internal static string? ModuleDisplay(IModuleSymbol? module) => module is null
        ? null
        : (ModuleByRenamed.TryGetValue(module, out var shared) ? shared : module).ToDisplayString();

    /// <summary>The name of an assembly symbol, under the shared name for a renamed one.</summary>
    internal static string? Name(IAssemblySymbol? assembly) => assembly is null
        ? null
        : (AssemblyByRenamed.TryGetValue(assembly, out var shared) ? shared : assembly).Name;
}
