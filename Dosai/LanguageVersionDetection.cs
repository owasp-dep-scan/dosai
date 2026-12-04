using System.Globalization;
using Microsoft.CodeAnalysis.CSharp;

namespace Depscan;

/// <summary>
///     The C# language version an analyzed tree builds with, resolved best-effort the same way
///     the target frameworks are (<see cref="TargetFrameworkDetection" />): the project file's
///     own <c>&lt;LangVersion&gt;</c>, else the nearest <c>Directory.Build.props</c> or
///     <c>Directory.Build.targets</c>, else the target framework's documented default.
///     MSBuild single-property evaluation is approximated by reading the three sources in
///     evaluation order (props, project body, targets) and keeping the last literal read, so a
///     <c>Directory.Build.targets</c> override wins over a project value exactly as it does in a
///     build. Values are read through <see cref="MsBuildImports.Expand" />, so a project file
///     that imports another file keeps that file's answer.
/// </summary>
/// <remarks>
///     <para>
///         One Roslyn compilation cannot hold two language versions (<c>CSharpCompilation.Create</c>
///         throws <c>ArgumentException: Inconsistent language versions</c>), so a tree of projects
///         building at different versions is not parsed at one representative: every file parses
///         at the version of the project that builds it (<see cref="ForFile" />, issue #149), and
///         <see cref="SourceFamilies" /> compiles each reference-pack family once per language
///         version, bridging a project's trees into the other compilations that bind calls into
///         them (re-parsed at the receiving compilation's version, never analyzed there). A
///         file-based app or loose top-level-statements snippet builds on its own, with the SDK's
///         version unless <c>#:property</c> says otherwise, so it parses and compiles at that
///         version and never raises the version of a project's files. A file outside every
///         project that is not such a snippet follows <see cref="ForRoot" />, the highest version
///         any project of the tree builds with, as the whole tree did before the split.
///         Projects whose own version differs surface in a diagnostic.
///     </para>
///     <para>
///         <c>LangVersion</c> is read the way MSBuild evaluates it: through
///         <see cref="MsBuildImports" /> (imports followed, comments ignored), from the nearest
///         <c>Directory.Build.props</c> and <c>.targets</c> (above the scan root too, since a
///         scan of one project directory builds with the repository's files), the project and
///         what it imports. A value that depends on a condition, a property Dosai cannot
///         evaluate or an unreadable file errs toward the higher version and says so.
///     </para>
///     <para>
///         A target whose default the referenced compiler cannot name parses at
///         <see cref="LanguageVersion.Preview" />: .NET 11's default is C# 15 and the referenced
///         Roslyn 5.9.0 names only up to CSharp14, so Preview is the only way to accept the
///         target's own grammar. Preview also admits newer preview features, which is the same
///         trade every release takes until the compiler names the next version.
///     </para>
/// </remarks>
internal static partial class LanguageVersionDetection
{
    /// <summary>
    ///     One effective version choice with the rank that decides a tree's representative: named
    ///     versions order by their number, and a Preview choice (a target whose default the
    ///     compiler cannot name, or the literal <c>preview</c>) beats every named version.
    /// </summary>
    internal readonly record struct LanguageVersionChoice(LanguageVersion Version, int Major, int Minor, bool IsPreview) : IComparable<LanguageVersionChoice>
    {
        public int CompareTo(LanguageVersionChoice other)
        {
            if (IsPreview != other.IsPreview)
            {
                return IsPreview ? 1 : -1;
            }

            var major = Major.CompareTo(other.Major);
            return major != 0 ? major : Minor.CompareTo(other.Minor);
        }

        /// <summary>The name a diagnostic names the choice by (<c>C# 12</c>, <c>C# preview</c>).</summary>
        public string DisplayName => IsPreview
            ? "preview"
            : Minor == 0
                ? string.Create(CultureInfo.InvariantCulture, $"C# {Major}")
                : string.Create(CultureInfo.InvariantCulture, $"C# {Major}.{Minor}");
    }

    internal static readonly LanguageVersionChoice PreviewChoice = new(LanguageVersion.Preview, 0, 0, true);

    /// <summary>The highest C# major the referenced compiler names; its Preview adds the next one.</summary>
    internal const int LatestNamedMajor = 14;

    /// <summary>The first .NET major whose default language version (C# 15 for .NET 11) the referenced compiler cannot name.</summary>
    internal const int PreviewDefaultMajor = 11;

