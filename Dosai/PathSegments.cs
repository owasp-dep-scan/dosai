using System.Text.RegularExpressions;

namespace Depscan;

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

    /// <summary>NuGet package id characters (the shared-framework names are ids of their reference packs).</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageIdCharacters();

    /// <summary>A NuGet version: 1-4 numeric parts, optional prerelease label and build metadata.</summary>
    [GeneratedRegex(@"^\d+(?:\.\d+){0,3}(?:-[0-9A-Za-z][0-9A-Za-z.\-]*)?(?:\+[0-9A-Za-z.\-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NuGetVersionCharacters();
}
