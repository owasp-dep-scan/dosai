using System.Globalization;

namespace Depscan;

/// <summary>
///     The per-family partition of a mixed tree's source files (issue #146). One compilation per
///     tree bound every project to the representative target's base: a net48 project beside a
///     net8.0 one had its framework calls resolved against modern .NET metadata, so a call the
///     net4x build makes came back unresolved or bound an overload the net4x build does not
///     call. The partition groups the tree's C# and Visual Basic files by the reference-pack
///     family of the target each file's project builds, and the compilation builder creates one
///     compilation per family, each against its own base: modern .NET packs, the .NET Framework
///     reference assemblies, or the netstandard reference assemblies.
/// </summary>
/// <remarks>
///     <para>
///         netstandard files are the one bridge between families: a net48 project and a net8.0
///         project can both reference a netstandard2.0 library, so those files are analyzed in
///         the most modern family present (they already bound its base when the tree compiled
///         as one) and their trees are additionally compiled into every other family's
///         compilation, without being analyzed there, so calls into them bind. A modern project
///         cannot reference a net4x one, so no other cross-family bridging exists.
///     </para>
///     <para>
///         A tree whose files all classify to one family keeps exactly the single compilation
///         it always had, with the root's <see cref="FrameworkReferences.ForTree" /> reference
///         set: per-family compilations exist only on mixed trees, and a single-family tree's
///         output stays byte-identical to what one compilation produced. The one exception is
///         netstandard files beside net4x projects with no modern family: they compile with the
///         net4x family (its base already covers the netstandard surface they consume), which
///         changes that tree's base from the netstandard pack the representative picked.
///     </para>
/// </remarks>
internal static class SourceFamilies
{
    /// <summary>The reference-pack families a tree's files can compile in; ordered by how much modern surface each binds.</summary>
    internal enum FamilyKind
    {
        ModernNet = 0,
        NetFramework = 1,
        NetStandard = 2,
        None = 3,
    }

    /// <summary>
    ///     One family's compilation plan: the files analyzed against its base, in file order, and
    ///     the netstandard trees compiled into it for call binding alone (never analyzed there).
    /// </summary>
    internal sealed record FamilyPlan(
        FamilyKind Kind,
        string? Moniker,
        List<string> CSharpFiles,
        List<string> VbFiles,
        List<string> BridgeCSharpFiles,
        List<string> BridgeVbFiles)
    {
        public int FileCount => CSharpFiles.Count + VbFiles.Count;

        public int BridgeCount => BridgeCSharpFiles.Count + BridgeVbFiles.Count;
    }

    /// <summary>
    ///     The families of one tree. <see cref="IsSingleFamily" /> is the byte-parity contract:
    ///     when it holds, the caller builds the one compilation it always built, references and
    ///     tree order included.
    /// </summary>
    internal sealed record PartitionPlan(
        IReadOnlyList<FamilyPlan> Families,
        bool IsSingleFamily,
        IReadOnlyDictionary<string, FamilyPlan> HomeByFile,
        List<string> Diagnostics);

    /// <summary>
    ///     Partitions <paramref name="sourceFiles" /> (C# and Visual Basic, in the file order the
    ///     caller discovered them) by the family each file's project builds for. Files whose
    ///     project target classifies to no family (netcoreapp, netstandard1.x, an unreadable or
    ///     property-referenced target) follow the scan root's representative, which is what the
    ///     single compilation resolved them against.
    /// </summary>
    internal static PartitionPlan PartitionSources(string? root, IReadOnlyList<string> sourceFiles)
    {
        var diagnostics = new List<string>();
        var rootTargets = root is null ? [] : TargetFrameworkDetection.Detect(root);
        var hasRootRepresentative = FrameworkPreprocessorDefines.TrySelectRepresentative(rootTargets, out var rootRepresentative);
        var rootKind = MapClassified(FrameworkReferences.ClassifyTargetForReferencePacks(hasRootRepresentative ? rootRepresentative : null, out _));

        // Raw classification, file order preserved per bucket: the family lists below are built
        // by walking the input again, so their order is the file order a single pass kept.
        var rawKindByFile = new FamilyKind[sourceFiles.Count];
        var representativeByFile = new string?[sourceFiles.Count];
        var rawCounts = new int[4];
        var familyTargets = new List<string>[4];
        for (var kind = 0; kind < familyTargets.Length; kind++)
        {
            familyTargets[kind] = [];
        }

        for (var index = 0; index < sourceFiles.Count; index++)
        {
            var file = sourceFiles[index];
            var projectExtension = Path.GetExtension(file).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase)
                ? ".vbproj"
                : ".csproj";
            var targets = TargetFrameworkDetection.ForFile(root, file, projectExtension).TargetFrameworks;
            string? representative = null;
            if (FrameworkPreprocessorDefines.TrySelectRepresentative(targets, out var fileRepresentative))
            {
                representative = fileRepresentative;
            }
            else if (hasRootRepresentative)
            {
                // No project of its own, or a target only MSBuild evaluation could read: the
                // file follows the root's representative, exactly as the single compilation did.
                representative = rootRepresentative;
            }

            var kind = MapClassified(FrameworkReferences.ClassifyTargetForReferencePacks(representative, out _));
            if (kind == FamilyKind.None)
            {
                kind = rootKind;
            }

            rawKindByFile[index] = kind;
            representativeByFile[index] = representative;
            rawCounts[(int)kind]++;
            if (representative is not null)
            {
                familyTargets[(int)kind].Add(representative);
            }
        }