    private static readonly Lock RootLock = new();
    private static readonly Dictionary<string, RootVersions> VersionsByRoot = new(SafeFileRead.PathComparer);

    /// <summary>
    ///     Everything one scan root decides about language versions: the tree's representative
    ///     (<see cref="Root" />, the highest any project builds with), each readable project's own
    ///     version by project file (relative to the root, as <see cref="ProjectTargets.ProjectFile" />
    ///     names it) and each file-based app's by full path.
    /// </summary>
    private sealed record RootVersions(
        LanguageVersionChoice Root,
        List<string> Notes,
        Dictionary<string, LanguageVersionChoice> ByProject,
        Dictionary<string, LanguageVersionChoice> FileBasedApps);

    private static readonly RootVersions NoVersions = new(PreviewChoice, [], new Dictionary<string, LanguageVersionChoice>(StringComparer.Ordinal), new Dictionary<string, LanguageVersionChoice>(SafeFileRead.PathComparer));

    /// <summary>Forgets every per-root decision (see <see cref="TargetFrameworkDetection.ResetCaches" />): a build or an edit between two MCP calls changes what a project sets.</summary>
    internal static void ResetCache()
    {
        lock (RootLock)
        {
            VersionsByRoot.Clear();
        }
    }

    /// <summary>
    ///     The tree's representative language version, with a diagnostic per tree whose projects
    ///     disagree. It is the version of files that no project and no file-based app owns, and
    ///     the version of the tree when its projects agree. Falls back to
    ///     <see cref="PreviewChoice" /> when no project under the root names a C# version, so a
    ///     bare directory keeps the historical newest-grammar parse.
    /// </summary>
    public static (LanguageVersionChoice Choice, List<string> Notes) ForRoot(string? rootPath)
    {
        var versions = VersionsFor(rootPath, out _);
        return (versions.Root, versions.Notes);
    }

    /// <summary>
    ///     The language version one C# file parses at (issue #149): the file-based app's own when
    ///     it is one, else its nearest project's, else the tree's representative
    ///     (<see cref="ForRoot" />).
    /// </summary>
    internal static LanguageVersionChoice ForFile(string? rootPath, string filePath)
    {
        var versions = VersionsFor(rootPath, out var root);
        if (root is null || ReferenceEquals(versions, NoVersions))
        {
            return versions.Root;
        }

        if (versions.FileBasedApps.Count > 0 && FullPath(filePath) is { } full && versions.FileBasedApps.TryGetValue(full, out var app))
        {
            return app;
        }

        return versions.ByProject.Count > 0
            && TargetFrameworkDetection.ForFile(root, filePath, ".csproj").ProjectFile is { } project
            && versions.ByProject.TryGetValue(project, out var owned)
                ? owned
                : versions.Root;
    }

    /// <summary>
    ///     Whether the file is a file-based app or a loose top-level-statements snippet: it is
    ///     built on its own, so no project can reference it.
    /// </summary>
    internal static bool IsFileBasedApp(string? rootPath, string filePath)
    {
        var versions = VersionsFor(rootPath, out _);
        return versions.FileBasedApps.Count > 0 && FullPath(filePath) is { } full && versions.FileBasedApps.ContainsKey(full);
    }

