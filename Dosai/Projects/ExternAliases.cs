using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Depscan.Infrastructure;
using Depscan.References;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Depscan.Projects;

/// <summary>
///     The extern aliases a tree's C# projects give their references (issue #157), read the way
///     the build reads them: the <c>aliases</c> a project's <c>project.assets.json</c> writes on
///     a package's compile assets, and the <c>Aliases</c> metadata of the project's
///     <c>&lt;PackageReference&gt;</c>, <c>&lt;Reference&gt;</c> and <c>&lt;ProjectReference&gt;</c>
///     items, read through <see cref="MsBuildImports" /> so an item set in an imported file or a
///     <c>Directory.Build</c> file counts.
/// </summary>
/// <remarks>
///     <para>
///         An alias belongs to a project, not to an assembly: two projects can reference one
///         package, one under an alias and one without. A project whose references carry an alias
///         other than <c>global</c> therefore compiles on its own (<see cref="SourceFamilies" />),
///         with its own references aliased by assembly simple name.
///     </para>
///     <para>
///         Aliases that a custom target sets on <c>ReferencePath</c> items exist only when MSBuild
///         runs the target, which Dosai does not do. They are named in the diagnostic about extern
///         alias directives that no reference carries, and nothing else.
///     </para>
/// </remarks>
internal static partial class ExternAliases
{
    /// <summary>The words that mark the diagnostic of <see cref="UnappliedDiagnostic" />.</summary>
    internal const string UnappliedMarker = "extern alias directive(s) name an alias that no reference of their project carries";

    /// <summary>The alias every reference carries unless its project says otherwise.</summary>
    internal const string GlobalAlias = "global";

    /// <summary>A project reference whose <c>Aliases</c> name more than <c>global</c>.</summary>
    internal sealed record ProjectReferenceAlias(string ProjectDirectory, string ProjectFile, string AssemblyName, ImmutableArray<string> Aliases);

    /// <summary>
    ///     One C# project's aliases: by referenced assembly simple name, and per referenced
    ///     project. <see cref="AssemblyName" /> is the name the project builds
    ///     (<c>&lt;AssemblyName&gt;</c>, else its file name), which the project's own
    ///     compilation carries so a friend declaration keeps granting it access.
    /// </summary>
    internal sealed record ProjectAliases(
        string ProjectDirectory,
        string ProjectFile,
        string AssemblyName,
        IReadOnlyDictionary<string, ImmutableArray<string>> ByAssemblyName,
        IReadOnlyList<ProjectReferenceAlias> ProjectReferences)
    {
        /// <summary>Whether any reference of the project carries an alias other than <c>global</c>, so the project needs a compilation of its own.</summary>
        public bool NeedsOwnCompilation => ByAssemblyName.Values.Any(IsNonGlobal) || ProjectReferences.Count > 0;

        /// <summary>Every alias other than <c>global</c> the project's references carry, ordinal order.</summary>
        public IEnumerable<string> AliasNames => ByAssemblyName.Values.SelectMany(aliases => aliases)
            .Concat(ProjectReferences.SelectMany(reference => reference.Aliases))
            .Where(alias => !alias.Equals(GlobalAlias, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
    }

    /// <summary>An alias a custom target sets on <c>ReferencePath</c>: the project file (relative to the root), the alias, and the file the target's condition names, if any.</summary>
    internal sealed record TargetAlias(string Project, string Alias, string? File);

    /// <summary>The tree's aliases: the projects that give any (path order), the aliases only a target sets, and the assembly files every project references.</summary>
    internal sealed record TreeAliases(
        IReadOnlyList<ProjectAliases> Projects,
        IReadOnlyList<TargetAlias> TargetAliases,
        IReadOnlyDictionary<string, IReadOnlySet<string>> FileReferencedPathsByProject)
    {
        public static readonly TreeAliases Empty = new([], [], new Dictionary<string, IReadOnlySet<string>>(SafeFileRead.PathComparer));
    }

    private static readonly ConcurrentDictionary<string, TreeAliases> ByRoot = new(SafeFileRead.PathComparer);

    /// <summary>Forgets every per-root result; the MCP server calls it before each tool call.</summary>
    internal static void ResetCache()
    {
        ByRoot.Clear();
        ReferenceTargetsByRoot.Clear();
    }

    /// <summary>The aliases of the projects under <paramref name="root" />, read once per root.</summary>
    internal static TreeAliases ForTree(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return TreeAliases.Empty;
        }

        string contextRoot;
        try
        {
            contextRoot = TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(root));
        }
        catch (ArgumentException)
        {
            return TreeAliases.Empty;
        }

        return ByRoot.GetOrAdd(RestoreOutputFiles.CacheKey(contextRoot), static (_, root) => Read(root), contextRoot);
    }

