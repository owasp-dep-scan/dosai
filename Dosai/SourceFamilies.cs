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
///         Libraries that several families reference are the bridge between families: a net48
///         project and a net8.0 project can both reference a netstandard2.0 library, or a library
///         that declares both <c>net48</c> and <c>net8.0</c>. A file is analyzed in the family of
///         its project's representative target (netstandard files in the netstandard family,
///         against the netstandard reference assemblies), and its tree is additionally compiled
///         into every other family one of its project's declared targets builds in (netstandard
///         targets reach every family), without being analyzed there, so calls into it bind. A
///         modern-only or net4x-only project is never bridged: a modern project cannot reference
///         a net4x one.
///     </para>
///     <para>
///         A tree whose files all classify to one family keeps exactly the single compilation
///         it always had, with the root's <see cref="FrameworkReferences.ForTree" /> reference
///         set: per-family compilations exist only on mixed trees, and a single-family tree's
///         output stays byte-identical to what one compilation produced.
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
        List<string> Diagnostics,
        IReadOnlyDictionary<string, FamilyPlan> FamilyByProjectDirectory)
    {
        /// <summary>
        ///     Whether the family compiles against an assembly that lives at <paramref name="path" />:
        ///     one under a project's directory (its own build output) belongs to that project's
        ///     family only, anything else (a tree-level reference folder) to every family. A
        ///     single-family tree offers everything to its one compilation.
        /// </summary>
        internal bool Offers(FamilyPlan family, string path)
        {
            if (IsSingleFamily || FamilyByProjectDirectory.Count == 0)
            {
                return true;
            }

            return OwnerOf(path) is not { } owner || ReferenceEquals(owner, family);
        }

        /// <summary>Whether the family compiles against the restore output of the project in <paramref name="projectDirectory" />.</summary>
        internal bool OffersProject(FamilyPlan family, string projectDirectory)
            => IsSingleFamily || !FamilyByProjectDirectory.TryGetValue(projectDirectory, out var owner) || ReferenceEquals(owner, family);

        private FamilyPlan? OwnerOf(string path)
        {
            string? directory;
            try
            {
                directory = Path.GetDirectoryName(Path.GetFullPath(path));
            }
            catch (ArgumentException)
            {
                return null;
            }

            for (; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
            {
                if (FamilyByProjectDirectory.TryGetValue(directory, out var owner))
                {
                    return owner;
                }
            }

            return null;
        }
    }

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
        string? contextRoot = null;
        if (!string.IsNullOrWhiteSpace(root))
        {
            try
            {
                contextRoot = TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(root));
            }
            catch (ArgumentException)
            {
            }
        }

        var hasRootRepresentative = FrameworkPreprocessorDefines.TrySelectRepresentative(rootTargets, out var rootRepresentative);
        var rootKind = MapClassified(FrameworkReferences.ClassifyTargetForPartition(hasRootRepresentative ? rootRepresentative : null));

        // Raw classification, file order preserved per bucket: the family lists below are built
        // by walking the input again, so their order is the file order a single pass kept.
        var rawKindByFile = new FamilyKind[sourceFiles.Count];
        var declaredKindsByFile = new HashSet<FamilyKind>[sourceFiles.Count];
        var projectDirectoryByFile = new string?[sourceFiles.Count];
        // A library whose netstandard targets are all 2.1 or later: no .NET Framework project can reference it.
        var noNetFrameworkByFile = new bool[sourceFiles.Count];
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
            var projectTargets = TargetFrameworkDetection.ForFile(root, file, projectExtension);
            var targets = projectTargets.TargetFrameworks;
            projectDirectoryByFile[index] = projectTargets.ProjectFile is { } projectFile && contextRoot is not null ? Path.GetDirectoryName(Path.GetFullPath(Path.Combine(contextRoot, projectFile))) : null;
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

            var kind = MapClassified(FrameworkReferences.ClassifyTargetForPartition(representative));
            if (kind == FamilyKind.None)
            {
                kind = rootKind;
            }

            // Every family one of the project's declared targets builds in: the bridge reads it.
            var declared = new HashSet<FamilyKind> { kind };
            foreach (var target in targets)
            {
                var declaredKind = MapClassified(FrameworkReferences.ClassifyTargetForPartition(target));
                if (declaredKind != FamilyKind.None)
                {
                    declared.Add(declaredKind);
                }
            }

            declaredKindsByFile[index] = declared;
            var netStandardTargets = targets.Where(target => FrameworkReferences.ClassifyTargetForPartition(target) == FrameworkReferences.ReferencePackTargetFamily.NetStandard).ToList();
            noNetFrameworkByFile[index] = netStandardTargets.Count > 0
                && netStandardTargets.All(FrameworkReferences.IsNetStandard21OrLater)
                && !declared.Contains(FamilyKind.NetFramework);
            rawKindByFile[index] = kind;
            rawCounts[(int)kind]++;
            if (representative is not null)
            {
                familyTargets[(int)kind].Add(representative);
            }
        }

        // A file's home is the family of its own representative target: netstandard files are
        // their own family and analyze against the netstandard reference assemblies (issue
        // #154), so a netstandard2.0 library beside a modern app binds what its own build binds.
        // What the file declares beyond its representative decides where it also compiles.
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
            if (rawCounts[(int)kind] == 0)
            {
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

            var moniker = FrameworkPreprocessorDefines.TrySelectRepresentative(familyTargets[(int)kind], out var familyRepresentative)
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

        // The bridge: a file also compiles, for call binding alone, into every other family a
        // project could reference it from. Which families those are follows from the targets
        // its project declares, not from its representative alone: a library that targets
        // net48 and net8.0 is analyzed with net8.0 and still referenced by a net48 project, and
        // a netstandard library is referenced from every family. A modern project cannot
        // reference a net4x-only library, so no other cross-family bridging exists.
        if (families.Count > 1)
        {
            for (var index = 0; index < sourceFiles.Count; index++)
            {
                var declared = declaredKindsByFile[index];
                var home = homeByFile[sourceFiles[index]];
                var isVisualBasic = Path.GetExtension(sourceFiles[index]).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase);
                foreach (var plan in families)
                {
                    if (plan == home
                        || !(declared.Contains(plan.Kind) || declared.Contains(FamilyKind.NetStandard))
                        || (plan.Kind == FamilyKind.NetFramework && noNetFrameworkByFile[index]))
                    {
                        continue;
                    }

                    (isVisualBasic ? plan.BridgeVbFiles : plan.BridgeCSharpFiles).Add(sourceFiles[index]);
                }
            }
        }

        var isSingleFamily = families.Count <= 1
            && (families.Count == 0 || (families[0].Kind == rootKind && OrdinalEquals(families[0].Moniker, hasRootRepresentative ? rootRepresentative : null)));
        if (!isSingleFamily)
        {
            diagnostics.Add(Describe(root, families, rootRepresentative));
        }

        var familyByProjectDirectory = new Dictionary<string, FamilyPlan>(SafeFileRead.PathComparer);
        for (var index = 0; index < sourceFiles.Count; index++)
        {
            if (projectDirectoryByFile[index] is { } projectDirectory)
            {
                familyByProjectDirectory.TryAdd(projectDirectory, homeByFile[sourceFiles[index]]);
            }
        }

        return new PartitionPlan(families, isSingleFamily, homeByFile, diagnostics, familyByProjectDirectory);
    }

    private static bool OrdinalEquals(string? left, string? right) => (left is null && right is null) || string.Equals(left, right, StringComparison.Ordinal);

    /// <summary>
    ///     The mixed-tree note: which families the tree holds, how many files each analyzes, and
    ///     which families a library's files also compile into so calls into them bind.
    /// </summary>
    private static string Describe(string? root, IReadOnlyList<FamilyPlan> families, string? rootRepresentative)
    {
        var parts = families.Select(family => family.Kind switch
        {
            FamilyKind.ModernNet => $"'{family.Moniker ?? "<none>"}' ({family.FileCount} file(s), modern .NET packs)",
            FamilyKind.NetFramework => $"'{family.Moniker ?? "<none>"}' ({family.FileCount} file(s), {BaseLabel(root, family, ".NET Framework reference assemblies")})",
            FamilyKind.NetStandard => $"'{family.Moniker ?? "<none>"}' ({family.FileCount} file(s), {BaseLabel(root, family, "netstandard reference assemblies")})",
            _ => $"'{family.Moniker ?? "<none>"}' ({family.FileCount} file(s), Dosai's own runtime: the target has no reference pack)"
        }).ToList();
        var bridgeReceivers = families.Where(family => family.BridgeCount > 0)
            .Select(family => $"'{family.Moniker ?? "<none>"}' ({family.BridgeCount} file(s))").ToList();
        var bridgeNote = bridgeReceivers.Count == 0
            ? string.Empty
            : $" Files of libraries that several families reference (netstandard projects, and projects that declare targets of more than one family) are analyzed in their own family and also compile into {string.Join(", ", bridgeReceivers)} so calls into them bind; a call whose signature needs a package no restore output supplies stays unresolved there, so restore the projects for the most accurate binding.";
        return families.Count == 1
            ? string.Create(CultureInfo.InvariantCulture,
                $"The tree's representative target is '{rootRepresentative ?? "<none>"}', but its projects compile with the {parts[0]}. (Metadata.ProjectGuardTargetFrameworks lists every project's target.)")
            : string.Create(CultureInfo.InvariantCulture,
            $"Projects under the tree build for several target families; source analysis compiles each against its own base: {string.Join(", ", parts)}.{bridgeNote} (Metadata.ProjectGuardTargetFrameworks lists every project's target; the root's representative target is '{rootRepresentative ?? "<none>"}'.)");
    }

    /// <summary>The base the family's compilation actually binds, as its reference resolution reports it (a stand-in is named as one).</summary>
    private static string BaseLabel(string? root, FamilyPlan family, string fallback)
        => string.IsNullOrWhiteSpace(root) ? fallback : FrameworkReferences.ForFamily(root, family.Moniker).BaseLabel ?? fallback;

    private static FamilyKind MapClassified(FrameworkReferences.ReferencePackTargetFamily family) => family switch
    {
        FrameworkReferences.ReferencePackTargetFamily.ModernNet => FamilyKind.ModernNet,
        FrameworkReferences.ReferencePackTargetFamily.NetFramework => FamilyKind.NetFramework,
        FrameworkReferences.ReferencePackTargetFamily.NetStandard => FamilyKind.NetStandard,
        _ => FamilyKind.None
    };
}