        // netstandard files analyze with the most modern family present; they compile into every
        // other family for call binding. With no other family they are their own, and with no
        // netstandard files at all there is no home to pick (None never matches a file).
        var netStandardHome = rawCounts[(int)FamilyKind.NetStandard] == 0
            ? FamilyKind.None
            : rawCounts[(int)FamilyKind.ModernNet] > 0
                ? FamilyKind.ModernNet
                : rawCounts[(int)FamilyKind.NetFramework] > 0
                    ? FamilyKind.NetFramework
                    : FamilyKind.NetStandard;
        for (var index = 0; index < sourceFiles.Count; index++)
        {
            if (rawKindByFile[index] == FamilyKind.NetStandard)
            {
                rawKindByFile[index] = netStandardHome;
            }
        }

        var kindsInOrder = new[]
        {
            FamilyKind.ModernNet,
            FamilyKind.NetFramework,
            FamilyKind.NetStandard,
            FamilyKind.None
        };
        var families = new List<FamilyPlan>();
        var homeByFile = new Dictionary<string, FamilyPlan>(SafeFileRead.PathComparer);
        foreach (var kind in kindsInOrder)
        {
            if (kind != FamilyKind.NetStandard && kind != netStandardHome && rawCounts[(int)kind] == 0)
            {
                continue;
            }

            // The NetStandard family exists only when netstandard files are their own family;
            // otherwise they were folded into the home kind above. The None family holds the
            // files that follow the root's representative when that representative itself
            // classifies to no family.
            if (kind == FamilyKind.NetStandard && netStandardHome != FamilyKind.NetStandard)
            {
                continue;
            }

            if (kind == FamilyKind.None && rootKind != FamilyKind.None)
            {
                // Files that follow the representative were reassigned to the root's family.
                continue;
            }

            var csharpFiles = new List<string>();
            var vbFiles = new List<string>();
            for (var index = 0; index < sourceFiles.Count; index++)
            {
                if (rawKindByFile[index] != kind)
                {
                    continue;
                }

                if (Path.GetExtension(sourceFiles[index]).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase))
                {
                    vbFiles.Add(sourceFiles[index]);
                }
                else
                {
                    csharpFiles.Add(sourceFiles[index]);
                }
            }

            var targets = familyTargets[(int)kind];
            if (kind == FamilyKind.NetStandard)
            {
                // The home lists above folded netstandard files into the home kind, so the
                // netstandard target list lives in its own bucket still.
                targets = familyTargets[(int)FamilyKind.NetStandard];
            }