    /// <summary>
    ///     The full paths of the assembly files every project of the tree references (a
    ///     <c>&lt;Reference&gt;</c> whose <c>HintPath</c> or <c>Include</c> names a DLL, relative to
    ///     the project's directory as MSBuild resolves it), by referencing project directory. A
    ///     path that uses an MSBuild property is not evaluated and is left out. A file-referenced
    ///     assembly belongs to no package closure, so a project outside the aliased one that
    ///     references the same file binds against the family's copy of it.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> FileReferencedPathsByProject(string? root) => ForTree(root).FileReferencedPathsByProject;

    /// <summary>The aliases of one <c>Aliases</c> value: comma-separated, trimmed, duplicates and unevaluated properties left out.</summary>
    internal static ImmutableArray<string> Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains("$(", StringComparison.Ordinal) || value.Contains("%(", StringComparison.Ordinal))
        {
            return [];
        }

        var aliases = ImmutableArray.CreateBuilder<string>();
        foreach (var part in value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IsIdentifier(part) && !aliases.Contains(part))
            {
                aliases.Add(part);
            }
        }

        return aliases.ToImmutable();
    }

    internal static bool IsNonGlobal(ImmutableArray<string> aliases) => aliases.Any(alias => !alias.Equals(GlobalAlias, StringComparison.Ordinal));

    private static bool IsIdentifier(string value)
    {
        if (value.Length == 0 || !(char.IsLetter(value[0]) || value[0] == '_'))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!(char.IsLetterOrDigit(character) || character == '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static TreeAliases Read(string root)
    {
        var assetsAliases = new Dictionary<string, IReadOnlyDictionary<string, ImmutableArray<string>>>(SafeFileRead.PathComparer);
        foreach (var (projectDirectory, aliases) in NuGetRestoreCache.GetCompileAliasesByProject(root))
        {
            assetsAliases.TryAdd(projectDirectory, aliases);
        }

        var projects = new List<ProjectAliases>();
        var targetAliases = new List<TargetAlias>();
        var fileReferencedPathsByProject = new Dictionary<string, IReadOnlySet<string>>(SafeFileRead.PathComparer);
        List<string> projectFiles;
        try
        {
            projectFiles = SafeFileRead.EnumerateTreeFiles(root, "*.csproj")
                .Where(file => !MsBuildImports.IsUnderBuildDirectory(root, file))
                .Select(Path.GetFullPath)
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return TreeAliases.Empty;
        }

        foreach (var projectFile in projectFiles)
        {
            var projectDirectory = Path.GetDirectoryName(projectFile)!;
            var byName = new Dictionary<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase);
            var projectReferences = new List<ProjectReferenceAlias>();
            var fileReferences = new HashSet<string>(SafeFileRead.PathComparer);
            if (SafeFileRead.TryReadAllText(projectFile, out var content))
            {
                var segments = MsBuildImports.ExpandProject(root, projectDirectory, projectFile, content);
                if (segments.Any(segment => segment.Content.Contains("Aliases", StringComparison.OrdinalIgnoreCase)))
                {
                    ReadItems(root, projectFile, segments, byName, projectReferences, targetAliases);
                }

                if (segments.Any(segment => segment.Content.Contains("Reference", StringComparison.OrdinalIgnoreCase)))
                {
                    CollectFileReferences(projectDirectory, segments, fileReferences);
                }
            }

            fileReferencedPathsByProject[projectDirectory] = fileReferences;

            // The restore output names the assemblies a package reference brings, which the item
            // alone cannot: it wins for every assembly it names.
            if (assetsAliases.TryGetValue(projectDirectory, out var fromAssets))
            {
                foreach (var (name, aliases) in fromAssets)
                {
                    byName[name] = aliases;
                }
            }

            if (byName.Count > 0 || projectReferences.Count > 0)
            {
                var project = new ProjectAliases(projectDirectory, projectFile, AssemblyNameOf(root, projectFile), byName, projectReferences);
                if (project.NeedsOwnCompilation)
                {
                    projects.Add(project);
                }
            }
        }

        return new TreeAliases(projects, targetAliases, fileReferencedPathsByProject);
    }

    /// <summary>The full paths of the assembly files a project references, through its <c>&lt;Reference&gt;</c> items.</summary>
    private static void CollectFileReferences(string projectDirectory, IReadOnlyList<MsBuildImports.MsBuildFileSegment> segments, HashSet<string> fileReferences)
    {
        foreach (var (_, match, _) in MsBuildImports.Items(segments, "Reference"))
        {
            var attributes = MsBuildImports.Attributes(match);
            foreach (var value in new[] { attributes.GetValueOrDefault("HintPath") ?? ChildValue(match, "HintPath"), attributes.GetValueOrDefault("Include") })
            {
                if (ReferencedFilePath(projectDirectory, value) is { } path)
                {
                    fileReferences.Add(path);
                }
            }
        }
    }

    /// <summary>The full path of a referenced assembly file, relative to the project directory, or null when the value names no DLL or uses an MSBuild property.</summary>
    private static string? ReferencedFilePath(string projectDirectory, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !IsAssemblyFile(value.Trim()) || value.Contains("$(", StringComparison.Ordinal) || value.Contains("%(", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(Path.Combine(projectDirectory, value.Trim().Replace('\\', '/')));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, ImmutableHashSet<string>>> ReferenceTargetsByRoot = new(SafeFileRead.PathComparer);

    /// <summary>
    ///     Every C# project's <c>&lt;ProjectReference&gt;</c> targets, by project file, read the
    ///     way the alias reader reads its aliased subset: through <see cref="MsBuildImports" />
    ///     so an item set in an imported file counts. A plan whose referenced project another
    ///     project of the family also references gives that project's compilation a global
    ///     reference to it, as the build's transitive reference does.
    /// </summary>
    internal static IReadOnlyDictionary<string, ImmutableHashSet<string>> ProjectReferenceTargets(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return new Dictionary<string, ImmutableHashSet<string>>(SafeFileRead.PathComparer);
        }

        string contextRoot;
        try
        {
            contextRoot = TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(root));
        }
        catch (ArgumentException)
        {
            return new Dictionary<string, ImmutableHashSet<string>>(SafeFileRead.PathComparer);
        }

        return ReferenceTargetsByRoot.GetOrAdd(contextRoot, ReadReferenceTargets);
    }

    private static IReadOnlyDictionary<string, ImmutableHashSet<string>> ReadReferenceTargets(string root)
    {
        var targets = new Dictionary<string, ImmutableHashSet<string>>(SafeFileRead.PathComparer);
        List<string> projectFiles;
        try
        {
            projectFiles = SafeFileRead.EnumerateTreeFiles(root, "*.csproj")
                .Where(file => !MsBuildImports.IsUnderBuildDirectory(root, file))
                .Select(Path.GetFullPath)
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return targets;
        }

        foreach (var projectFile in projectFiles)
        {
            var set = ImmutableHashSet<string>.Empty.WithComparer(SafeFileRead.PathComparer);
            if (SafeFileRead.TryReadAllText(projectFile, out var content)
                && MsBuildImports.ExpandProject(root, Path.GetDirectoryName(projectFile)!, projectFile, content) is var segments
                && segments.Any(segment => segment.Content.Contains("ProjectReference", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var (file, match, _) in MsBuildImports.Items(segments, "ProjectReference"))
                {
                    var include = MsBuildImports.Attributes(match).GetValueOrDefault("Include");
                    if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal) || include.Contains('*', StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string referenced;
                    try
                    {
                        referenced = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, include.Trim().Replace('\\', '/')));
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                    {
                        continue;
                    }

                    if (SafeFileRead.IsWithinRoot(referenced, root) && File.Exists(referenced))
                    {
                        set = set.Add(referenced);
                    }
                }
            }

            targets[projectFile] = set;
        }

        return targets;
    }

    private static void ReadItems(
        string root,
        string projectFile,
        IReadOnlyList<MsBuildImports.MsBuildFileSegment> segments,
        Dictionary<string, ImmutableArray<string>> byName,
        List<ProjectReferenceAlias> projectReferences,
        List<TargetAlias> targetAliases)
    {
        foreach (var (_, match, _) in MsBuildImports.Items(segments, "PackageReference"))
        {
            var attributes = MsBuildImports.Attributes(match);
            var id = attributes.GetValueOrDefault("Include") ?? attributes.GetValueOrDefault("Update");
            var aliases = AliasesOf(attributes, match);
            if (!string.IsNullOrWhiteSpace(id) && aliases.Length > 0)
            {
                // A package's assembly is named after the package far more often than not; the
                // restore output replaces this guess with the asset names it lists.
                byName[id.Trim()] = aliases;
            }
        }

        foreach (var (_, match, _) in MsBuildImports.Items(segments, "Reference"))
        {
            var attributes = MsBuildImports.Attributes(match);
            var aliases = AliasesOf(attributes, match);
            if (aliases.Length == 0)
            {
                continue;
            }

            var include = attributes.GetValueOrDefault("Include")?.Trim();
            var hintPath = attributes.GetValueOrDefault("HintPath") ?? ChildValue(match, "HintPath");
            foreach (var name in new[] { include is null || IsAssemblyFile(include) ? null : include.Split(',', 2)[0].Trim(), FileSimpleName(include), FileSimpleName(hintPath) })
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    byName[name] = aliases;
                }
            }
        }

        foreach (var (file, match, _) in MsBuildImports.Items(segments, "ProjectReference"))
        {
            var attributes = MsBuildImports.Attributes(match);
            var aliases = AliasesOf(attributes, match);
            var include = attributes.GetValueOrDefault("Include");
            if (!IsNonGlobal(aliases) || string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal) || include.Contains('*', StringComparison.Ordinal))
            {
                continue;
            }

            string referenced;
            try
            {
                referenced = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, include.Trim().Replace('\\', '/')));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                continue;
            }

            if (!SafeFileRead.IsWithinRoot(referenced, root) || !File.Exists(referenced))
            {
                continue;
            }

            projectReferences.Add(new ProjectReferenceAlias(Path.GetDirectoryName(referenced)!, referenced, AssemblyNameOf(root, referenced), aliases));
        }

        foreach (var (_, match, _) in MsBuildImports.Items(segments, "ReferencePath"))
        {
            var attributes = MsBuildImports.Attributes(match);
            var aliases = AliasesOf(attributes, match);
            if (!IsNonGlobal(aliases))
            {
                continue;
            }

            var condition = attributes.GetValueOrDefault("Condition");
            var named = condition is null ? null : ConditionFileName().Match(condition) is { Success: true } conditionMatch ? conditionMatch.Groups[1].Value : null;
            named ??= FileSimpleName(attributes.GetValueOrDefault("Include"));
            foreach (var alias in aliases.Where(alias => !alias.Equals(GlobalAlias, StringComparison.Ordinal)))
            {
                targetAliases.Add(new TargetAlias(Path.GetRelativePath(root, projectFile).Replace('\\', '/'), alias, named));
            }
        }
    }

    private static ImmutableArray<string> AliasesOf(Dictionary<string, string> attributes, Match match) =>
        Parse(attributes.GetValueOrDefault("Aliases") ?? ChildValue(match, "Aliases"));

    internal static string? ChildValue(Match item, string name)
    {
        if (!item.Groups[2].Success || item.Groups[2].Value.Length == 0)
        {
            return null;
        }

        foreach (Match child in ChildElement().Matches(item.Groups[2].Value))
        {
            if (child.Groups[1].Value.Equals(name, StringComparison.OrdinalIgnoreCase) && child.Groups[3].Value.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return child.Groups[2].Value.Trim();
            }
        }

        return null;
    }

    private static bool IsAssemblyFile(string value) =>
        value.EndsWith(Constants.AssemblyExtension, StringComparison.OrdinalIgnoreCase) || value.EndsWith(Constants.ExeExtension, StringComparison.OrdinalIgnoreCase);

    private static string? FileSimpleName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsAssemblyFile(path.Trim()))
        {
            return null;
        }

        var name = path.Trim().Replace('\\', '/').Split('/')[^1];
        return name[..name.LastIndexOf('.')];
    }

    /// <summary>The assembly name a project builds: its <c>&lt;AssemblyName&gt;</c>, else its file name.</summary>
    private static string AssemblyNameOf(string root, string projectFile)
    {
        var fallback = Path.GetFileNameWithoutExtension(projectFile);
        if (!SafeFileRead.TryReadAllText(projectFile, out var content))
        {
            return fallback;
        }

        var value = MsBuildImports.PropertyValue(root, Path.GetDirectoryName(projectFile)!, projectFile, content, "AssemblyName");
        return string.IsNullOrWhiteSpace(value) || value.Contains("$(", StringComparison.Ordinal) ? fallback : value;
    }

    /// <summary>
    ///     The extern alias directives of the analyzed files whose alias no reference of their
    ///     compilation carries (the build's CS0430), as one diagnostic naming each alias with its
    ///     project, or null when every directive's alias is carried. An alias a custom target
    ///     sets on <c>ReferencePath</c> is named as such. The check is syntactic plus a lookup of
    ///     the compilation's reference aliases: it binds nothing.
    /// </summary>
    internal static string? UnappliedDiagnostic(string root, IEnumerable<(SyntaxTree Tree, Compilation Home)> analyzed)
    {
        var carriedByCompilation = new Dictionary<Compilation, HashSet<string>>(ReferenceEqualityComparer.Instance);
        var missing = new SortedSet<(string Alias, string Project)>();
        var directives = 0;
        foreach (var (tree, home) in analyzed)
        {
            if (tree.GetRoot() is not CompilationUnitSyntax unit)
            {
                continue;
            }

            foreach (var directive in ExternDirectives(unit))
            {
                var alias = directive.Identifier.ValueText;
                if (alias.Length == 0 || alias.Equals(GlobalAlias, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!carriedByCompilation.TryGetValue(home, out var carried))
                {
                    carried = new HashSet<string>(home.References.SelectMany(reference => reference.Properties.Aliases), StringComparer.Ordinal);
                    carriedByCompilation[home] = carried;
                }

                if (carried.Contains(alias))
                {
                    continue;
                }

                directives++;
                var project = TargetFrameworkDetection.ForFile(root, tree.FilePath, ".csproj").ProjectFile?.Replace('\\', '/')
                              ?? SourceDocumentPaths.RelativePath(root, tree.FilePath);
                missing.Add((alias, project));
            }
        }

        if (missing.Count == 0)
        {
            return null;
        }

        var targets = ForTree(root).TargetAliases;
        var named = missing.Take(10).Select(entry =>
        {
            var target = targets.FirstOrDefault(candidate => candidate.Alias.Equals(entry.Alias, StringComparison.Ordinal)
                                                             && candidate.Project.Equals(entry.Project, StringComparison.Ordinal));
            return target is null
                ? $"{entry.Alias} ({entry.Project})"
                : $"{entry.Alias} ({entry.Project}, set by a target on ReferencePath{(target.File is null ? string.Empty : $" for {target.File}")}, which Dosai does not run)";
        });
        var more = missing.Count > 10 ? ", ..." : string.Empty;
        return string.Create(CultureInfo.InvariantCulture,
            $"{directives} {UnappliedMarker}, so calls written through those aliases stay unresolved; restoring or building the tree does not change that: {string.Join(", ", named)}{more}.");
    }

    private static IEnumerable<ExternAliasDirectiveSyntax> ExternDirectives(CompilationUnitSyntax unit)
    {
        foreach (var directive in unit.Externs)
        {
            yield return directive;
        }

        var pending = new Stack<MemberDeclarationSyntax>(unit.Members.OfType<BaseNamespaceDeclarationSyntax>());
        while (pending.Count > 0)
        {
            if (pending.Pop() is not BaseNamespaceDeclarationSyntax namespaceDeclaration)
            {
                continue;
            }

            foreach (var directive in namespaceDeclaration.Externs)
            {
                yield return directive;
            }

            foreach (var member in namespaceDeclaration.Members.OfType<BaseNamespaceDeclarationSyntax>())
            {
                pending.Push(member);
            }
        }
    }

    [GeneratedRegex(@"<(\w+)\s*>([^<]*)</(\w+)\s*>", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ChildElement();

    [GeneratedRegex(@"%\(\s*FileName\s*\)'?\s*==\s*'([^']+)'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ConditionFileName();
}