    private static string? FullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static RootVersions VersionsFor(string? rootPath, out string? resolvedRoot)
    {
        resolvedRoot = null;
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return NoVersions;
        }

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(rootPath)));
        }
        catch (ArgumentException)
        {
            return NoVersions;
        }

        resolvedRoot = root;
        lock (RootLock)
        {
            if (VersionsByRoot.TryGetValue(root, out var cached))
            {
                return cached;
            }
        }

        // Finding a file-based app parses candidate files, and that parse asks for this root's
        // version: the nested question gets the widest grammar, which is also the right one for
        // asking whether a file holds top-level statements, and is never cached.
        if (Resolving is { } resolving && resolving.Contains(root))
        {
            return NoVersions;
        }

        var inProgress = Resolving ??= new HashSet<string>(SafeFileRead.PathComparer);
        inProgress.Add(root);
        RootVersions computed;
        try
        {
            computed = ComputeForRoot(root);
        }
        finally
        {
            inProgress.Remove(root);
        }

        lock (RootLock)
        {
            VersionsByRoot[root] = computed;
            return computed;
        }
    }

    [ThreadStatic]
    private static HashSet<string>? Resolving;

    private static RootVersions ComputeForRoot(string root)
    {
        var notes = new SortedSet<string>(StringComparer.Ordinal);
        var best = default(LanguageVersionChoice);
        var bestSet = false;
        var distinct = new Dictionary<string, LanguageVersionChoice>(StringComparer.Ordinal);
        var byProject = new Dictionary<string, LanguageVersionChoice>(StringComparer.Ordinal);
        foreach (var project in TargetFrameworkDetection.ProjectsUnder(root, ".csproj"))
        {
            var choice = ForProject(root, project, notes);
            if (choice is null)
            {
                continue;
            }

            distinct[$"{project.ProjectFile}: {choice.Value.DisplayName}"] = choice.Value;
            if (project.ProjectFile is { } projectFile)
            {
                byProject[projectFile] = choice.Value;
            }

            if (!bestSet || choice.Value.CompareTo(best) > 0)
            {
                best = choice.Value;
                bestSet = true;
            }
        }

        if (!bestSet)
        {
            return new RootVersions(PreviewChoice, [.. notes], byProject, new Dictionary<string, LanguageVersionChoice>(SafeFileRead.PathComparer));
        }

        // A file-based app builds with the SDK's own target and language version (its virtual
        // project, unless `#:property` says otherwise), whatever the projects beside it build
        // with, and nothing references it: it is not part of the tree's representative.
        var apps = new Dictionary<string, LanguageVersionChoice>(SafeFileRead.PathComparer);
        foreach (var (file, version) in FileBasedAppVersions(root))
        {
            apps[file] = version;
            distinct[$"{Path.GetRelativePath(root, file)}: {version.DisplayName}"] = version;
        }

        if (distinct.Values.Distinct().Count() > 1)
        {
            var entries = distinct.Keys.Order(StringComparer.Ordinal).ToList();
            var detail = string.Join(", ", entries.Take(5)) + (entries.Count > 5 ? ", ..." : string.Empty);
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"Projects under the tree build at different C# versions ({detail}); each project's files parse and compile at its own version, a file-based app or loose snippet at its own, and a project's files that another version's compilation needs for call binding are re-parsed there and bound only (never analyzed there), because Roslyn rejects a compilation whose syntax trees carry different language versions. A file outside every project parses at {best.DisplayName}, the highest any project builds with."));
        }

        return new RootVersions(best, [.. notes], byProject, apps);
    }

    /// <summary>
    ///     The file-based apps of the tree (C# files outside every project's directory that open
    ///     with <c>#!</c> or <c>#:</c> directives or hold top-level statements) with the version
    ///     each builds at: the SDK's own target framework (<c>net11.0</c> and so C# 15, parsed at
    ///     Preview) unless <c>#:property TargetFramework</c> or <c>#:property LangVersion</c>
    ///     says otherwise.
    /// </summary>
    private static List<(string File, LanguageVersionChoice Version)> FileBasedAppVersions(string root)
    {
        var apps = new List<(string, LanguageVersionChoice)>();
        try
        {
            var projects = SafeFileRead.EnumerateTreeFiles(root, "*.csproj")
                .Where(file => !PathSegments.IsUnderNodeModules(root, file) && !MsBuildImports.IsUnderBuildDirectory(root, file))
                .Order(SafeFileRead.PathComparer)
                .ToList();
            foreach (var (file, text) in GlobalUsings.FileBasedApps(root, projects))
            {
                var head = GlobalUsings.FileBasedAppHead(text);
                string? targetFramework = null;
                string? langVersion = null;
                foreach (var (name, value) in head.Properties)
                {
                    if (name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
                    {
                        targetFramework = value;
                    }
                    else if (name.Equals("LangVersion", StringComparison.OrdinalIgnoreCase))
                    {
                        langVersion = value;
                    }
                }

                var floor = targetFramework is { Length: > 0 } && !targetFramework.Contains("$(", StringComparison.Ordinal)
                    ? ForTargetFramework(targetFramework)
                    : PreviewChoice;
                var version = langVersion is { Length: > 0 } && !langVersion.Contains("$(", StringComparison.Ordinal)
                    ? ParseExplicit(langVersion, floor) ?? floor
                    : langVersion is { Length: > 0 } ? Max(floor, Named(LatestNamedMajor, 0)) : floor;
                apps.Add((file, version));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Best effort: a tree that cannot be listed has no file-based apps to rank.
        }

        return apps;
    }

    private static LanguageVersionChoice Max(LanguageVersionChoice left, LanguageVersionChoice right) => left.CompareTo(right) >= 0 ? left : right;

    /// <summary>
    ///     One project's effective version: the value of <c>LangVersion</c> across the evaluation
    ///     order (nearest <c>Directory.Build.props</c>, every project file of the directory with
    ///     everything it imports, nearest <c>Directory.Build.targets</c>), else the default of
    ///     the project's representative target. Two project files in one directory disagreeing
    ///     on the version keep the highest, like a tree of disagreeing directories does.
    /// </summary>
    private static LanguageVersionChoice? ForProject(string root, ProjectTargets project, SortedSet<string> notes)
    {
        var projectDirectory = project.ProjectFile is { Length: > 0 } projectFile
            ? Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, projectFile)))
            : null;
        if (projectDirectory is null)
        {
            return FrameworkPreprocessorDefines.TrySelectRepresentative(project.TargetFrameworks, out var representative)
                ? ForTargetFramework(representative)
                : null;
        }

        var best = default(LanguageVersionChoice);
        var bestSet = false;
        foreach (var candidate in ProjectFilesOfDirectory(root, projectDirectory))
        {
            var choice = ForProjectFile(root, projectDirectory, candidate, project.TargetFrameworks, notes);
            if (choice is null)
            {
                continue;
            }

            if (!bestSet || choice.Value.CompareTo(best) > 0)
            {
                best = choice.Value;
                bestSet = true;
            }
        }

        return bestSet ? best : null;
    }

    /// <summary>Every project file of the directory, in the discovery order the target detection uses.</summary>
    private static List<string> ProjectFilesOfDirectory(string root, string projectDirectory)
    {
        try
        {
            return SafeFileRead.EnumerateTopLevelFilesSafe(projectDirectory, "*.csproj")
                .Where(file => !MsBuildImports.IsUnderBuildDirectory(root, file) && !PathExclusions.IsExcluded(file, isDirectory: false))
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>
    ///     One project file's effective version. Every <c>LangVersion</c> definition is read in
    ///     evaluation order from the segments <see cref="MsBuildImports" /> expands (imports
    ///     followed, comments ignored): an unconditioned definition replaces what came before, a
    ///     definition under a <c>Condition</c> (its own or its property group's, or a conditioned
    ///     import's) may or may not apply and is kept beside what came before, and a value
    ///     built from a property reference is resolved against the properties defined so far.
    ///     What cannot be settled without a build (a condition, a reference to an environment
    ///     variable or an unreadable file) errs toward the higher version, with a diagnostic: a
    ///     parse below the project's own version drops files, a parse above it only changes how
    ///     a few constructs bind.
    /// </summary>
    private static LanguageVersionChoice? ForProjectFile(string root, string projectDirectory, string projectFile, IReadOnlyList<string> targetFrameworks, SortedSet<string> notes)
    {
        var haveFloor = FrameworkPreprocessorDefines.TrySelectRepresentative(targetFrameworks, out var representative);
        var floor = haveFloor ? ForTargetFramework(representative) : default;

        var segments = new List<MsBuildImports.MsBuildFileSegment>();
        var unreadable = new List<string>();
        AddBuildFile("Directory.Build.props");
        segments.AddRange(MsBuildImports.Expand(root, projectDirectory, projectFile));
        AddBuildFile("Directory.Build.targets");

        var known = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var possible = new HashSet<LanguageVersionChoice>();
        var baseOpen = true;
        var unresolved = new SortedSet<string>(StringComparer.Ordinal);
        var conditionedValues = new SortedSet<string>(StringComparer.Ordinal);
        var unknownHigh = unreadable.Count > 0;
        foreach (var segment in segments)
        {
            foreach (var (name, value, ownCondition) in PropertyDefinitions(segment.Content))
            {
                var conditioned = ownCondition || segment.Conditioned;
                var resolved = Substitute(value, known);
                if (!name.Equals("LangVersion", StringComparison.OrdinalIgnoreCase))
                {
                    known[name] = conditioned ? null : resolved;
                    continue;
                }

                LanguageVersionChoice? effective = null;
                var isUnknown = false;
                if (resolved is null)
                {
                    isUnknown = true;
                    unresolved.Add(value);
                }
                else
                {
                    effective = ParseExplicit(resolved, haveFloor ? floor : null);
                    if (effective is null)
                    {
                        // A value the SDK itself rejects: ignored, as before.
                        continue;
                    }
                }

                if (conditioned)
                {
                    conditionedValues.Add(resolved ?? value);
                }
                else
                {
                    possible.Clear();
                    baseOpen = false;
                    unknownHigh = false;
                }

                if (isUnknown)
                {
                    unknownHigh = true;
                }
                else
                {
                    possible.Add(effective!.Value);
                }
            }
        }

        if (baseOpen && haveFloor)
        {
            possible.Add(floor);
        }

        if (unknownHigh)
        {
            possible.Add(haveFloor ? Max(floor, Named(LatestNamedMajor, 0)) : Named(LatestNamedMajor, 0));
        }

        var projectName = Path.GetRelativePath(root, projectFile);
        foreach (var file in unreadable)
        {
            notes.Add($"{file} exists but could not be read, so a LangVersion it sets is unknown; {projectName} parses at the higher of its target default and {Named(LatestNamedMajor, 0).DisplayName}.");
        }

        foreach (var value in unresolved)
        {
            notes.Add($"LangVersion '{value}' in the build of {projectName} refers to a property Dosai cannot evaluate; the project parses at the higher of its target default and {Named(LatestNamedMajor, 0).DisplayName}.");
        }

        if (possible.Count == 0)
        {
            return null;
        }

        var result = possible.Aggregate(Max);
        if (conditionedValues.Count > 0 && possible.Count > 1)
        {
            notes.Add($"LangVersion {string.Join(", ", conditionedValues.Select(value => $"'{value}'"))} in the build of {projectName} sits under a condition Dosai does not evaluate; the project parses at {result.DisplayName}, the highest it can build with.");
        }

        return result;

        void AddBuildFile(string fileName)
        {
            if (MsBuildImports.NearestBuildFile(root, projectDirectory, fileName) is { } inside)
            {
                segments.AddRange(MsBuildImports.Expand(root, projectDirectory, inside));
                return;
            }

            // MSBuild keeps looking above the directory that holds the project, and so does a
            // scan of a subdirectory: the file that applies may sit above the scan root. Its own
            // imports are followed inside the directory it lives in. Under a confinement scope
            // (the MCP server's root) the lookup stops at the confined root: what lies above it
            // is not the caller's to learn about, so it is neither probed nor named, and it
            // never changes the version.
            var confinedRoot = SafeFileRead.CurrentConfinedRoot;
            for (var directory = Path.GetDirectoryName(root); directory is not null; directory = Path.GetDirectoryName(directory))
            {
                if (confinedRoot is not null && !(SafeFileRead.TryResolvePhysicalPath(directory) is { } physical && SafeFileRead.IsWithinRoot(physical, confinedRoot)))
                {
                    return;
                }

                var candidate = Path.Combine(directory, fileName);
                if (!File.Exists(candidate))
                {
                    continue;
                }

                if (!SafeFileRead.TryReadAllText(candidate, out _))
                {
                    unreadable.Add(Path.GetRelativePath(root, candidate));
                    return;
                }

                notes.Add($"{Path.GetRelativePath(root, candidate)} above the scan root was read for the C# language version, as a build of {Path.GetRelativePath(root, projectFile)} imports it.");
                segments.AddRange(MsBuildImports.Expand(directory, projectDirectory, candidate));
                return;
            }
        }
    }

    /// <summary>
    ///     The property definitions of one MSBuild file's text, in order: name, raw value and
    ///     whether the definition sits under a <c>Condition</c> (its own or its group's).
    ///     Definitions outside a <c>PropertyGroup</c> are not properties.
    /// </summary>
    private static IEnumerable<(string Name, string Value, bool Conditioned)> PropertyDefinitions(string content)
    {
        var position = 0;
        while (true)
        {
            var open = content.IndexOf("<PropertyGroup", position, StringComparison.OrdinalIgnoreCase);
            if (open < 0)
            {
                yield break;
            }

            var afterName = open + "<PropertyGroup".Length;
            if (afterName >= content.Length || !(char.IsWhiteSpace(content[afterName]) || content[afterName] is '>' or '/'))
            {
                position = afterName;
                continue;
            }

            var tagEnd = TagEnd(content, afterName);
            if (tagEnd < 0)
            {
                yield break;
            }

            var attributes = content.AsSpan(afterName, tagEnd - afterName);
            position = tagEnd + 1;
            if (attributes.TrimEnd().EndsWith("/", StringComparison.Ordinal))
            {
                continue;
            }

            var close = content.IndexOf("</PropertyGroup", position, StringComparison.OrdinalIgnoreCase);
            var body = close < 0 ? content[position..] : content[position..close];
            var groupConditioned = attributes.IndexOf("Condition", StringComparison.OrdinalIgnoreCase) >= 0;
            foreach (System.Text.RegularExpressions.Match match in PropertyElementRegex().Matches(body))
            {
                var name = match.Groups["name"].Value;
                if (!name.Equals(match.Groups["close"].Value, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                yield return (name, match.Groups["value"].Value.Trim(), groupConditioned || match.Groups["attrs"].Value.Contains("Condition", StringComparison.OrdinalIgnoreCase));
            }

            if (close < 0)
            {
                yield break;
            }

            position = close;
        }
    }

    /// <summary>The index of the <c>&gt;</c> that ends the tag whose attributes start at <paramref name="from" />, skipping quoted values.</summary>
    private static int TagEnd(string content, int from)
    {
        char quote = '\0';
        for (var index = from; index < content.Length; index++)
        {
            var current = content[index];
            if (quote != '\0')
            {
                quote = current == quote ? '\0' : quote;
            }
            else if (current is '"' or '\'')
            {
                quote = current;
            }
            else if (current == '>')
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>
    ///     A value with its <c>$(Name)</c> references replaced by the properties defined so far;
    ///     null when one names a property that is unset, conditioned or not a plain property
    ///     (an environment variable, a property function), since only a build evaluates those.
    /// </summary>
    private static string? Substitute(string value, Dictionary<string, string?> known)
    {
        if (!value.Contains("$(", StringComparison.Ordinal))
        {
            return value;
        }

        var failed = false;
        var result = PropertyReferenceRegex().Replace(value, match =>
        {
            if (known.TryGetValue(match.Groups["name"].Value, out var resolved) && resolved is not null)
            {
                return resolved;
            }

            failed = true;
            return string.Empty;
        });
        return failed || result.Contains("$(", StringComparison.Ordinal) ? null : result;
    }

    /// <summary>
    ///     A <c>LangVersion</c> value as the SDK accepts it: <c>preview</c>, <c>latest</c>,
    ///     <c>latestMajor</c>/<c>default</c>, a number (<c>12</c>, <c>7.3</c>) or
    ///     <c>ISO-1</c>/<c>ISO-2</c>. <c>latest</c>, <c>latestMajor</c> and <c>default</c> never
    ///     fall below <paramref name="targetDefault" />, the default of the project's target.
    ///     A version the referenced compiler cannot name (15 and above)
    ///     parses at Preview, which is the only way to accept its grammar.
    /// </summary>
    internal static LanguageVersionChoice? ParseExplicit(string? value, LanguageVersionChoice? targetDefault = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith("preview", StringComparison.OrdinalIgnoreCase))
        {
            return PreviewChoice;
        }

        if (trimmed.Equals("latest", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("latestmajor", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            // The named ceiling, never below what the target itself builds with: a net11.0
            // project's `latest` is C# 15, which only Preview can parse.
            var ceiling = Named(LatestNamedMajor, 0);
            return targetDefault is { } floor ? Max(ceiling, floor) : ceiling;
        }

        if (trimmed.Equals("iso-1", StringComparison.OrdinalIgnoreCase))
        {
            return Named(1, 0);
        }

        if (trimmed.Equals("iso-2", StringComparison.OrdinalIgnoreCase))
        {
            return Named(2, 0);
        }

        var dot = trimmed.IndexOf('.', StringComparison.Ordinal);
        var majorText = dot >= 0 ? trimmed[..dot] : trimmed;
        var minorText = dot >= 0 ? trimmed[(dot + 1)..] : string.Empty;
        if (majorText.Length > 0 && majorText.All(char.IsAsciiDigit)
            && int.TryParse(majorText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var major)
            && (minorText.Length == 0 || minorText.All(char.IsAsciiDigit))
            && int.TryParse(minorText.Length > 0 ? minorText : "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out var minor))
        {
            if (major > LatestNamedMajor)
            {
                return PreviewChoice;
            }

            if (major >= 3)
            {
                return Named(major, Math.Min(minor, 3));
            }

            if (major is 1 or 2 && minor == 0)
            {
                return Named(major, 0);
            }
        }

        return null;
    }

    /// <summary>
    ///     The default the .NET SDK builds a target framework with (the table under
    ///     learn.microsoft.com's C# language versioning): net8.0 builds at C# 12, netstandard2.0
    ///     at C# 7.3, netstandard2.1 at C# 8.0, every .NET Framework target at C# 7.3, and a
    ///     target whose default the referenced compiler cannot name parses at Preview. Unknown
    ///     families fall back to C# 7.3, the lowest default any shipped target uses.
    /// </summary>
    internal static LanguageVersionChoice ForTargetFramework(string targetFramework)
    {
        var normalized = targetFramework.Trim().ToLowerInvariant();
        var separator = normalized.IndexOf('-', StringComparison.Ordinal);
        if (separator >= 0)
        {
            normalized = normalized[..separator];
        }

        if (normalized.StartsWith("netstandard", StringComparison.Ordinal))
        {
            return FrameworkPreprocessorDefines.TryParseVersion(normalized["netstandard".Length..], out var version)
                && version.Major >= 2 && version.Minor >= 1 ? Named(8, 0) : Named(7, 3);
        }

        if (normalized.StartsWith("netcoreapp", StringComparison.Ordinal))
        {
            return FrameworkPreprocessorDefines.TryParseVersion(normalized["netcoreapp".Length..], out var version)
                ? version.Major >= 3 ? Named(8, 0) : version.Major == 2 ? Named(7, 3) : Named(7, 1)
                : Named(7, 3);
        }

        if (normalized.StartsWith("net", StringComparison.Ordinal) && FrameworkPreprocessorDefines.TryParseVersion(normalized["net".Length..], out var netVersion, bareNet: true))
        {
            if (netVersion.Major >= PreviewDefaultMajor)
            {
                return PreviewChoice;
            }

            return netVersion.Major switch
            {
                10 => Named(14, 0),
                9 => Named(13, 0),
                8 => Named(12, 0),
                7 => Named(11, 0),
                6 => Named(10, 0),
                5 => Named(9, 0),
                _ => Named(7, 3)
            };
        }

        return Named(7, 3);
    }

    private static LanguageVersionChoice Named(int major, int minor) => new(NamedLanguageVersion(major, minor), major, minor, false);

    private static LanguageVersion NamedLanguageVersion(int major, int minor) => (major, minor) switch
    {
        (14, _) => LanguageVersion.CSharp14,
        (13, _) => LanguageVersion.CSharp13,
        (12, _) => LanguageVersion.CSharp12,
        (11, _) => LanguageVersion.CSharp11,
        (10, _) => LanguageVersion.CSharp10,
        (9, _) => LanguageVersion.CSharp9,
        (8, _) => LanguageVersion.CSharp8,
        (7, 1) => LanguageVersion.CSharp7_1,
        (7, 2) => LanguageVersion.CSharp7_2,
        (7, _) => LanguageVersion.CSharp7_3,
        (6, _) => LanguageVersion.CSharp6,
        (5, _) => LanguageVersion.CSharp5,
        (4, _) => LanguageVersion.CSharp4,
        (3, _) => LanguageVersion.CSharp3,
        (2, _) => LanguageVersion.CSharp2,
        _ => LanguageVersion.CSharp1
    };


    // A property element inside a PropertyGroup: its value never holds markup, so one flat
    // element scan is enough. The closing name is compared by the caller because the
    // non-backtracking engine has no back-references.
    [System.Text.RegularExpressions.GeneratedRegex(@"<(?<name>[A-Za-z_][A-Za-z0-9_.\-]*)(?<attrs>(?:\s[^>]*)?)>(?<value>[^<]*)</(?<close>[A-Za-z_][A-Za-z0-9_.\-]*)\s*>", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking)]
    private static partial System.Text.RegularExpressions.Regex PropertyElementRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\$\((?<name>[A-Za-z_][A-Za-z0-9_.\-]*)\)", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking)]
    private static partial System.Text.RegularExpressions.Regex PropertyReferenceRegex();
}