            var moniker = FrameworkPreprocessorDefines.TrySelectRepresentative(targets, out var familyRepresentative)
                ? familyRepresentative
                : hasRootRepresentative
                    ? rootRepresentative
                    : null;
            var plan = new FamilyPlan(kind, moniker, csharpFiles, vbFiles, [], []);
            families.Add(plan);
            foreach (var file in csharpFiles.Concat(vbFiles))
            {
                homeByFile[file] = plan;
            }
        }

        // The bridge: netstandard trees join every other family's compilation so calls into them
        // bind (a net48 and a net8.0 project can both reference one netstandard2.0 library).
        if (netStandardHome != FamilyKind.NetStandard && rawCounts[(int)FamilyKind.NetStandard] > 0)
        {
            foreach (var plan in families)
            {
                if (plan.Kind == netStandardHome)
                {
                    continue;
                }

                for (var index = 0; index < sourceFiles.Count; index++)
                {
                    if (FrameworkReferences.ClassifyTargetForReferencePacks(representativeByFile[index], out _) != FrameworkReferences.ReferencePackTargetFamily.NetStandard)
                    {
                        continue;
                    }

                    if (Path.GetExtension(sourceFiles[index]).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase))
                    {
                        plan.BridgeVbFiles.Add(sourceFiles[index]);
                    }
                    else
                    {
                        plan.BridgeCSharpFiles.Add(sourceFiles[index]);
                    }
                }
            }
        }

        var isSingleFamily = families.Count <= 1
            && (families.Count == 0 || (families[0].Kind == rootKind && OrdinalEquals(families[0].Moniker, hasRootRepresentative ? rootRepresentative : null)));
        if (!isSingleFamily)
        {
            diagnostics.Add(Describe(families, netStandardHome, rootRepresentative));
        }

        return new PartitionPlan(families, isSingleFamily, homeByFile, diagnostics);
    }

    private static bool OrdinalEquals(string? left, string? right) => (left is null && right is null) || string.Equals(left, right, StringComparison.Ordinal);

    /// <summary>
    ///     The mixed-tree note: which families the tree holds, how many files each analyzes, and
    ///     where the netstandard bridge compiles. This replaces the old advice to rescan the
    ///     net4x project alone, which the per-family compilations make unnecessary.
    /// </summary>
    private static string Describe(IReadOnlyList<FamilyPlan> families, FamilyKind netStandardHome, string? rootRepresentative)
    {
        var parts = families.Select(family => family.Kind switch
        {
            FamilyKind.ModernNet => $"'{family.Moniker ?? "<none>"}' ({family.FileCount} file(s), modern .NET packs)",
            FamilyKind.NetFramework => $"'{family.Moniker ?? "<none>"}' ({family.FileCount} file(s), .NET Framework reference assemblies)",
            FamilyKind.NetStandard => $"'{family.Moniker ?? "<none>"}' ({family.FileCount} file(s), netstandard reference assemblies)",
            _ => $"'{family.Moniker ?? "<none>"}' ({family.FileCount} file(s), Dosai's own runtime: the target has no reference pack)"
        }).ToList();
        var bridgeReceivers = families.Where(family => family.BridgeCount > 0).Select(family => $"'{family.Moniker ?? "<none>"}'").ToList();
        var homeMoniker = families.FirstOrDefault(family => family.Kind == netStandardHome)?.Moniker ?? "<none>";
        var bridgeNote = bridgeReceivers.Count == 0
            ? string.Empty
            : $" Netstandard files analyze with '{homeMoniker}' and also compile into {string.Join(", ", bridgeReceivers)} so calls into them bind.";
        // A tree whose netstandard projects folded into the net4x family lists one family; the
        // note names the fold instead of claiming several families.
        return families.Count > 1
            ? string.Create(CultureInfo.InvariantCulture,
                $"Projects under the tree build for several target families; source analysis compiles each against its own base: {string.Join(", ", parts)}.{bridgeNote} (Metadata.ProjectGuardTargetFrameworks lists every project's target; the root's representative target is '{rootRepresentative ?? "<none>"}'.)")
            : string.Create(CultureInfo.InvariantCulture,
                $"The tree's representative target is '{rootRepresentative ?? "<none>"}', but its netstandard projects compile with the {parts[0]}, whose base covers the netstandard surface. (Metadata.ProjectGuardTargetFrameworks lists every project's target.)");
    }

    private static FamilyKind MapClassified(FrameworkReferences.ReferencePackTargetFamily family) => family switch
    {
        FrameworkReferences.ReferencePackTargetFamily.ModernNet => FamilyKind.ModernNet,
        FrameworkReferences.ReferencePackTargetFamily.NetFramework => FamilyKind.NetFramework,
        FrameworkReferences.ReferencePackTargetFamily.NetStandard => FamilyKind.NetStandard,
        _ => FamilyKind.None
    };
}
