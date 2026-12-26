using Depscan;
using Depscan.Projects;
using Depscan.References;
using Depscan.Source;
using Xunit;
using Xunit.Sdk;

namespace Depscan.Tests;

/// <summary>
///     Issue #154: a netstandard2.0 tree used to bind against Dosai's own .NET runtime, which
///     shadowed the package assemblies the build compiles against: System.Memory's
///     <c>MemoryExtensions</c> resolved through a runtime facade and the calls were credited to
///     <c>pkg:nuget/System.Runtime</c>, and Microsoft.Bcl.AsyncInterfaces collided with the
///     runtime's own copy of the type so every call came back unresolved. A netstandard2.0 tree
///     now binds the NETStandard.Library reference assemblies from the NuGet cache, exactly as
///     its build does. netstandard1.x binds the same 2.0 set, and netstandard2.1 binds the 2.1
///     contract set of the NETStandard.Library.Ref package (NuGet cache or the .NET packs folder).
///     Package-dependent cases skip where the machine's cache lacks the package.
/// </summary>
public class Issue154NetStandardBindingTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue154-" + Guid.NewGuid().ToString("N"));

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static string Write(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string NuGetCache() =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    private static string CachedPackageAssembly(string packageId, string version, string tfm, string assemblyFileName) =>
        System.IO.Path.Combine(NuGetCache(), packageId.ToLowerInvariant(), version, "lib", tfm, assemblyFileName);

    private const string MemorySource = """
using System;

public static class Text
{
    public static int TrimmedLength(string text)
    {
        return text.AsSpan().Trim().Length;
    }
}
""";

    private const string AsyncSource = """
using System.Collections.Generic;
using System.Threading.Tasks;

public static class Items
{
    public static async Task<bool> Any(IAsyncEnumerable<int> items)
    {
        var walker = items.GetAsyncEnumerator();
        try
        {
            return await walker.MoveNextAsync();
        }
        finally
        {
            await walker.DisposeAsync();
        }
    }
}
""";

    private static string MemoryAssets(string cacheFolder) => $$"""
{
  "version": 3,
  "project": { "version": "1.0.0" },
  "packageFolders": { "{{cacheFolder.Replace('\\', '/')}}/": {} },
  "libraries": {
    "System.Memory/4.5.5": { "type": "package", "path": "system.memory/4.5.5" },
    "NETStandard.Library/2.0.3": { "type": "package", "path": "netstandard.library/2.0.3" }
  },
  "targets": {
    "netstandard2.0": {
      "System.Memory/4.5.5": {
        "type": "package",
        "compile": { "lib/netstandard2.0/System.Memory.dll": {} }
      }
    }
  }
}
""";

    private static string AsyncAssets(string cacheFolder) => $$"""
{
  "version": 3,
  "project": { "version": "1.0.0" },
  "packageFolders": { "{{cacheFolder.Replace('\\', '/')}}/": {} },
  "libraries": {
    "Microsoft.Bcl.AsyncInterfaces/8.0.0": { "type": "package", "path": "microsoft.bcl.asyncinterfaces/8.0.0" }
  },
  "targets": {
    "netstandard2.0": {
      "Microsoft.Bcl.AsyncInterfaces/8.0.0": {
        "type": "package",
        "compile": { "lib/netstandard2.0/Microsoft.Bcl.AsyncInterfaces.dll": {} }
      }
    }
  }
}
""";

    [SkippableFact]
    public void Methods_NetStandardTree_SystemMemoryCalls_CarryThePackagePurl()
    {
        var memoryAssembly = CachedPackageAssembly("System.Memory", "4.5.5", "netstandard2.0", "System.Memory.dll");
        Skip.IfNot(File.Exists(memoryAssembly), "system.memory 4.5.5 is not in the NuGet cache");
        Skip.If(FrameworkReferences.ResolveNetStandardReferenceAssemblies([NuGetCache()]) is null, "netstandard.library is not in the NuGet cache");
        using var fixture = new TempDir();
        Write(fixture.Path, "Memory.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"System.Memory\" Version=\"4.5.5\" /></ItemGroup></Project>\n");
        Write(fixture.Path, "Text.cs", MemorySource);
        Write(System.IO.Path.Combine(fixture.Path, "obj"), "project.assets.json", MemoryAssets(NuGetCache()));

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Every span call binds the package's own assembly, and every purl names its package -
        // not the runtime facade that used to shadow it.
        var spanCalls = (result.MethodCalls ?? []).Where(call => call.TargetId!.Contains("MemoryExtensions", StringComparison.Ordinal) || call.TargetId!.Contains("ReadOnlySpan<T>.get_Length", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(spanCalls);
        Assert.All(spanCalls, call =>
        {
            Assert.Equal("System.Memory.dll", call.Module);
            Assert.Equal("pkg:nuget/System.Memory@4.5.5", call.Purl);
        });
        var reachability = Assert.Single(result.PackageReachability!, package => package.Purl == "pkg:nuget/System.Memory@4.5.5");
        Assert.True(reachability.Reachable);
        Assert.Contains(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("come from the netstandard reference assemblies (NETStandard.Library", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void Methods_NetStandardTree_BclAsyncInterfacesCalls_BindAndCarryThePackagePurl()
    {
        var asyncAssembly = CachedPackageAssembly("Microsoft.Bcl.AsyncInterfaces", "8.0.0", "netstandard2.0", "Microsoft.Bcl.AsyncInterfaces.dll");
        Skip.IfNot(File.Exists(asyncAssembly), "microsoft.bcl.asyncinterfaces 8.0.0 is not in the NuGet cache");
        Skip.If(FrameworkReferences.ResolveNetStandardReferenceAssemblies([NuGetCache()]) is null, "netstandard.library is not in the NuGet cache");
        using var fixture = new TempDir();
        Write(fixture.Path, "Async.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"Microsoft.Bcl.AsyncInterfaces\" Version=\"8.0.0\" /></ItemGroup></Project>\n");
        Write(fixture.Path, "Items.cs", AsyncSource);
        Write(System.IO.Path.Combine(fixture.Path, "obj"), "project.assets.json", AsyncAssets(NuGetCache()));

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The calls bound to nothing while the runtime's own copy of IAsyncEnumerable<T> sat
        // beside the package's; against the netstandard base the package is the only provider.
        var asyncCalls = (result.MethodCalls ?? []).Where(call => call.TargetId!.Contains("GetAsyncEnumerator", StringComparison.Ordinal) || call.TargetId!.Contains("MoveNextAsync", StringComparison.Ordinal) || call.TargetId!.Contains("DisposeAsync", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(asyncCalls);
        Assert.All(asyncCalls, call => Assert.DoesNotContain("Unresolved:", call.TargetId!, StringComparison.Ordinal));
        Assert.All(asyncCalls, call =>
        {
            Assert.Equal("Microsoft.Bcl.AsyncInterfaces.dll", call.Module);
            Assert.Equal("pkg:nuget/Microsoft.Bcl.AsyncInterfaces@8.0.0", call.Purl);
        });
        Assert.Contains(result.PackageReachability ?? [], package => package.Purl == "pkg:nuget/Microsoft.Bcl.AsyncInterfaces@8.0.0" && package.Reachable);
    }

    /// <summary>A package cache holding links to the named package folders of the real one (a missing pack is simulated by leaving it out).</summary>
    private static string CacheWith(TempDir holder, params string[] packageIds)
    {
        var cache = System.IO.Path.Combine(holder.Path, "cache");
        Directory.CreateDirectory(cache);
        foreach (var id in packageIds)
        {
            var source = System.IO.Path.Combine(NuGetCache(), id);
            Skip.IfNot(Directory.Exists(source), $"{id} is not in the NuGet cache");
            try
            {
                Directory.CreateSymbolicLink(System.IO.Path.Combine(cache, id), source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Skip.If(true, "symbolic links are not available");
            }
        }

        return cache;
    }

    private static void FakeNet4xPackage(string cache, string tfm, string version, string folder)
    {
        var directory = System.IO.Path.Combine(cache, "microsoft.netframework.referenceassemblies." + tfm, version, "build", ".NETFramework", folder);
        Directory.CreateDirectory(directory);
        File.WriteAllText(System.IO.Path.Combine(directory, "mscorlib.dll"), "x");
    }

    [Fact]
    public void NearestNet4xPack_PrefersTheLowestHigherVersionThenTheHighestLower()
    {
        using var holder = new TempDir();
        var cache = System.IO.Path.Combine(holder.Path, "cache");
        FakeNet4xPackage(cache, "net462", "1.0.3", "v4.6.2");
        FakeNet4xPackage(cache, "net48", "1.0.3", "v4.8");
        FakeNet4xPackage(cache, "net472", "1.0.3", "v4.7.2");

        var forNet452 = FrameworkReferences.ResolveNearestNetFrameworkReferenceAssemblies(new FrameworkPreprocessorDefines.FrameworkVersion(4, 5, 2), [cache]);
        Assert.Equal("Microsoft.NETFramework.ReferenceAssemblies.net462", forNet452!.Value.PackageId);
        Assert.Equal("4.6.2", forNet452.Value.TargetVersionText);

        var forNet47 = FrameworkReferences.ResolveNearestNetFrameworkReferenceAssemblies(new FrameworkPreprocessorDefines.FrameworkVersion(4, 7, 0), [cache]);
        Assert.Equal("Microsoft.NETFramework.ReferenceAssemblies.net472", forNet47!.Value.PackageId);

        // Nothing above 4.8: the highest cached version below it serves.
        var forNet481 = FrameworkReferences.ResolveNearestNetFrameworkReferenceAssemblies(new FrameworkPreprocessorDefines.FrameworkVersion(4, 8, 1), [cache]);
        Assert.Equal("Microsoft.NETFramework.ReferenceAssemblies.net48", forNet481!.Value.PackageId);

        Assert.Null(FrameworkReferences.ResolveNearestNetFrameworkReferenceAssemblies(new FrameworkPreprocessorDefines.FrameworkVersion(4, 5, 2), [System.IO.Path.Combine(holder.Path, "none")]));
    }

    private const string TimeSpanSource = "using System;\npublic static class Clock { public static TimeSpan Delay() => TimeSpan.FromSeconds(5); }\n";

    private static void WriteLegacyAndModern(string root)
    {
        Write(System.IO.Path.Combine(root, "Legacy"), "Legacy.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net452</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(root, "Legacy"), "Timer.cs", TimeSpanSource.Replace("Clock", "LegacyClock", StringComparison.Ordinal));
        Write(System.IO.Path.Combine(root, "Modern"), "Modern.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(root, "Modern"), "Clock.cs", TimeSpanSource);
    }

    [SkippableFact]
    public void Methods_Net452Family_WithoutItsPack_BindsTheNearestCachedNet4xPack()
    {
        using var fixture = new TempDir();
        using var holder = new TempDir();
        var cache = CacheWith(holder, "microsoft.netframework.referenceassemblies.net462");
        WriteLegacyAndModern(fixture.Path);

        using var _ = FrameworkReferences.OverrideNuGetRootForTesting(cache);
        FrameworkReferences.ResetTreeCache();
        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // net452 has no TimeSpan.FromSeconds(long); only a .NET 9+ base would pick it.
        var legacy = Assert.Single(result.MethodCalls ?? [], call => call.TargetId!.Contains("TimeSpan.FromSeconds", StringComparison.Ordinal) && (call.Path ?? string.Empty).Contains("Timer.cs", StringComparison.Ordinal));
        Assert.Contains("FromSeconds(double)", legacy.TargetId, StringComparison.Ordinal);
        Assert.Contains(result.Diagnostics ?? [], diagnostic =>
            diagnostic.Contains("the nearest cached .NET Framework reference assemblies (Microsoft.NETFramework.ReferenceAssemblies.net462", StringComparison.Ordinal)
            && diagnostic.Contains("stand in for 'net452'", StringComparison.Ordinal));
        FrameworkReferences.ResetTreeCache();
    }

    [SkippableFact]
    public void Methods_Net452Family_WithNoNet4xPack_BindsTheTreeRepresentativeBaseNotDosaisRuntime()
    {
        using var fixture = new TempDir();
        using var holder = new TempDir();
        var cache = CacheWith(holder);
        WriteLegacyAndModern(fixture.Path);

        using var _ = FrameworkReferences.OverrideNuGetRootForTesting(cache);
        FrameworkReferences.ResetTreeCache();
        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Contains(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("binds the base framework references of the tree's representative target 'net8.0'", StringComparison.Ordinal));
        FrameworkReferences.ResetTreeCache();
    }

    [SkippableFact]
    public void Methods_Net4xFamily_SharedFrameworkNote_NamesOnlyItsOwnProjects()
    {
        Skip.IfNot(Directory.Exists(System.IO.Path.Combine(NuGetCache(), "microsoft.netframework.referenceassemblies.net48")), "net48 reference assemblies are not in the NuGet cache");
        using var fixture = new TempDir();
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Legacy.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Timer.cs", TimeSpanSource.Replace("Clock", "LegacyClock", StringComparison.Ordinal));
        Write(System.IO.Path.Combine(fixture.Path, "Web"), "Web.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Web"), "Clock.cs", TimeSpanSource);

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The Web project belongs to the modern family; the net4x family says nothing about it.
        Assert.DoesNotContain(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("was not layered over the .NET Framework reference assemblies", StringComparison.Ordinal));
    }

    [Fact]
    public void Detect_WithAProjectFilter_SeesOnlyTheAcceptedProjects()
    {
        using var fixture = new TempDir();
        Write(System.IO.Path.Combine(fixture.Path, "Web"), "Web.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Legacy.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>\n");

        Assert.Contains(TreeFrameworks.Detect(fixture.Path), framework => framework.Name == "Microsoft.AspNetCore.App");
        Assert.Empty(TreeFrameworks.Detect(fixture.Path, project => project.EndsWith("Legacy.csproj", StringComparison.Ordinal)));
    }

    private static string Assets(string cacheFolder, string target, string library, string compile) => $$"""
{
  "version": 3,
  "project": { "version": "1.0.0" },
  "packageFolders": { "{{cacheFolder.Replace('\\', '/')}}/": {} },
  "libraries": {
    "{{library}}": { "type": "package", "path": "{{library.ToLowerInvariant()}}" }
  },
  "targets": {
    "{{target}}": {
      "{{library}}": { "type": "package", "compile": { "{{compile}}": {} } }
    }
  }
}
""";

    [SkippableFact]
    public void Methods_NetStandard16Tree_SystemMemoryCalls_BindThePackageNotARuntimeFacade()
    {
        Skip.IfNot(File.Exists(CachedPackageAssembly("System.Memory", "4.5.5", "netstandard1.1", "System.Memory.dll")), "system.memory 4.5.5 is not in the NuGet cache");
        Skip.If(FrameworkReferences.ResolveNetStandardReferenceAssemblies([NuGetCache()]) is null, "netstandard.library is not in the NuGet cache");
        using var fixture = new TempDir();
        Write(fixture.Path, "Memory.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>netstandard1.6</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"System.Memory\" Version=\"4.5.5\" /></ItemGroup></Project>\n");
        Write(fixture.Path, "Text.cs", MemorySource);
        Write(System.IO.Path.Combine(fixture.Path, "obj"), "project.assets.json", Assets(NuGetCache(), "netstandard1.6", "System.Memory/4.5.5", "lib/netstandard1.1/System.Memory.dll"));

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var spanCalls = (result.MethodCalls ?? []).Where(call => call.TargetId!.Contains("MemoryExtensions", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(spanCalls);
        Assert.All(spanCalls, call =>
        {
            Assert.Equal("System.Memory.dll", call.Module);
            Assert.Equal("pkg:nuget/System.Memory@4.5.5", call.Purl);
        });
        Assert.Contains(result.PackageReachability ?? [], package => package.Purl == "pkg:nuget/System.Memory@4.5.5");
    }

    [Fact]
    public void NetStandard21Pack_ResolvesFromTheCacheOrThePacksFolder_HighestVersionFirst()
    {
        using var holder = new TempDir();
        var cache = System.IO.Path.Combine(holder.Path, "cache");
        var packs = System.IO.Path.Combine(holder.Path, "packs");
        foreach (var (root, folder, version) in new[] { (cache, "netstandard.library.ref", "2.1.0"), (packs, "NETStandard.Library.Ref", "2.1.1") })
        {
            var directory = System.IO.Path.Combine(root, folder, version, "ref", "netstandard2.1");
            Directory.CreateDirectory(directory);
            File.WriteAllText(System.IO.Path.Combine(directory, "netstandard.dll"), "x");
        }

        Assert.Equal("2.1.1", FrameworkReferences.ResolveNetStandard21ReferenceAssemblies([cache], [packs])!.Value.Version);
        Assert.Equal("2.1.0", FrameworkReferences.ResolveNetStandard21ReferenceAssemblies([cache], [])!.Value.Version);
        Assert.Null(FrameworkReferences.ResolveNetStandard21ReferenceAssemblies([], []));
    }

    [SkippableFact]
    public void Methods_NetStandard21Tree_BindsTheNetStandard21ContractSet()
    {
        Skip.If(FrameworkReferences.ResolveNetStandard21ReferenceAssemblies([NuGetCache()], FrameworkReferences.PackDirectories()) is null, "NETStandard.Library.Ref is neither in the NuGet cache nor in the .NET packs folder");
        using var fixture = new TempDir();
        Write(fixture.Path, "Async.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>netstandard2.1</TargetFramework></PropertyGroup></Project>\n");
        Write(fixture.Path, "Items.cs", AsyncSource);

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // IAsyncEnumerable<T> lives in netstandard.dll 2.1: the calls bind, with no package.
        var asyncCalls = (result.MethodCalls ?? []).Where(call => call.TargetId!.Contains("MoveNextAsync", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(asyncCalls);
        Assert.DoesNotContain(asyncCalls, call => call.TargetId!.Contains("Unresolved:", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("NETStandard.Library.Ref", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void Methods_UnrestoredNetStandard20Tree_LeavesPackageCallsUnresolved()
    {
        Skip.If(FrameworkReferences.ResolveNetStandardReferenceAssemblies([NuGetCache()]) is null, "netstandard.library is not in the NuGet cache");
        using var fixture = new TempDir();
        Write(fixture.Path, "Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"System.Text.Json\" Version=\"8.0.3\" /></ItemGroup></Project>\n");
        Write(fixture.Path, "Json.cs", "using System;\nusing System.Text.Json;\npublic static class J { public static string S(int v) => JsonSerializer.Serialize(v); public static int T(string text) => text.AsSpan().Trim().Length; }\n");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Documented in docs/compiler-engineering.md: nothing restored, so the contract set that
        // owns the base carries no System.Text.Json and the call stays unresolved.
        Assert.Contains(result.MethodCalls ?? [], call => call.TargetId!.StartsWith("Unresolved:", StringComparison.Ordinal) && call.Purl is null);
    }
}
