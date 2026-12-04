using System.Globalization;
using Depscan;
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
  "packageFolders": { "{{Escape(System.IO.Path.Combine(root, "pkgs"))}}{{System.IO.Path.DirectorySeparatorChar}}": {} },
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
    public void Resolve_AssetWithNoCachedFile_KeepsTheRestoreEvidence()
    {
        using var fixture = new TempDir();
        // Nothing to read the version from, so the restore output stays the evidence it was.
        WriteAssets(fixture.Path, "System.Text.Json", "8.0.3", ["net8.0"], ("net8.0", "lib/net8.0/System.Text.Json.dll"));
        var resolver = PackageUrlResolver.Create(fixture.Path);

        Assert.Equal("pkg:nuget/System.Text.Json@8.0.3", resolver.Resolve(assembly: "System.Text.Json, Version=8.0.0.0, Culture=neutral", module: "System.Text.Json.dll", symbol: "System.Text.Json.JsonSerializer.Serialize()", location: Location, boundToTreeAssembly: true));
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
}
