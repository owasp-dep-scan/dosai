using System.Collections.Concurrent;
using System.Globalization;

namespace Depscan;

/// <summary>
///     The package versions a .NET framework supersedes (issue #148). A reference pack carries
///     <c>data/PackageOverrides.txt</c>, one <c>PackageId|Version</c> per line: the SDK drops a
///     package's assets when the framework supplies the package at that version or a higher one,
///     which is how System.Net.Http 4.3.0 loses to the 8.0.0.0 copy in a net8.0 app without any
///     file being read. The list is a fact about the target framework, so it decides a restored
///     asset whose file is not in this machine's NuGet cache the way it decides it on the machine
///     that restored the tree. Read from the highest installed pack of the target's major.
/// </summary>
internal static class FrameworkPackageOverrides
{
    private static readonly ConcurrentDictionary<int, Dictionary<string, Version>?> ByMajor = new();

    /// <summary>
    ///     The major version of a modern .NET target (<c>net8.0</c>, <c>net8.0-windows7.0</c>, a
    ///     RID-specific targets key, <c>.NETCoreApp,Version=v8.0</c>); null for anything older or
    ///     of another family, which have no override list.
    /// </summary>
    public static int? MajorOf(string? target)
    {
        if (string.IsNullOrEmpty(target))
        {
            return null;
        }

        var span = target.AsSpan();
        if (span.IndexOf('/') is var slash and >= 0)
        {
            span = span[..slash];
        }

        const string Versioned = ".NETCoreApp,Version=v";
        if (span.StartsWith(Versioned, StringComparison.OrdinalIgnoreCase))
        {
            span = span[Versioned.Length..];
        }
        else if (span.Length > 3 && span.StartsWith("net", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(span[3]))
        {
            span = span[3..];
        }
        else
        {
            return null;
        }

        var dot = span.IndexOf('.');
        return dot > 0 && int.TryParse(span[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var major) && major >= 5 ? major : null;
    }

    /// <summary>
    ///     Whether the framework of this major supersedes the package: true when its list names
    ///     the package at the version or above, false when it does not, null when there is no
    ///     list to ask (no Microsoft.NETCore.App.Ref pack is installed at all). When the target's
    ///     own major has no pack on this machine, the nearest installed major's list answers,
    ///     a higher one before a lower one: the lists of neighbouring majors name the same
    ///     packages, so the answer stays the tree's rather than the host's.
    /// </summary>
    public static bool? Supersedes(int major, string packageId, string packageVersion)
    {
        var overrides = ByMajor.GetOrAdd(major, Load);
        if (overrides is null)
        {
            return null;
        }

        return overrides.TryGetValue(packageId, out var superseded) && ParseCore(packageVersion) is { } version && version <= superseded;
    }

    private static Dictionary<string, Version>? Load(int major)
    {
        try
        {
            string? best = null;
            Version? bestVersion = null;
            foreach (var packs in FrameworkReferences.PackDirectories())
            {
                var pack = Path.Combine(packs, "Microsoft.NETCore.App.Ref");
                if (!Directory.Exists(pack))
                {
                    continue;
                }

                foreach (var directory in Directory.EnumerateDirectories(pack).Order(StringComparer.Ordinal))
                {
                    if (ParseCore(Path.GetFileName(directory)) is { } version && Closer(version, bestVersion, major)
                        && File.Exists(Path.Combine(directory, "data", "PackageOverrides.txt")))
                    {
                        best = Path.Combine(directory, "data", "PackageOverrides.txt");
                        bestVersion = version;
                    }
                }
            }

            if (best is null)
            {
                return null;
            }

            var overrides = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadLines(best))
            {
                var bar = line.IndexOf('|', StringComparison.Ordinal);
                if (bar > 0 && ParseCore(line[(bar + 1)..].Trim()) is { } version)
                {
                    overrides[line[..bar].Trim()] = version;
                }
            }

            return overrides;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Whether pack <paramref name="candidate" /> answers for <paramref name="major" /> better
    ///     than <paramref name="current" />: the target's own major first (its highest patch), then
    ///     the nearest major above, then the nearest below.
    /// </summary>
    internal static bool Closer(Version candidate, Version? current, int major)
    {
        if (current is null)
        {
            return true;
        }

        static int Rank(int candidateMajor, int major) => candidateMajor == major ? 0 : candidateMajor > major ? 2 * (candidateMajor - major) - 1 : 2 * (major - candidateMajor);
        var candidateRank = Rank(candidate.Major, major);
        var currentRank = Rank(current.Major, major);
        return candidateRank != currentRank ? candidateRank < currentRank : candidate > current;
    }

    /// <summary>The numeric part of a NuGet version (a prerelease or build suffix is dropped), padded to three parts for comparison.</summary>
    private static Version? ParseCore(string value)
    {
        var end = value.AsSpan().IndexOfAny('-', '+');
        var core = end >= 0 ? value[..end] : value;
        return Version.TryParse(core, out var version) ? new Version(version.Major, Math.Max(version.Minor, 0), Math.Max(version.Build, 0), Math.Max(version.Revision, 0)) : null;
    }
}
