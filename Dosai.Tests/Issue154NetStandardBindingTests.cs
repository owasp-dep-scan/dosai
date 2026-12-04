using Depscan;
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
///     its build does; netstandard2.1 keeps the process-wide base, since its code type-forwards
///     the 2.1-only surface to netstandard and no 2.1 contract assembly ships in the package or
///     the SDK.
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
}
