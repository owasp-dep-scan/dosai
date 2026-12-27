using System.Globalization;
using Depscan;
using Depscan.DataFlow;
using Depscan.References;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #148, restore evidence: a package is credited with a call that bound the framework's
///     copy of an assembly only when its restored asset would have won that binding, which is
///     the case when the asset's assembly version is not lower than the bound one. System.Net.Http
///     4.3.0 lists a 4.1.1.0 asset, so on net8.0 (8.0.0.0) and net48 (4.2.0.0) it loses and the
///     call keeps the versionless framework purl, while a package that supplies the bound
///     assembly (System.Text.Json 8.0.3 on net8.0) keeps its versioned purl. Only the target the
///     project's representative framework selects contributes assets, and the data-flow passes
///     take the same decision as <c>methods</c>. Assets are real assemblies emitted into a
///     package folder under the temporary scan root.
/// </summary>
public class Issue148RestoreAssetTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue148-assets-" + Guid.NewGuid().ToString("N"));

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

    private static void Write(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(System.IO.Path.Combine(directory, name), content);
    }

    /// <summary>Emits an assembly of the given name and version at <c>pkgs/&lt;library&gt;/&lt;asset&gt;</c> under the root.</summary>
    private static void EmitAsset(string root, string libraryPath, string assetPath, string assemblyName, string version)
    {
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.Combine(root, "pkgs", libraryPath, assetPath))!;
        Directory.CreateDirectory(directory);
        global::Dosai.Tests.EmitFixture.Emit(directory, assemblyName, $"[assembly: System.Reflection.AssemblyVersion(\"{version}\")] public class Marker {{ }}", assemblyName + ".cs");
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    /// <summary>
    ///     Writes <c>Proj/obj/project.assets.json</c>: one package, the named frameworks, and per
    ///     target the compile asset (<c>_._</c> or an assembly path) the package lists.
    /// </summary>
    private static void WriteAssets(string root, string packageId, string packageVersion, string[] frameworks, params (string Target, string Asset)[] targets)
    {
        var libraryPath = $"{packageId.ToLowerInvariant()}/{packageVersion}";
        var targetJson = string.Join(",", targets.Select(target => $$"""
    "{{target.Target}}": { "{{packageId}}/{{packageVersion}}": { "type": "package", "compile": { "{{target.Asset}}": {} } } }
"""));
        var frameworkJson = string.Join(",", frameworks.Select(framework => $"\"{framework}\": {{}}"));
        Write(System.IO.Path.Combine(root, "Proj"), "Proj.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>{string.Join(";", frameworks)}</TargetFrameworks></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(root, "Proj", "obj"), "project.assets.json", $$"""
{
  "version": 3,
  "targets": {
{{targetJson}}
  },
  "libraries": { "{{packageId}}/{{packageVersion}}": { "type": "package", "path": "{{libraryPath}}" } },
  "packageFolders": { "{{Escape(System.IO.Path.Combine(root, "pkgs") + System.IO.Path.DirectorySeparatorChar)}}": {} },
  "project": { "restore": { "projectPath": "{{Escape(System.IO.Path.Combine(root, "Proj", "Proj.csproj"))}}" }, "frameworks": { {{frameworkJson}} } }
}
""");
    }

    private static string Location => System.IO.Path.Combine("Proj", "Program.cs");

    [Fact]
    public void Resolve_RestoredAssetOlderThanTheBoundFrameworkCopy_KeepsTheVersionlessPurl()
    {
        using var fixture = new TempDir();
        EmitAsset(fixture.Path, "system.net.http/4.3.0", "ref/netstandard1.3/System.Net.Http.dll", "System.Net.Http", "4.1.1.0");
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["net8.0"], ("net8.0", "ref/netstandard1.3/System.Net.Http.dll"));
        var resolver = PackageUrlResolver.Create(fixture.Path);

        // The name-only lookup still names the package; a framework-bound record must not.
        var bound = "System.Net.Http, Version=8.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a";
        Assert.Equal("pkg:nuget/System.Net.Http@4.3.0", resolver.Resolve(assembly: bound, module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: Location));
        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(assembly: bound, module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: Location, boundToTreeAssembly: true));
    }

    [Fact]
    public void Resolve_NetFrameworkAssetOlderThanTheFrameworkCopy_KeepsTheVersionlessPurl()
    {
        using var fixture = new TempDir();
        EmitAsset(fixture.Path, "system.net.http/4.3.0", "ref/net46/System.Net.Http.dll", "System.Net.Http", "4.1.1.0");
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["net48"], ("net48", "ref/net46/System.Net.Http.dll"));
        var resolver = PackageUrlResolver.Create(fixture.Path);

        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(assembly: "System.Net.Http, Version=4.2.0.0, Culture=neutral", module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: Location, boundToTreeAssembly: true));
    }

    [Theory]
    [InlineData("8.0.0.0", "8.0.0.0")]
    [InlineData("8.0.0.3", "8.0.0.0")]
    public void Resolve_RestoredAssetThatSuppliesTheBoundAssembly_KeepsItsVersionedPurl(string assetVersion, string boundVersion)
    {
        using var fixture = new TempDir();
        EmitAsset(fixture.Path, "system.text.json/8.0.3", "lib/net8.0/System.Text.Json.dll", "System.Text.Json", assetVersion);
        WriteAssets(fixture.Path, "System.Text.Json", "8.0.3", ["net8.0"], ("net8.0", "lib/net8.0/System.Text.Json.dll"));
        var resolver = PackageUrlResolver.Create(fixture.Path);

        var bound = string.Create(CultureInfo.InvariantCulture, $"System.Text.Json, Version={boundVersion}, Culture=neutral");
        Assert.Equal("pkg:nuget/System.Text.Json@8.0.3", resolver.Resolve(assembly: bound, module: "System.Text.Json.dll", symbol: "System.Text.Json.JsonSerializer.Serialize()", location: Location, boundToTreeAssembly: true));
    }

    [Fact]
    public void Resolve_AssetWithNoCachedFileOfAPackageTheFrameworkDoesNotSupersede_KeepsTheRestoreEvidence()
    {
        using var fixture = new TempDir();
        // Nothing to read the version from, and net11.0's PackageOverrides.txt lists
        // System.Text.Json only up to 11.0.0: 99.0.0 is not superseded, so the asset may have won.
        WriteAssets(fixture.Path, "System.Text.Json", "99.0.0", ["net11.0"], ("net11.0", "lib/net11.0/System.Text.Json.dll"));
        var resolver = PackageUrlResolver.Create(fixture.Path);

        Assert.Equal("pkg:nuget/System.Text.Json@99.0.0", resolver.Resolve(assembly: "System.Text.Json, Version=11.0.0.0, Culture=neutral", module: "System.Text.Json.dll", symbol: "System.Text.Json.JsonSerializer.Serialize()", location: Location, boundToTreeAssembly: true));
    }

    [Fact]
    public void Resolve_AssetWithNoCachedFileOfAPackageTheFrameworkSupersedes_KeepsTheVersionlessPurl()
    {
        using var fixture = new TempDir();
        // The same tree on a machine whose NuGet cache lacks System.Net.Http 4.3.0 (restored in a
        // container, say): the framework pack lists the package at 4.3.4, so the asset loses
        // whether or not its file can be read, and the answer matches the machine with the cache.
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["net11.0"], ("net11.0", "ref/netstandard1.3/System.Net.Http.dll"));
        var withoutCache = PackageUrlResolver.Create(fixture.Path);
        var bound = "System.Net.Http, Version=11.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a";

        Assert.Equal("pkg:nuget/System.Net.Http", withoutCache.Resolve(assembly: bound, module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: Location, boundToTreeAssembly: true));

        using var withCache = new TempDir();
        EmitAsset(withCache.Path, "system.net.http/4.3.0", "ref/netstandard1.3/System.Net.Http.dll", "System.Net.Http", "4.1.1.0");
        WriteAssets(withCache.Path, "System.Net.Http", "4.3.0", ["net11.0"], ("net11.0", "ref/netstandard1.3/System.Net.Http.dll"));
        Assert.Equal("pkg:nuget/System.Net.Http", PackageUrlResolver.Create(withCache.Path).Resolve(assembly: bound, module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: Location, boundToTreeAssembly: true));
    }

    [Fact]
    public void Resolve_AssetWithNoCachedFileOnANetFrameworkTarget_DoesNotCreditThePackage()
    {
        using var fixture = new TempDir();
        // No override list exists for .NET Framework, so nothing shows the asset beat the bound copy.
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["net48"], ("net48", "ref/net46/System.Net.Http.dll"));
        var resolver = PackageUrlResolver.Create(fixture.Path);

        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(assembly: "System.Net.Http, Version=4.2.0.0, Culture=neutral", module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: Location, boundToTreeAssembly: true));
    }

    [Theory]
    [InlineData("net8.0", 8)]
    [InlineData("net8.0-windows7.0", 8)]
    [InlineData("net11.0/osx-arm64", 11)]
    [InlineData(".NETCoreApp,Version=v9.0", 9)]
    public void MajorOf_ReadsTheModernTargetMajor(string target, int major) => Assert.Equal(major, FrameworkPackageOverrides.MajorOf(target));

    [Theory]
    [InlineData("netcoreapp3.1")]
    [InlineData("net48")]
    [InlineData(".NETFramework,Version=v4.6.2")]
    [InlineData("netstandard2.0")]
    public void MajorOf_HasNoAnswerForOlderTargets(string target) => Assert.Null(FrameworkPackageOverrides.MajorOf(target));

    [Theory]
    [InlineData("10.0.5", "11.0.0", 10, true)]
    [InlineData("11.0.0", "9.0.4", 10, true)]
    [InlineData("9.0.4", "11.0.0", 10, false)]
    [InlineData("10.0.6", "10.0.5", 10, true)]
    [InlineData("12.0.0", "11.0.0", 10, false)]
    public void Closer_PrefersTheTargetMajorThenTheNearestAboveThenBelow(string candidate, string current, int major, bool closer)
        => Assert.Equal(closer, FrameworkPackageOverrides.Closer(Version.Parse(candidate), Version.Parse(current), major));

    [Fact]
    public void Supersedes_AnswersForAMajorWithNoInstalledPackFromTheNearestOne()
    {
        // Any machine that builds the tests has the .NET 11 reference pack and none of major 99:
        // the nearest list answers, so the result is the tree's, not the host's.
        Assert.True(FrameworkPackageOverrides.Supersedes(99, "System.Net.Http", "4.3.0"));
        Assert.False(FrameworkPackageOverrides.Supersedes(99, "System.Text.Json", "99.0.0"));
    }

    [Fact]
    public void Resolve_MultiTargetProject_ReadsOnlyTheRepresentativeTargetsAssets()
    {
        using var fixture = new TempDir();
        // net11.0 lists only a placeholder; the net48 asset would win (a high version) if the
        // targets were merged into one table, as they once were.
        EmitAsset(fixture.Path, "system.net.http/4.3.0", "ref/net46/System.Net.Http.dll", "System.Net.Http", "99.0.0.0");
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["net11.0", "net48"], ("net48", "ref/net46/System.Net.Http.dll"), ("net11.0", "ref/netstandard1.3/_._"));
        var resolver = PackageUrlResolver.Create(fixture.Path);

        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(assembly: "System.Net.Http, Version=11.0.0.0, Culture=neutral", module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: Location, boundToTreeAssembly: true));
    }

    [Fact]
    public void Resolve_SingleNet48TargetWithAWinningAsset_KeepsItsPurl()
    {
        using var fixture = new TempDir();
        EmitAsset(fixture.Path, "system.net.http/4.3.0", "ref/net46/System.Net.Http.dll", "System.Net.Http", "99.0.0.0");
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["net48"], ("net48", "ref/net46/System.Net.Http.dll"));
        var resolver = PackageUrlResolver.Create(fixture.Path);

        Assert.Equal("pkg:nuget/System.Net.Http@4.3.0", resolver.Resolve(assembly: "System.Net.Http, Version=4.2.0.0, Culture=neutral", module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: Location, boundToTreeAssembly: true));
    }

    [Fact]
    public void Resolve_DepsJsonAssemblyVersionOlderThanTheBoundCopy_KeepsTheVersionlessPurl()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(fixture.Path, "App.deps.json", """
{
  "runtimeTarget": { "name": ".NETCoreApp,Version=v8.0" },
  "targets": { ".NETCoreApp,Version=v8.0": { "System.Net.Http/4.3.0": { "runtime": { "lib/netstandard1.3/System.Net.Http.dll": { "assemblyVersion": "4.1.1.0", "fileVersion": "4.6.24705.1" } } } } },
  "libraries": { "System.Net.Http/4.3.0": { "type": "package", "serviceable": true, "sha512": "x", "path": "system.net.http/4.3.0" } }
}
""");
        var resolver = PackageUrlResolver.Create(fixture.Path);

        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(assembly: "System.Net.Http, Version=8.0.0.0, Culture=neutral", module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: "Program.cs", boundToTreeAssembly: true));
    }

    [Fact]
    public void IsFrameworkBound_FollowsTheRegisteredTreeBindings()
    {
        using var fixture = new TempDir();
        Directory.CreateDirectory(fixture.Path);
        var resolver = PackageUrlResolver.Create(fixture.Path);

        // Without compilations nothing is known, so no record is called framework-bound.
        Assert.False(resolver.IsFrameworkBound("System.Net.Http, Version=8.0.0.0", null));
        resolver.RegisterTreeBindings([("Newtonsoft.Json", "x/Newtonsoft.Json.dll")]);
        Assert.True(resolver.IsFrameworkBound("System.Net.Http, Version=8.0.0.0", "System.Net.Http.dll"));
        Assert.False(resolver.IsFrameworkBound("Newtonsoft.Json, Version=13.0.0.0", "Newtonsoft.Json.dll"));
        Assert.False(resolver.IsFrameworkBound(null, null));
    }

    [Fact]
    public void Dataflows_FrameworkBoundCall_CarriesNoReferencedPackagesPurl()
    {
        using var fixture = new TempDir();
        EmitAsset(fixture.Path, "system.net.http/4.3.0", "ref/netstandard1.3/System.Net.Http.dll", "System.Net.Http", "4.1.1.0");
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["net11.0"], ("net11.0", "ref/netstandard1.3/System.Net.Http.dll"));
        Write(System.IO.Path.Combine(fixture.Path, "Proj"), "Program.cs", """
public static class Program
{
    public static async System.Threading.Tasks.Task Main(string[] args)
    {
        var url = System.Console.ReadLine();
        var client = new System.Net.Http.HttpClient();
        System.Console.WriteLine(await client.GetStringAsync(url));
    }
}
""");

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        var sink = Assert.Single(result.Nodes, node => node.IsSink && node.Name == "GetStringAsync");
        Assert.Equal("pkg:nuget/System.Net.Http", sink.Purl);
        Assert.DoesNotContain(result.Nodes, node => node.Purl is not null && node.Purl.Contains("@4.3.0", StringComparison.Ordinal));
        Assert.DoesNotContain(result.PackageReachability, package => package.Purl.Contains("@4.3.0", StringComparison.Ordinal));
        Assert.DoesNotContain(result.DangerousApiReachability, api => api.Purl is not null && api.Purl.Contains("@4.3.0", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_RestoredAssetOlderThanTheFrameworkCopy_KeepsTheVersionlessPurl()
    {
        using var fixture = new TempDir();
        EmitAsset(fixture.Path, "system.net.http/4.3.0", "ref/netstandard1.3/System.Net.Http.dll", "System.Net.Http", "4.1.1.0");
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["net11.0"], ("net11.0", "ref/netstandard1.3/System.Net.Http.dll"));
        Write(System.IO.Path.Combine(fixture.Path, "Proj"), "Program.cs", """
public static class Program
{
    public static void Main()
    {
        System.Console.WriteLine(new System.Net.Http.HttpClient().Timeout);
    }
}
""");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var rows = (result.MethodCalls ?? []).Where(call => call.TargetId!.Contains("HttpClient", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(rows);
        Assert.All(rows, call => Assert.Equal("pkg:nuget/System.Net.Http", call.Purl));
        Assert.DoesNotContain(result.PackageReachability ?? [], package => package.Purl.Contains("@4.3.0", StringComparison.Ordinal));
    }

    [Fact]
    public void IsFrameworkBound_KeysTheTreeCopiesByVersion()
    {
        using var fixture = new TempDir();
        // One family keeps a package's System.Memory 4.0.1.2; another family's call into the
        // framework's System.Memory 8.0.0.0 is not bound to that copy (issue #148).
        EmitAsset(fixture.Path, "system.memory/4.5.5", "lib/net461/System.Memory.dll", "System.Memory", "4.0.1.2");
        var file = System.IO.Path.Combine(fixture.Path, "pkgs", "system.memory/4.5.5", "lib/net461/System.Memory.dll");
        var resolver = PackageUrlResolver.Create(fixture.Path);
        resolver.RegisterTreeBindings([("System.Memory", file)]);

        Assert.False(resolver.IsFrameworkBound("System.Memory, Version=4.0.1.2, Culture=neutral", "System.Memory.dll"));
        Assert.True(resolver.IsFrameworkBound("System.Memory, Version=8.0.0.0, Culture=neutral", "System.Memory.dll"));
        Assert.False(resolver.IsFrameworkBound(null, "System.Memory.dll"));
    }

    [Fact]
    public void FrameworkBoundName_JudgesTheAssetByTheKeptFrameworkCopyNotTheCalleesAssemblyRef()
    {
        using var fixture = new TempDir();
        Directory.CreateDirectory(fixture.Path);
        // A dependency compiled against System.Net.Http 4.1.1.0 calls HttpClient; the app binds the
        // framework's copy. The restored 4.3.0 package's 4.1.1.0 asset equals the AssemblyRef
        // version, and must still lose to the copy the compilation kept (issue #148).
        EmitAsset(fixture.Path, "system.net.http/4.3.0", "ref/netstandard1.3/System.Net.Http.dll", "System.Net.Http", "4.1.1.0");
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["net11.0"], ("net11.0", "ref/netstandard1.3/System.Net.Http.dll"));
        var resolver = PackageUrlResolver.Create(fixture.Path);
        var references = new CompilationReferenceSet(FrameworkReferences.ForTree(fixture.Path).References);
        resolver.RegisterKeptReferences([references]);

        Assert.True(resolver.TryGetFrameworkBoundName("System.Net.Http, Version=4.1.1.0", out var name));
        Assert.Equal("System.Net.Http", name);
        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(name, null, "System.Net.Http.HttpClient.GetStringAsync(string)", "System.Net.Http", "System.Net.Http.HttpClient", Location, boundToTreeAssembly: true));

        // A name nothing kept has no bound version, so the asset cannot be shown to have won.
        EmitAsset(fixture.Path, "system.net.http.unlisted/4.3.0", "lib/net46/System.Net.Http.Unlisted.dll", "System.Net.Http.Unlisted", "99.0.0.0");
        Assert.True(resolver.TryGetFrameworkBoundName("System.Net.Http.Unlisted, Version=4.1.1.0", out var unlisted));
        Assert.Null(resolver.Resolve(unlisted, null, null, null, null, Location, boundToTreeAssembly: true));
    }

    [Fact]
    public void Resolve_RestoreTargetsKeyedInTheLongForm_ReadsOnlyTheRepresentativeTarget()
    {
        using var fixture = new TempDir();
        // The project lists netcoreapp3.1 while its targets key is .NETCoreApp,Version=v3.1; the
        // net462 target's asset would win if every target were merged, as when no key matched.
        EmitAsset(fixture.Path, "system.net.http/4.3.0", "ref/net46/System.Net.Http.dll", "System.Net.Http", "99.0.0.0");
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["netcoreapp3.1", "net462"], (".NETFramework,Version=v4.6.2", "ref/net46/System.Net.Http.dll"), (".NETCoreApp,Version=v3.1", "ref/netstandard1.3/_._"));
        var resolver = PackageUrlResolver.Create(fixture.Path);

        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(assembly: "System.Net.Http, Version=4.2.0.0, Culture=neutral", module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: Location, boundToTreeAssembly: true));
    }

    [Fact]
    public void Resolve_RestoreTargetWithAPlatformVersion_IsTheProjectsPlatformFramework()
    {
        using var fixture = new TempDir();
        EmitAsset(fixture.Path, "system.net.http/4.3.0", "ref/net46/System.Net.Http.dll", "System.Net.Http", "99.0.0.0");
        WriteAssets(fixture.Path, "System.Net.Http", "4.3.0", ["net8.0-windows", "net48"], ("net48", "ref/net46/System.Net.Http.dll"), ("net8.0-windows7.0", "ref/netstandard1.3/_._"));
        var resolver = PackageUrlResolver.Create(fixture.Path);

        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(assembly: "System.Net.Http, Version=8.0.0.0, Culture=neutral", module: "System.Net.Http.dll", symbol: "System.Net.Http.HttpClient.get_Timeout()", location: Location, boundToTreeAssembly: true));
    }

    [Fact]
    public void Dataflows_FrameworkBoundCallOnAConstructedGenericType_CarriesNoReferencedPackagesPurl()
    {
        using var fixture = new TempDir();
        // The callee's containing type is a constructed generic, whose display form differs from
        // the node's fully qualified symbol; the framework-bound decision must still apply.
        EmitAsset(fixture.Path, "system.collections.concurrent/4.3.0", "lib/netstandard1.3/System.Collections.Concurrent.dll", "System.Collections.Concurrent", "4.0.12.0");
        WriteAssets(fixture.Path, "System.Collections.Concurrent", "4.3.0", ["net11.0"], ("net11.0", "lib/netstandard1.3/System.Collections.Concurrent.dll"));
        Write(System.IO.Path.Combine(fixture.Path, "Proj"), "Program.cs", """
public static class Program
{
    public static void Main(string[] args)
    {
        var text = System.Console.ReadLine();
        var map = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        map.TryAdd(text, 1);
        System.Diagnostics.Process.Start(text);
    }
}
""");

        var patterns = System.IO.Path.Combine(fixture.Path, "patterns.json");
        File.WriteAllText(patterns, """{ "sinks": [ { "kind": "Method", "match": "Contains", "pattern": "ConcurrentDictionary", "category": "sql" } ] }""");

        var result = DataFlowAnalyzer.Analyze(fixture.Path, patterns);

        var sink = Assert.Single(result.Nodes, node => node.IsSink && node.Symbol is not null && node.Symbol.Contains("ConcurrentDictionary", StringComparison.Ordinal));
        Assert.Equal("pkg:nuget/System.Collections", sink.Purl);
        Assert.DoesNotContain(result.Nodes, node => node.Purl is not null && node.Purl.Contains("System.Collections.Concurrent@", StringComparison.Ordinal));
    }
}
