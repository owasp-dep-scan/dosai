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
///         throws <c>ArgumentException: Inconsistent language versions</c>), and Dosai builds one
///         compilation per tree (the issue #65 memory contract). A tree of projects building at
///         different versions therefore parses at one representative: the highest any project
///         builds with. The highest keeps every file parseable - a lower representative makes a
///         newer project's files fail to parse and silently drop from every result - at the cost
///         of the known semantic risk of a higher one: a construct that binds differently under a
///         newer version binds the newer way (issue #149). Projects whose own version differs
///         surface in a diagnostic.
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
    private static readonly Dictionary<string, (LanguageVersionChoice Choice, List<string> Notes)> ChoiceByRoot = new(SafeFileRead.PathComparer);

    /// <summary>Forgets every per-root decision (see <see cref="TargetFrameworkDetection.ResetCaches" />): a build or an edit between two MCP calls changes what a project sets.</summary>
    internal static void ResetCache()
    {
        lock (RootLock)
        {
            ChoiceByRoot.Clear();
        }
    }

    /// <summary>
    ///     The language version the tree parses at, with a diagnostic per tree whose projects
    ///     disagree. Falls back to <see cref="PreviewChoice" /> when no project under the root
    ///     names a C# version, so a bare directory keeps the historical newest-grammar parse.
    /// </summary>
    public static (LanguageVersionChoice Choice, List<string> Notes) ForRoot(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return (PreviewChoice, []);
        }

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(rootPath)));
        }
        catch (ArgumentException)
        {
            return (PreviewChoice, []);
        }

        lock (RootLock)
        {
            if (ChoiceByRoot.TryGetValue(root, out var cached))
            {
                return cached;
            }
        }

        var computed = ComputeForRoot(root);
        lock (RootLock)
        {
            ChoiceByRoot[root] = computed;
            return computed;
        }
    }

    private static (LanguageVersionChoice, List<string>) ComputeForRoot(string root)
    {
        var notes = new List<string>();
        var best = default(LanguageVersionChoice);
        var bestSet = false;
        var distinct = new Dictionary<string, LanguageVersionChoice>(StringComparer.Ordinal);
        foreach (var project in TargetFrameworkDetection.ProjectsUnder(root, ".csproj"))
        {
            var choice = ForProject(root, project);
            if (choice is null)
            {
                continue;
            }

            distinct[$"{project.ProjectFile}: {choice.Value.DisplayName}"] = choice.Value;
            if (!bestSet || choice.Value.CompareTo(best) > 0)
            {
                best = choice.Value;
                bestSet = true;
            }
        }

        if (!bestSet)
        {
            return (PreviewChoice, notes);
        }

        if (distinct.Count > 1)
        {
            var entries = distinct.Keys.Order(StringComparer.Ordinal).ToList();
            var detail = string.Join(", ", entries.Take(5)) + (entries.Count > 5 ? ", ..." : string.Empty);
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"Projects under the tree build at different C# versions ({detail}); every C# file parses at {best.DisplayName}, the highest any project builds with, because one compilation holds one language version. Constructs that bind differently under a higher version bind the higher way."));
        }

        return (best, notes);
    }

    /// <summary>
    ///     One project's effective version: the last <c>&lt;LangVersion&gt;</c> literal read from
    ///     its nearest <c>Directory.Build.props</c>, every project file of the directory (each
    ///     with everything it imports) and its nearest <c>Directory.Build.targets</c> (MSBuild
    ///     evaluation order; a value holding an MSBuild property reference is skipped, since only
    ///     a build evaluates it), else the default of the project's representative target. Two
    ///     project files in one directory disagreeing on the version keep the highest, like a
    ///     tree of disagreeing directories does.
    /// </summary>
    private static LanguageVersionChoice? ForProject(string root, ProjectTargets project)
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
            var choice = ForProjectFile(root, projectDirectory, candidate, project.TargetFrameworks);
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

    /// <summary>One project file's effective version: its explicit <c>LangVersion</c> in evaluation order, else the target default.</summary>
    private static LanguageVersionChoice? ForProjectFile(string root, string projectDirectory, string projectFile, IReadOnlyList<string> targetFrameworks)
    {
        string? explicitValue = null;
        if (TargetFrameworkDetection.NearestFileUpwards(projectDirectory, root, "Directory.Build.props") is { } propsFile && SafeFileRead.TryReadAllText(propsFile, out var propsContent))
        {
            explicitValue = LastLiteral(propsContent) ?? explicitValue;
        }

        foreach (var segment in MsBuildImports.Expand(root, projectDirectory, projectFile))
        {
            explicitValue = LastLiteral(segment.Content) ?? explicitValue;
        }

        if (TargetFrameworkDetection.NearestFileUpwards(projectDirectory, root, "Directory.Build.targets") is { } targetsFile && SafeFileRead.TryReadAllText(targetsFile, out var targetsContent))
        {
            explicitValue = LastLiteral(targetsContent) ?? explicitValue;
        }

        if (explicitValue is not null && ParseExplicit(explicitValue) is { } parsed)
        {
            return parsed;
        }

        return FrameworkPreprocessorDefines.TrySelectRepresentative(targetFrameworks, out var representative)
            ? ForTargetFramework(representative)
            : null;
    }

    /// <summary>The last <c>&lt;LangVersion&gt;</c> element value in one MSBuild file's text, when it is a literal.</summary>
    private static string? LastLiteral(string content)
    {
        var last = string.Empty;
        foreach (System.Text.RegularExpressions.Match match in LangVersionRegex().Matches(content))
        {
            last = match.Groups["value"].Value.Trim();
        }

        return last.Length > 0 && !last.Contains('$') ? last : null;
    }

    /// <summary>
    ///     A <c>LangVersion</c> value as the SDK accepts it: <c>preview</c>, <c>latest</c>,
    ///     <c>latestMajor</c>/<c>default</c>, a number (<c>12</c>, <c>7.3</c>) or
    ///     <c>ISO-1</c>/<c>ISO-2</c>. A version the referenced compiler cannot name (15 and above)
    ///     parses at Preview, which is the only way to accept its grammar.
    /// </summary>
    internal static LanguageVersionChoice? ParseExplicit(string? value)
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
            return Named(LatestNamedMajor, 0);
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


    // LangVersion values never contain markup, so one element scan is enough; the angle brackets
    // are required, which keeps the match off a longer element name that merely contains the word.
    [System.Text.RegularExpressions.GeneratedRegex(@"<\s*LangVersion\s*>(?<value>[^<]*)<", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking)]
    private static partial System.Text.RegularExpressions.Regex LangVersionRegex();
}
