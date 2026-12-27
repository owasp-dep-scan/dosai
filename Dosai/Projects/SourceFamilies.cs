using System.Collections.Immutable;
using System.Globalization;
using Depscan.Infrastructure;
using Depscan.References;
using Depscan.Source;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Depscan.Projects;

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
///     <para>
///         One Roslyn compilation holds one C# language version (issue #149), so every tree of a
///         family's compilation parses at one version: the highest over the projects whose files
///         the family analyzes and the projects whose files are bridged into it. A project's
///         files therefore parse at their own version or a higher one, never a lower one: below
///         C# 9 <c>record</c> is an identifier and below C# 14 an <c>extension</c> block is no
///         declaration, so a tree parsed below its own version changes shape and the calls into
///         it stop binding. A bridged file whose receiving version equals the version of its
///         home tree reuses that tree; any other is parsed again at the receiving version, on
///         the worker team (<see cref="CompilationTrees" />). A net8.0 project beside a net10.0
///         one in the same family thus parses at C# 14, and a diagnostic names the projects that
///         build lower. Exact per-project versions inside one family would need compilations
///         that only bind (passed as compilation references), which is future work.
///     </para>
///     <para>
///         File-based apps and loose top-level-statements snippets build on their own and no
///         project references them, so they form one more plan, in the modern family, bound
///         against the modern base of their own <c>#:property TargetFramework</c> or else the
///         SDK's target, at their own language version. The projects an app names with
///         <c>#:project</c> (and only those) are bridged into that plan. The plan never raises a
///         family's version, nothing of it is bridged elsewhere, and Visual Basic files never
///         join it.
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
        /// <summary>
        ///     The C# language version every tree of the plan's compilation parses at; null for a
        ///     plan with no C# at all (Visual Basic only).
        /// </summary>
        public LanguageVersionDetection.LanguageVersionChoice? Version { get; internal set; }

        /// <summary>Whether this is the plan of the file-based apps and loose snippets, which no project references.</summary>
        public bool IsFileBasedApps { get; init; }

        /// <summary>The projects (or apps) of the plan whose own version is lower than <see cref="Version" />, by name, with that version.</summary>
        public IReadOnlyList<(string Name, LanguageVersionDetection.LanguageVersionChoice Version)> LowerProjects { get; internal set; } = [];

        public int FileCount => CSharpFiles.Count + VbFiles.Count;

        public int BridgeCount => BridgeCSharpFiles.Count + BridgeVbFiles.Count;
    }

    /// <summary>
    ///     A C# project whose references carry an extern alias (issue #157): its files are
    ///     analyzed in a compilation of their own, which references the project's assemblies with
    ///     the project's aliases and the rest of its family's compilation as a compilation
    ///     reference. Its files stay in the family's compilation too, so the other projects'
    ///     calls into it bind as before.
    /// </summary>
    internal sealed record AliasPlan(FamilyPlan Family, ExternAliases.ProjectAliases Project, List<string> CSharpFiles)
    {
        /// <summary>
        ///     The project directories of this plan's <c>&lt;ProjectReference Aliases&gt;</c>
        ///     items that another project of the family also references, so the binding
        ///     compilation joins the family's rest with the global alias, the way the build's
        ///     transitive reference does.
        /// </summary>
        public IReadOnlySet<string> FamilySharedReferences { get; internal set; } = ImmutableHashSet<string>.Empty;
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
        /// <summary>The version <paramref name="file" /> parses at: its home plan's (null for Visual Basic and for files outside every plan).</summary>
        internal LanguageVersionDetection.LanguageVersionChoice? ParseVersion(string file)
            => HomeByFile.TryGetValue(file, out var home) ? home.Version : null;

        /// <summary>The version the implicit-usings tree of a single-family tree parses at, so it never differs from the trees beside it.</summary>
        internal LanguageVersionDetection.LanguageVersionChoice? SingleVersion => Families.Count == 1 ? Families[0].Version : null;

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

            return OwnerOf(path) is not { } owner || owner.Kind == family.Kind;
        }

        /// <summary>Whether the family compiles against the restore output of the project in <paramref name="projectDirectory" />.</summary>
        internal bool OffersProject(FamilyPlan family, string projectDirectory)
            => IsSingleFamily || !FamilyByProjectDirectory.TryGetValue(projectDirectory, out var owner) || owner.Kind == family.Kind;

        /// <summary>
        ///     Per family kind, the simple names a project analyzed in that family references
        ///     by a hint path whose file is absent (issue #181): an unrestored legacy
        ///     project's package assembly, which a sibling project's restore output of the
        ///     same simple name can bind against although the sibling was analyzed in
        ///     another family. Scoped to the families that actually miss the file and to the
        ///     names they miss: a family with a copy of its own is never lent another
        ///     family's (<see cref="RestoreOffersFor" />), and a whole project's closure never
        ///     crosses (issues #72 and #82 keep their per-project answers elsewhere).
        /// </summary>
        internal IReadOnlyDictionary<FamilyKind, IReadOnlySet<string>> CrossFamilyAssemblyNamesByKind { get; init; } = new Dictionary<FamilyKind, IReadOnlySet<string>>();

        /// <summary>
        ///     The restore assemblies the family compiles against: those of its own projects and,
        ///     for a name in <see cref="CrossFamilyAssemblyNamesByKind" /> that neither they nor
        ///     <paramref name="references" /> have, the other families' copies. Ask once the
        ///     family's build output is in <paramref name="references" />.
        /// </summary>
        internal IReadOnlyList<string> RestoreOffersFor(FamilyPlan family, string root, CompilationReferenceSet references)
        {
            var offersByProject = NuGetRestoreCache.GetReferenceOffersByProject(root);
            var offers = offersByProject.Where(project => OffersProject(family, project.ProjectDirectory)).SelectMany(project => project.Paths).ToList();
            if (!CrossFamilyAssemblyNamesByKind.TryGetValue(family.Kind, out var absentNames))
            {
                return offers;
            }

            var lentNames = absentNames.Where(name => !references.Holds(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            lentNames.ExceptWith(offers.Select(offer => Path.GetFileNameWithoutExtension(offer)));
            offers.AddRange(offersByProject
                .Where(project => !OffersProject(family, project.ProjectDirectory))
                .SelectMany(project => project.Paths)
                .Where(offer => lentNames.Contains(Path.GetFileNameWithoutExtension(offer))));
            return offers;
        }

        /// <summary>
        ///     The projects whose references carry an extern alias, each compiled on its own
        ///     (issue #157), in the order their first file comes. Empty on a tree without aliases,
        ///     whose compilations stay exactly what they were.
        /// </summary>
        internal IReadOnlyList<AliasPlan> AliasPlans { get; init; } = [];

        /// <summary>The C# files of each project an aliased <c>ProjectReference</c> names, by project directory.</summary>
        internal IReadOnlyDictionary<string, List<string>> AliasReferencedFiles { get; init; } = new Dictionary<string, List<string>>();

        /// <summary>
        ///     The project directories of the family's alias plans that another project of the
        ///     family also references. A plan whose rest compilation holds such a project's trees
        ///     replaces them with the project's binding compilation, so the signatures its own
        ///     extern aliases need resolve the way the build's reference to its assembly does.
        /// </summary>
        internal IReadOnlySet<string> AliasDirectoriesReferencedByFamily { get; init; } = ImmutableHashSet<string>.Empty;

        /// <summary>The full paths of the assembly files each project references, by project directory.</summary>
        internal IReadOnlyDictionary<string, IReadOnlySet<string>> FileReferencedPathsByProject { get; init; } = new Dictionary<string, IReadOnlySet<string>>();

        private IReadOnlyDictionary<string, AliasPlan>? _aliasPlanByDirectory;

        /// <summary>
        ///     Whether the family's shared compilation takes the assembly at <paramref name="path" />.
        ///     A file outside every alias plan's project directory always joins it. A file under
        ///     such a directory belongs to that project's compilation, and joins the family too
        ///     only when the project gives its simple name no alias other than <c>global</c> and
        ///     another project of the tree references that very file (its <c>HintPath</c> or
        ///     <c>Include</c> resolves to <paramref name="path" />), the way the build's reference
        ///     to that file does. Another file of the same name, such as the project's own build
        ///     output copy, stays with the project.
        /// </summary>
        internal bool OffersShared(string path)
        {
            if (AliasPlans.Count == 0 || AliasOwnerOf(path) is not { } owner)
            {
                return true;
            }

            var name = Path.GetFileNameWithoutExtension(path);
            if (owner.Project.ByAssemblyName.TryGetValue(name, out var aliases) && ExternAliases.IsNonGlobal(aliases))
            {
                return false;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }

            return FileReferencedPathsByProject.Any(entry => !SafeFileRead.PathComparer.Equals(entry.Key, owner.Project.ProjectDirectory) && entry.Value.Contains(fullPath));
        }

        /// <summary>Whether the compilation of <paramref name="plan" /> takes the assembly at <paramref name="path" />: not when it sits under another alias project's directory.</summary>
        internal bool OffersAliasPlan(AliasPlan plan, string path) => AliasOwnerOf(path) is not { } owner || ReferenceEquals(owner, plan);

        /// <summary>The alias plan of the nearest project directory above <paramref name="path" />, if that project has one.</summary>
        private AliasPlan? AliasOwnerOf(string path)
        {
            if (AliasPlans.Count == 0)
            {
                return null;
            }

            _aliasPlanByDirectory ??= AliasPlans.ToDictionary(plan => plan.Project.ProjectDirectory, SafeFileRead.PathComparer);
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
                if (_aliasPlanByDirectory.TryGetValue(directory, out var plan))
                {
                    return plan;
                }

                if (FamilyByProjectDirectory.ContainsKey(directory))
                {
                    return null;
                }
            }

            return null;
        }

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
        // The project file of each analyzed file's project, by project directory: the graph the
        // alias plans read to learn which of their aliased references another project also
        // references (a directory can hold the project file under any name).
        var projectFileByDirectory = new Dictionary<string, string>(SafeFileRead.PathComparer);
        // A library whose netstandard targets are all 2.1 or later: no .NET Framework project can reference it.
        var noNetFrameworkByFile = new bool[sourceFiles.Count];
        // What builds each C# file (issue #149): the version of its own project or app (null for
        // a file no project owns, and for Visual Basic), the project's name for the notes, and
        // the file-based app it is, if it is one: such a file is built on its own and is the
        // only kind of file that belongs to no family.
        var ownVersionByFile = new LanguageVersionDetection.LanguageVersionChoice?[sourceFiles.Count];
        var ownerNameByFile = new string?[sourceFiles.Count];
        var appByFile = new LanguageVersionDetection.FileBasedApp?[sourceFiles.Count];
        var rawCounts = new int[4];
        var familyTargets = new List<string>[4];
        for (var kind = 0; kind < familyTargets.Length; kind++)
        {
            familyTargets[kind] = [];
        }

        for (var index = 0; index < sourceFiles.Count; index++)
        {
            var file = sourceFiles[index];
            var isVisualBasic = Path.GetExtension(file).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase);
            var projectExtension = isVisualBasic ? ".vbproj" : ".csproj";
            if (!isVisualBasic && LanguageVersionDetection.FileBasedAppFor(root, file) is { } app)
            {
                appByFile[index] = app;
                ownVersionByFile[index] = app.Version;
                ownerNameByFile[index] = contextRoot is null ? Path.GetFileName(file) : Path.GetRelativePath(contextRoot, Path.GetFullPath(file));
                continue;
            }

            var projectTargets = TargetFrameworkDetection.ForFile(root, file, projectExtension);
            var targets = projectTargets.TargetFrameworks;
            if (projectTargets.ProjectFile is { } projectFile && contextRoot is not null)
            {
                var fullProjectFile = Path.GetFullPath(Path.Combine(contextRoot, projectFile));
                projectDirectoryByFile[index] = Path.GetDirectoryName(fullProjectFile);
                projectFileByDirectory.TryAdd(Path.GetDirectoryName(fullProjectFile)!, fullProjectFile);
            }
            else
            {
                projectDirectoryByFile[index] = null;
            }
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

            if (!isVisualBasic)
            {
                ownVersionByFile[index] = LanguageVersionDetection.OwnVersion(root, file);
                ownerNameByFile[index] = projectTargets.ProjectFile;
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
        var planOfKind = new Dictionary<FamilyKind, FamilyPlan>();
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
                if (appByFile[index] is null && rawKindByFile[index] == kind)
                {
                    (Path.GetExtension(sourceFiles[index]).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase) ? vbFiles : csharpFiles).Add(sourceFiles[index]);
                }
            }

            var moniker = FrameworkPreprocessorDefines.TrySelectRepresentative(familyTargets[(int)kind], out var familyRepresentative)
                ? familyRepresentative
                : hasRootRepresentative
                    ? rootRepresentative
                    : null;
            var plan = new FamilyPlan(kind, moniker, csharpFiles, vbFiles, [], []);
            families.Add(plan);
            planOfKind[kind] = plan;
            foreach (var file in csharpFiles.Concat(vbFiles))
            {
                homeByFile[file] = plan;
            }
        }

        // The bridge: a file also compiles, for call binding alone, into every other plan a
        // project could reference it from. Which families those are follows from the targets
        // its project declares, not from its representative alone: a library that targets
        // net48 and net8.0 is analyzed with net8.0 and still referenced by a net48 project, and
        // a netstandard library is referenced from every family. A modern project cannot
        // reference a net4x-only library, so no other cross-family bridging exists.
        if (families.Count > 1)
        {
            for (var index = 0; index < sourceFiles.Count; index++)
            {
                if (appByFile[index] is not null)
                {
                    continue;
                }

                var declared = declaredKindsByFile[index];
                var home = homeByFile[sourceFiles[index]];
                var isVisualBasic = Path.GetExtension(sourceFiles[index]).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase);
                foreach (var plan in families)
                {
                    if (ReferenceEquals(plan, home))
                    {
                        continue;
                    }

                    if (!(declared.Contains(plan.Kind) || declared.Contains(FamilyKind.NetStandard))
                        || (plan.Kind == FamilyKind.NetFramework && noNetFrameworkByFile[index]))
                    {
                        continue;
                    }

                    (isVisualBasic ? plan.BridgeVbFiles : plan.BridgeCSharpFiles).Add(sourceFiles[index]);
                }
            }
        }

        // The file-based apps and loose snippets: one plan of their own in the modern family,
        // against the modern base of the target their virtual projects build for. What an app
        // names with #:project is bridged into it, and only that.
        var appIndexes = Enumerable.Range(0, sourceFiles.Count).Where(index => appByFile[index] is not null).ToList();
        if (appIndexes.Count > 0)
        {
            var appTargets = new List<string>();
            var referencedDirectories = new HashSet<string>(SafeFileRead.PathComparer);
            foreach (var index in appIndexes)
            {
                var app = appByFile[index]!;
                appTargets.Add(FrameworkReferences.ClassifyTargetForPartition(app.TargetFramework) == FrameworkReferences.ReferencePackTargetFamily.ModernNet
                    ? app.TargetFramework
                    : string.Create(CultureInfo.InvariantCulture, $"net{FrameworkPreprocessorDefines.LatestModernNetMajor}.0"));
                referencedDirectories.UnionWith(app.ProjectDirectories);
            }

            var appPlan = new FamilyPlan(
                FamilyKind.ModernNet,
                FrameworkPreprocessorDefines.TrySelectRepresentative(appTargets, out var appRepresentative) ? appRepresentative : appTargets[0],
                appIndexes.Select(index => sourceFiles[index]).ToList(),
                [],
                [],
                [])
            {
                IsFileBasedApps = true
            };
            if (referencedDirectories.Count > 0)
            {
                for (var index = 0; index < sourceFiles.Count; index++)
                {
                    if (appByFile[index] is null && declaredKindsByFile[index] is not null
                        && !Path.GetExtension(sourceFiles[index]).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase)
                        && projectDirectoryByFile[index] is { } projectDirectory && referencedDirectories.Contains(projectDirectory))
                    {
                        appPlan.BridgeCSharpFiles.Add(sourceFiles[index]);
                    }
                }
            }

            families.Add(appPlan);
            foreach (var index in appIndexes)
            {
                homeByFile[sourceFiles[index]] = appPlan;
            }
        }

        AssignVersions(root, sourceFiles, families, ownVersionByFile, ownerNameByFile, diagnostics);

        var isSingleFamily = families.Count <= 1
            && (families.Count == 0 || (!families[0].IsFileBasedApps && families[0].Kind == rootKind && OrdinalEquals(families[0].Moniker, hasRootRepresentative ? rootRepresentative : null)));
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

        var (aliasPlans, aliasReferencedFiles, aliasDirectoriesReferencedByFamily) = PlanAliasProjects(root, sourceFiles, appByFile, projectDirectoryByFile, projectFileByDirectory, homeByFile, diagnostics);

        static IReadOnlyDictionary<FamilyKind, IReadOnlySet<string>> CrossFamilyNamesByKind(
            string? root, bool isSingleFamily, IReadOnlyDictionary<string, FamilyPlan> familyByProjectDirectory)
        {
            if (isSingleFamily)
            {
                return new Dictionary<FamilyKind, IReadOnlySet<string>>();
            }

            var byKind = new Dictionary<FamilyKind, HashSet<string>>();
            foreach (var missing in PackageUrlResolver.MissingHintPathReferences(root))
            {
                // Only a project the partition analyzed has a family to offer into; a
                // project file with no sources in the tree misses nothing it compiles.
                if (familyByProjectDirectory.TryGetValue(missing.ProjectDirectory, out var family))
                {
                    if (!byKind.TryGetValue(family.Kind, out var names))
                    {
                        names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        byKind[family.Kind] = names;
                    }

                    names.Add(missing.SimpleName);
                }
            }

            return byKind.ToDictionary(entry => entry.Key, entry => (IReadOnlySet<string>)entry.Value);
        }
        return new PartitionPlan(families, isSingleFamily, homeByFile, diagnostics, familyByProjectDirectory)
        {
            AliasPlans = aliasPlans,
            AliasReferencedFiles = aliasReferencedFiles,
            AliasDirectoriesReferencedByFamily = aliasDirectoriesReferencedByFamily,
            FileReferencedPathsByProject = ExternAliases.FileReferencedPathsByProject(root),
            CrossFamilyAssemblyNamesByKind = CrossFamilyNamesByKind(root, isSingleFamily, familyByProjectDirectory)
        };
    }

    /// <summary>
    ///     The alias plans (issue #157): one per C# project whose references carry an extern
    ///     alias other than <c>global</c>, holding the project's files in file order. Roslyn
    ///     merges two references of one identity and unions their aliases, so one compilation
    ///     cannot give a package an alias in one project and none in another, nor keep an
    ///     aliased DLL in one project from making a type ambiguous in the next. The projects
    ///     without aliases keep the family's compilation, unchanged.
    /// </summary>
    private static (List<AliasPlan> Plans, Dictionary<string, List<string>> ReferencedFiles, IReadOnlySet<string> AliasDirectoriesReferencedByFamily) PlanAliasProjects(
        string? root,
        IReadOnlyList<string> sourceFiles,
        LanguageVersionDetection.FileBasedApp?[] appByFile,
        string?[] projectDirectoryByFile,
        IReadOnlyDictionary<string, string> projectFileByDirectory,
        Dictionary<string, FamilyPlan> homeByFile,
        List<string> diagnostics)
    {
        var plans = new List<AliasPlan>();
        var referencedFiles = new Dictionary<string, List<string>>(SafeFileRead.PathComparer);
        var projects = ExternAliases.ForTree(root).Projects;
        if (projects.Count == 0)
        {
            return (plans, referencedFiles, ImmutableHashSet<string>.Empty);
        }

        var byDirectory = new Dictionary<string, ExternAliases.ProjectAliases>(SafeFileRead.PathComparer);
        foreach (var project in projects)
        {
            byDirectory.TryAdd(project.ProjectDirectory, project);
            foreach (var reference in project.ProjectReferences)
            {
                referencedFiles.TryAdd(reference.ProjectDirectory, []);
            }
        }

        var planByDirectory = new Dictionary<string, AliasPlan>(SafeFileRead.PathComparer);
        for (var index = 0; index < sourceFiles.Count; index++)
        {
            var file = sourceFiles[index];
            if (appByFile[index] is not null
                || projectDirectoryByFile[index] is not { } projectDirectory
                || Path.GetExtension(file).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (referencedFiles.TryGetValue(projectDirectory, out var referenced))
            {
                referenced.Add(file);
            }

            if (!byDirectory.TryGetValue(projectDirectory, out var aliases) || !homeByFile.TryGetValue(file, out var family))
            {
                continue;
            }

            if (!planByDirectory.TryGetValue(projectDirectory, out var plan))
            {
                plan = new AliasPlan(family, aliases, []);
                planByDirectory[projectDirectory] = plan;
                plans.Add(plan);
            }

            plan.CSharpFiles.Add(file);
        }

        if (plans.Count > 0)
        {
            string? contextRoot = null;
            try
            {
                contextRoot = root is null ? null : TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(root));
            }
            catch (ArgumentException)
            {
            }

            var shown = plans.Take(10).Select(plan =>
            {
                var name = contextRoot is null ? Path.GetFileName(plan.Project.ProjectFile) : Path.GetRelativePath(contextRoot, plan.Project.ProjectFile).Replace('\\', '/');
                return $"{name} ({string.Join(", ", plan.Project.AliasNames)})";
            });
            diagnostics.Add(string.Create(CultureInfo.InvariantCulture,
                $"{plans.Count} project(s) give references an extern alias, so each compiles on its own with its references aliased as its build aliases them, against the other projects of its family as a compilation reference: {string.Join(", ", shown)}{(plans.Count > 10 ? ", ..." : string.Empty)}."));
        }

        // Which aliased references another project of the family also references: those bindings
        // join the family's rest with the global alias, as the build's transitive reference does.
        // An alias plan whose project another family project references is marked the same way,
        // whether or not the referencing project gives it an alias of its own.
        var referenceTargets = ExternAliases.ProjectReferenceTargets(root);
        var aliasDirectoriesReferencedByFamily = ImmutableHashSet<string>.Empty.WithComparer(SafeFileRead.PathComparer);
        foreach (var plan in plans)
        {
            if (projectFileByDirectory.Any(entry => !SafeFileRead.PathComparer.Equals(entry.Value, plan.Project.ProjectFile)
                                                    && referenceTargets.TryGetValue(entry.Value, out var familyTargets)
                                                    && familyTargets.Contains(plan.Project.ProjectFile)))
            {
                aliasDirectoriesReferencedByFamily = aliasDirectoriesReferencedByFamily.Add(plan.Project.ProjectDirectory);
            }

            var shared = ImmutableHashSet<string>.Empty.WithComparer(SafeFileRead.PathComparer);
            foreach (var reference in plan.Project.ProjectReferences)
            {
                var sharedByAnother = projectFileByDirectory.Any(entry => !SafeFileRead.PathComparer.Equals(entry.Value, plan.Project.ProjectFile)
                                                                          && !plan.Project.ProjectReferences.Any(other => SafeFileRead.PathComparer.Equals(other.ProjectDirectory, entry.Key))
                                                                          && referenceTargets.TryGetValue(entry.Value, out var targets)
                                                                          && targets.Contains(reference.ProjectFile));
                if (sharedByAnother)
                {
                    shared = shared.Add(reference.ProjectDirectory);
                }
            }

            plan.FamilySharedReferences = shared;
        }

        return (plans, referencedFiles, aliasDirectoriesReferencedByFamily);
    }

    /// <summary>
    ///     Sets each plan's language version (issue #149): the highest of the own versions of the
    ///     files it analyzes and of the files bridged into it, so no tree parses below its own
    ///     project's version. A plan whose C# files belong to no project follows the tree's
    ///     representative. A plan whose projects build lower than its version gets the note that
    ///     names them.
    /// </summary>
    private static void AssignVersions(
        string? root,
        IReadOnlyList<string> sourceFiles,
        List<FamilyPlan> families,
        LanguageVersionDetection.LanguageVersionChoice?[] ownVersionByFile,
        string?[] ownerNameByFile,
        List<string> diagnostics)
    {
        var indexByFile = new Dictionary<string, int>(SafeFileRead.PathComparer);
        for (var index = 0; index < sourceFiles.Count; index++)
        {
            indexByFile.TryAdd(sourceFiles[index], index);
        }

        foreach (var plan in families)
        {
            var csharp = plan.CSharpFiles.Concat(plan.BridgeCSharpFiles).ToList();
            if (csharp.Count == 0)
            {
                continue;
            }

            LanguageVersionDetection.LanguageVersionChoice? best = null;
            foreach (var file in csharp)
            {
                if (ownVersionByFile[indexByFile[file]] is { } own && (best is null || own.CompareTo(best.Value) > 0))
                {
                    best = own;
                }
            }

            plan.Version = best ?? LanguageVersionDetection.ForRoot(root).Choice;
            var lower = new SortedDictionary<string, LanguageVersionDetection.LanguageVersionChoice>(StringComparer.Ordinal);
            foreach (var file in csharp)
            {
                var index = indexByFile[file];
                if (ownVersionByFile[index] is { } own && own.CompareTo(plan.Version.Value) < 0 && ownerNameByFile[index] is { } name)
                {
                    lower[name] = own;
                }
            }

            plan.LowerProjects = lower.Select(entry => (entry.Key, entry.Value)).ToList();
        }

        foreach (var plan in families.Where(plan => plan.LowerProjects.Count > 0))
        {
            var shown = plan.LowerProjects.Take(5).Select(project => $"{project.Name} ({project.Version.DisplayName})");
            var more = plan.LowerProjects.Count > 5 ? ", ..." : string.Empty;
            var label = plan.IsFileBasedApps ? "the plan of the file-based apps" : $"the '{plan.Moniker ?? "<none>"}' family";
            diagnostics.Add(string.Create(CultureInfo.InvariantCulture,
                $"In {label} every tree parses at {plan.Version!.Value.DisplayName}, the highest C# language version of the projects it analyzes or binds against, because Roslyn rejects one compilation whose syntax trees carry different language versions. The projects that build at a lower version parse at {plan.Version.Value.DisplayName} too, so a construct that binds differently under the newer version binds the newer way in them: {string.Join(", ", shown)}{more}."));
        }
    }

    /// <summary>
    ///     The syntax trees of each plan's C# compilation (issue #149). A plan's own files
    ///     contribute the trees they were parsed into, at the plan's version by construction. A
    ///     bridged file contributes its home tree when that parsed at the plan's version, else
    ///     its text parsed again at the plan's version, which is never lower than the version
    ///     of the file's own project. The re-parses of one plan run on the worker team and land
    ///     by index, so the tree order stays the one a plan always had: the implicit-usings
    ///     tree, the plan's files, then its bridge files. A re-parse is made once and shared
    ///     by every plan of that version.
    /// </summary>
    internal sealed class CompilationTrees(IReadOnlyDictionary<string, CSharpSyntaxTree> keptByPath, CSharpSyntaxTree? implicitUsingsTree)
    {
        private readonly Dictionary<(string Path, LanguageVersion Version), CSharpSyntaxTree> _bridged = new();

        /// <summary>The trees of <paramref name="plan" />'s compilation: implicit usings, its own files, then its bridge files, each at the plan's version.</summary>
        public List<CSharpSyntaxTree> For(FamilyPlan plan)
        {
            var home = new List<CSharpSyntaxTree>();
            foreach (var file in plan.CSharpFiles.Concat(plan.BridgeCSharpFiles))
            {
                if (keptByPath.TryGetValue(file, out var tree))
                {
                    home.Add(tree);
                }
            }

            var trees = new List<CSharpSyntaxTree>(home.Count + 1);
            if (plan.Version is not { } choice)
            {
                // No C# of its own and nothing bridged: the trees (none) need no version.
                return trees;
            }

            var version = choice.Version;
            if (implicitUsingsTree is not null)
            {
                trees.Add(CSharpSourceParser.AtLanguageVersion(implicitUsingsTree, version));
            }

            var parsed = new CSharpSyntaxTree?[home.Count];
            var pending = new List<int>();
            for (var index = 0; index < home.Count; index++)
            {
                if (((CSharpParseOptions)home[index].Options).SpecifiedLanguageVersion == version)
                {
                    parsed[index] = home[index];
                }
                else if (_bridged.TryGetValue((home[index].FilePath, version), out var again))
                {
                    parsed[index] = again;
                }
                else
                {
                    pending.Add(index);
                }
            }

            if (pending.Count > 0)
            {
                DedicatedStack.ForEach("Dosai bridge reparse", Math.Max(1, Dosai.MaxSymbolAnalysisWorkers), pending.Count,
                    item => parsed[pending[item]] = CSharpSourceParser.AtLanguageVersion(home[pending[item]], version));
                foreach (var index in pending)
                {
                    _bridged[(home[index].FilePath, version)] = parsed[index]!;
                }
            }

            trees.AddRange(parsed!);
            return trees;
        }
    }

    private static bool OrdinalEquals(string? left, string? right) => (left is null && right is null) || string.Equals(left, right, StringComparison.Ordinal);

    /// <summary>
    ///     The mixed-tree note: which plans the tree holds, how many files each analyzes and at
    ///     which C# language version, and which plans a library's files also compile into so
    ///     calls into them bind.
    /// </summary>
    private static string Describe(string? root, IReadOnlyList<FamilyPlan> plans, string? rootRepresentative)
    {
        var projectPlans = plans.Where(plan => !plan.IsFileBasedApps).ToList();
        var appPlan = plans.FirstOrDefault(plan => plan.IsFileBasedApps);

        // Each plan is labelled with its own moniker and version.
        string Label(FamilyPlan plan)
        {
            var version = plan.Version is { } choice ? $", {choice.DisplayName}" : string.Empty;
            var moniker = plan.Moniker ?? "<none>";
            var count = plan.FileCount.ToString(CultureInfo.InvariantCulture);
            return plan.IsFileBasedApps
                ? $"file-based apps '{moniker}' ({count} file(s), modern .NET packs{version})"
                : plan.Kind switch
                {
                    FamilyKind.ModernNet => $"'{moniker}' ({count} file(s), modern .NET packs{version})",
                    FamilyKind.NetFramework => $"'{moniker}' ({count} file(s), {BaseLabel(root, plan, ".NET Framework reference assemblies")}{version})",
                    FamilyKind.NetStandard => $"'{moniker}' ({count} file(s), {BaseLabel(root, plan, "netstandard reference assemblies")}{version})",
                    _ => $"'{moniker}' ({count} file(s), Dosai's own runtime: the target has no reference pack{version})"
                };
        }

        var parts = plans.Select(Label).ToList();
        var bridgeReceivers = projectPlans.Where(plan => plan.BridgeCount > 0)
            .Select(plan => $"'{plan.Moniker ?? "<none>"}' ({plan.BridgeCount.ToString(CultureInfo.InvariantCulture)} file(s))").ToList();
        var bridgeNote = bridgeReceivers.Count == 0
            ? string.Empty
            : $" Files of libraries that several families reference (netstandard projects, and projects that declare targets of more than one family) are analyzed in their own family and also compile into {string.Join(", ", bridgeReceivers)} so calls into them bind; a call whose signature needs a package no restore output supplies stays unresolved there, so restore the projects for the most accurate binding.";
        if (appPlan is { BridgeCount: > 0 })
        {
            bridgeNote += string.Create(CultureInfo.InvariantCulture, $" The projects the file-based apps name with #:project ({appPlan.BridgeCount} file(s)) also compile into the apps' plan so calls into them bind.");
        }

        if (projectPlans.Count <= 1 && appPlan is not null)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"File-based apps and loose top-level-statements snippets build on their own, against the modern .NET packs of their own target, apart from the projects; source analysis compiles them separately: {string.Join(", ", parts)}.{bridgeNote} (Metadata.ProjectGuardTargetFrameworks lists every project's target; the root's representative target is '{rootRepresentative ?? "<none>"}'.)");
        }

        return plans.Count == 1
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
