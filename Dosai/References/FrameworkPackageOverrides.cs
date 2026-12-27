using System.Collections.Concurrent;
using System.Globalization;

namespace Depscan.References;

/// <summary>
///     The package versions a .NET framework supersedes (issue #148). A reference pack carries
///     <c>data/PackageOverrides.txt</c>, one <c>PackageId|Version</c> per line: the SDK drops a
///     package's assets when the framework supplies the package at that version or a higher one,
///     which is how System.Net.Http 4.3.0 loses to the 8.0.0.0 copy in a net8.0 app without any
///     file being read. The list is a fact about the target framework, so it decides a restored
///     asset whose file is not in this machine's NuGet cache the way it decides it on the machine
///     that restored the tree. Read from the highest installed pack of the target's major, for
///     every shared framework the project uses: the ASP.NET Core and Windows Desktop packs carry
///     lists of their own (Microsoft.Extensions.Logging.Abstractions is superseded by
///     Microsoft.AspNetCore.App, not by Microsoft.NETCore.App).
/// </summary>
internal static class FrameworkPackageOverrides
{
    private const string BaseFramework = "Microsoft.NETCore.App";

    private static readonly ConcurrentDictionary<(string Pack, int Major), Dictionary<string, Version>?> ByMajor = new();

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
    ///     The reference pack that carries a shared framework's override list, or null for a
    ///     framework that has none (the Windows Desktop sub-frameworks share the one pack).
    /// </summary>
    internal static string? PackOf(string framework) => framework switch
    {
        BaseFramework => "Microsoft.NETCore.App.Ref",
        "Microsoft.AspNetCore.App" => "Microsoft.AspNetCore.App.Ref",
        "Microsoft.WindowsDesktop.App" or "Microsoft.WindowsDesktop.App.WPF" or "Microsoft.WindowsDesktop.App.WindowsForms" => "Microsoft.WindowsDesktop.App.Ref",
        _ => null,
    };

    /// <summary>
    ///     Whether the frameworks of this major supersede the package: true when any of their
    ///     lists names the package at the version or above, false when none does, null when there
    ///     is no list to ask (none of the frameworks' reference packs is installed at all).
    ///     <paramref name="frameworks" /> are the project's shared frameworks (the
    ///     <c>frameworkReferences</c> of its restore output); Microsoft.NETCore.App is always
    ///     asked. When the target's own major has no pack of a framework on this machine, the
    ///     nearest installed major's list answers, a higher one before a lower one: the lists of
    ///     neighbouring majors name the same packages, so the answer stays the tree's rather than
    ///     the host's. Only a framework with no installed pack of any major is skipped.
    /// </summary>
    public static bool? Supersedes(int major, string packageId, string packageVersion, IReadOnlyCollection<string>? frameworks = null)
    {
        var packs = new List<string> { PackOf(BaseFramework)! };
        if (frameworks is not null)
        {
            foreach (var framework in frameworks.Order(StringComparer.Ordinal))
            {
                if (PackOf(framework) is { } pack && !packs.Contains(pack))
                {
                    packs.Add(pack);
                }
            }
        }

        var asked = false;
        var superseded = false;
        foreach (var pack in packs)
        {
            if (ByMajor.GetOrAdd((pack, major), static key => Load(key.Pack, key.Major)) is not { } overrides)
            {
                continue;
            }

            asked = true;
            superseded |= overrides.TryGetValue(packageId, out var listed) && ParseCore(packageVersion) is { } version && version <= listed;
        }

        return asked ? superseded : null;
    }

    private static Dictionary<string, Version>? Load(string packName, int major)
    {
        try
        {
            string? best = null;
            Version? bestVersion = null;
            foreach (var packs in FrameworkReferences.PackDirectories())
            {
                var pack = Path.Combine(packs, packName);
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
