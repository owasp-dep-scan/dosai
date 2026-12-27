using System.Text.RegularExpressions;

namespace Depscan.Infrastructure;

/// <summary>
///     Whether a value read from tree content may be used as one path segment. A
///     <c>project.assets.json</c> framework reference, a runtimeconfig framework name or
///     version, and an assembly reference name all reach <c>Path.Combine</c> against a
///     machine directory (the reference packs, the shared frameworks, the NuGet cache), so a
///     value that is itself a path would select any directory on the analyst's machine and
///     its files would join the analysis. Values that carry several segments by design (a
///     library path, a compile asset) are split and checked segment by segment.
/// </summary>
internal static partial class PathSegments
{
    /// <summary>
    ///     True when <paramref name="value" /> is one plain path segment: non-empty, not
    ///     <c>.</c> or <c>..</c>, no separator (<c>/</c>, <c>\</c>), no colon, no control
    ///     characters, and not rooted on any operating system (<see cref="Path.IsPathRooted" />
    ///     for the running one, and the drive-letter shape, whose colon the character test
    ///     already rejects). A value that fails this check never joins a path built from a
    ///     machine location; the caller refuses it with a diagnostic instead.
    /// </summary>
    public static bool IsSafeSegment(string? value)
    {
        if (string.IsNullOrEmpty(value) || value is "." or "..")
        {
            return false;
        }
        foreach (var character in value)
        {
            if (character is '/' or '\\' or ':' || char.IsControl(character))
            {
                return false;
            }
        }
        // The separator and colon tests above already reject a rooted or drive-letter shape on
        // any operating system; the rooted check adds the ones the running platform knows
        // (UNC, device paths) without needing per-OS rules here.
        return !Path.IsPathRooted(value);
    }

    /// <summary>
    ///     True when <paramref name="value" /> is a safe segment and matches the characters a
    ///     NuGet package id may carry (alphanumerics, hyphens, underscores, periods, starting
    ///     with an alphanumeric). Shared-framework names are used as folder names under every
    ///     dotnet root and as NuGet package ids, so the same rule applies.
    /// </summary>
    public static bool IsSafeFrameworkName(string? value) =>
        IsSafeSegment(value) && PackageIdCharacters().IsMatch(value!);

    /// <summary>
    ///     True when <paramref name="value" /> is a safe segment and parses as a NuGet version:
    ///     one to four numeric parts with an optional prerelease label and build metadata.
    ///     Runtimeconfig framework versions become folder names under a shared framework.
    /// </summary>
    public static bool IsSafeNuGetVersion(string? value) =>
        IsSafeSegment(value) && NuGetVersionCharacters().IsMatch(value!);

    /// <summary>
    ///     True when one of the directory segments of the path relative to the scan root
    ///     (every segment but the last, which is the file name) equals
    ///     <paramref name="segment" />, case-insensitively like the file systems that ignore
    ///     case. Only segments below the root decide: a scan root that itself sits below a
    ///     directory of this name (a checkout under /work/bin, a temp dir named net8.0) keeps
    ///     its files, which a full-path substring test would have lost.
    /// </summary>
    public static bool HasDirectorySegmentBelowRoot(string root, string fullPath, string segment)
    {
        string relative;
        try
        {
            relative = Path.GetRelativePath(root, fullPath);
        }
        catch (ArgumentException)
        {
            return false;
        }
        var segments = relative.Split('/', '\\');
        // Outside the root means a first segment of exactly "..": a directory such as
        // "..cache" is an ordinary name below it.
        if (segments[0] == ".." || Path.IsPathRooted(relative))
        {
            return false;
        }
        return segments.Take(Math.Max(0, segments.Length - 1)).Any(part => part.Equals(segment, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     True when the file sits below a directory named <c>node_modules</c> under the scan
    ///     root: an npm package's content, which no tree reader reads as the tree's own (issue
    ///     #153). nswag ships .NET assemblies, edge-js ships C, C++ and C# sources, and a
    ///     <c>dotnet-nswag.deps.json</c> names package versions the tree's projects never
    ///     restore; read as the tree's own build output they became methods, call-graph rows and
    ///     package purls the tree never declares. Only segments below the root decide, so a scan
    ///     root inside node_modules (<c>--path app/node_modules/nswag</c>) keeps working.
    /// </summary>
    public static bool IsUnderNodeModules(string root, string fullPath) => HasDirectorySegmentBelowRoot(root, fullPath, "node_modules");

    /// <summary>
    ///     The one rule <c>methods</c>, <c>dataflows</c> and <c>crypto</c> use to leave a source
    ///     file out: build output (<c>obj/</c>, <c>bin/</c>), an npm package's sources
    ///     (<c>node_modules/</c>), and generator output by its <c>*.g.&lt;ext&gt;</c> name. The three
    ///     commands must analyze the same files of a tree, or a call binds in one and not in
    ///     another (crypto used to compile committed <c>*.g.cs</c> files the other two skipped).
    /// </summary>
    public static bool IsBuildOutputOrGeneratedSource(string root, string fullPath) =>
        HasDirectorySegmentBelowRoot(root, fullPath, "obj")
        || HasDirectorySegmentBelowRoot(root, fullPath, "bin")
        || IsUnderNodeModules(root, fullPath)
        || Path.GetFileName(fullPath).EndsWith($".g{Path.GetExtension(fullPath)}", StringComparison.OrdinalIgnoreCase);


    /// <summary>NuGet package id characters (the shared-framework names are ids of their reference packs).</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-_]*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PackageIdCharacters();

    /// <summary>A NuGet version: 1-4 numeric parts, optional prerelease label and build metadata.</summary>
    [GeneratedRegex(@"^\d+(?:\.\d+){0,3}(?:-[0-9A-Za-z][0-9A-Za-z.\-]*)?(?:\+[0-9A-Za-z.\-]+)?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex NuGetVersionCharacters();
}
