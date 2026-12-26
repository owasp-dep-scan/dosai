using System.Runtime.CompilerServices;
using Depscan.Model;
using Depscan.Projects;
using Depscan.References;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #74: global usings beyond the base SDK list, tree framework-reference packs, and
///     their diagnostics. Fixtures are written to temporary directories; nothing here restores
///     packages or depends on which SDKs are installed, except the explicitly skipped
///     installed-pack tests.
/// </summary>
public class Issue74BindingTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue74-" + Guid.NewGuid().ToString("N"));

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

    private const string Net8Csproj = """
<Project Sdk="{0}">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
""";

    [Fact]
    public void GlobalUsings_WebSdk_AddsTheNineWebUsings()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "web.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk.Web"));
        Write(fixture.Path, "Program.cs", "var builder = WebApplication.CreateBuilder(args);");

        var decision = GlobalUsings.Resolve(fixture.Path);
        Assert.True(decision.Enabled);
        var text = decision.Tree!.GetText().ToString();
        foreach (var expected in new[]
                 {
                     "global using Microsoft.AspNetCore.Builder;", "global using Microsoft.AspNetCore.Hosting;", "global using Microsoft.AspNetCore.Http;",
                     "global using Microsoft.AspNetCore.Routing;", "global using Microsoft.Extensions.Configuration;", "global using Microsoft.Extensions.DependencyInjection;",
                     "global using Microsoft.Extensions.Hosting;", "global using Microsoft.Extensions.Logging;", "global using System.Net.Http.Json;"
                 })
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GlobalUsings_WorkerAndWindowsFormsSdkLists_AndTheBaseSdkDifferences()
    {
        using var worker = new TempDir();
        Write(worker.Path, "worker.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk.Worker"));
        var workerText = GlobalUsings.Resolve(worker.Path).Tree!.GetText().ToString();
        Assert.Contains("global using Microsoft.Extensions.Hosting;", workerText, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.AspNetCore", workerText, StringComparison.Ordinal);

        using var forms = new TempDir();
        Write(forms.Path, "forms.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <UseWindowsForms>true</UseWindowsForms>
  </PropertyGroup>
</Project>
""");
        var formsText = GlobalUsings.Resolve(forms.Path).Tree!.GetText().ToString();
        Assert.Contains("global using System.Windows.Forms;", formsText, StringComparison.Ordinal);
        Assert.Contains("global using System.Drawing;", formsText, StringComparison.Ordinal);

        // .NET 11's base list adds System.Net.Http.Json; .NET Framework's drops System.Net.Http.
        using var net11 = new TempDir();
        Write(net11.Path, "app.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk").Replace("net8.0", "net11.0"));
        var net11Text = GlobalUsings.Resolve(net11.Path).Tree!.GetText().ToString();
        Assert.Equal(1, net11Text.Split("System.Net.Http.Json", StringSplitOptions.RemoveEmptyEntries).Length - 1);

        using var net472 = new TempDir();
        Write(net472.Path, "legacy.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net472</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
""");
        var net472Text = GlobalUsings.Resolve(net472.Path).Tree!.GetText().ToString();
        Assert.DoesNotContain("global using System.Net.Http;", net472Text, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalUsings_BlazorWebAssemblySdkList_AndTheNet11BaseDifference()
    {
        // Microsoft.NET.Sdk.BlazorWebAssembly's Sdk.props adds the three Microsoft.Extensions
        // usings its Web and Worker siblings declare, gated on ImplicitUsings and C#; without
        // them a recomputed set loses every AddScoped-style DI call (issue #100).
        using var blazor = new TempDir();
        Write(blazor.Path, "blazor.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk.BlazorWebAssembly"));
        var blazorText = GlobalUsings.Resolve(blazor.Path).Tree!.GetText().ToString();
        Assert.Contains("global using Microsoft.Extensions.Configuration;", blazorText, StringComparison.Ordinal);
        Assert.Contains("global using Microsoft.Extensions.DependencyInjection;", blazorText, StringComparison.Ordinal);
        Assert.Contains("global using Microsoft.Extensions.Logging;", blazorText, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.AspNetCore", blazorText, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.Extensions.Hosting", blazorText, StringComparison.Ordinal);

        // The .NET 11 base list's System.Net.Http.Json stays a base addition, not an SDK one.
        using var net11 = new TempDir();
        Write(net11.Path, "blazor.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk.BlazorWebAssembly").Replace("net8.0", "net11.0"));
        var net11Text = GlobalUsings.Resolve(net11.Path).Tree!.GetText().ToString();
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(net11Text, "global using System\\.Net\\.Http\\.Json;"));
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(net11Text, "global using Microsoft\\.Extensions\\.DependencyInjection;"));

        // Like every SDK list, it applies only while ImplicitUsings is on.
        using var off = new TempDir();
        Write(off.Path, "blazor.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk.BlazorWebAssembly").Replace("<ImplicitUsings>enable</ImplicitUsings>", "<ImplicitUsings>disable</ImplicitUsings>"));
        var offText = GlobalUsings.Resolve(off.Path).Tree?.GetText().ToString() ?? string.Empty;
        Assert.DoesNotContain("Microsoft.Extensions.DependencyInjection", offText, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalUsings_UsingItems_StaticAliasAndRemove_AreHonoredFromProjectAndDirectoryBuild()
    {
        using var fixture = new TempDir();
        var projectDir = System.IO.Path.Combine(fixture.Path, "src");
        Write(projectDir, "app.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <Using Include="System.Text" />
    <Using Include="System.Math" Static="true" />
    <Using Include="System.Text.StringBuilder" Alias="SB" />
  </ItemGroup>
</Project>
""");
        Write(projectDir, "Directory.Build.props", """
<Project>
  <ItemGroup>
    <Using Remove="System.Net.Http" />
  </ItemGroup>
</Project>
""");

        var decision = GlobalUsings.Resolve(projectDir);
        var text = decision.Tree!.GetText().ToString();
        Assert.Contains("global using System.Text;", text, StringComparison.Ordinal);
        Assert.Contains("global using static System.Math;", text, StringComparison.Ordinal);
        Assert.Contains("global using SB = System.Text.StringBuilder;", text, StringComparison.Ordinal);
        // The Remove item applies even when it also comes from Directory.Build.props, and a
        // conditioned item is applied with a diagnostic.
        Assert.DoesNotContain("global using System.Net.Http;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalUsings_ConditionedUsingItem_IsAppliedWithADiagnostic()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "app.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <Using Include="System.Text" Condition="'$(Configuration)' == 'Debug'" />
  </ItemGroup>
</Project>
""");
        var decision = GlobalUsings.Resolve(fixture.Path);
        Assert.True(decision.Enabled);
        Assert.Contains(decision.Diagnostics, diagnostic => diagnostic.Contains("does not evaluate", StringComparison.Ordinal));
    }

    [Fact]
    public void GlobalUsings_GeneratedFileIsAuthoritative()
    {
        using var fixture = new TempDir();
        var projectPath = Write(fixture.Path, "app.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk"));
        var outputDirectory = System.IO.Path.Combine(fixture.Path, "obj", "Debug", "net8.0");
        var generatedPath = Write(outputDirectory, "app.GlobalUsings.g.cs", "global using System;\nglobal using System.Text;\n");
        // Fresh g.cs: authoritative, even though the project would compute a different set.
        File.SetLastWriteTimeUtc(generatedPath, File.GetLastWriteTimeUtc(projectPath).AddMinutes(1));
        var decision = GlobalUsings.Resolve(fixture.Path);
        var text = decision.Tree!.GetText().ToString();
        Assert.Contains("global using System.Text;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.AspNetCore", text, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalUsings_StaleGeneratedFile_IsRecomputedFromTheProjectWithADiagnostic()
    {
        using var fixture = new TempDir();
        var projectPath = Write(fixture.Path, "app.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk"));
        var generatedPath = Write(System.IO.Path.Combine(fixture.Path, "obj", "Debug", "net8.0"), "app.GlobalUsings.g.cs", "global using System;\nglobal using System.Text;\n");
        File.SetLastWriteTimeUtc(generatedPath, File.GetLastWriteTimeUtc(projectPath).AddMinutes(-5));

        var decision = GlobalUsings.Resolve(fixture.Path);
        Assert.Contains(decision.Diagnostics, diagnostic => diagnostic.Contains("older than the project file", StringComparison.Ordinal));
        Assert.DoesNotContain("global using System.Text;", decision.Tree!.GetText().ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalUsings_DisabledProjectAndDisagreeingProjects()
    {
        using var disabled = new TempDir();
        Write(disabled.Path, "classic.csproj", """
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>disable</ImplicitUsings>
  </PropertyGroup>
</Project>
""");
        Write(disabled.Path, "Program.cs", "var x = 1;");
        Assert.False(GlobalUsings.Resolve(disabled.Path).Enabled);

        using var mixed = new TempDir();
        var web = System.IO.Path.Combine(mixed.Path, "web");
        var console = System.IO.Path.Combine(mixed.Path, "console");
        Write(web, "web.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk.Web"));
        Write(console, "console.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk"));
        var decision = GlobalUsings.Resolve(mixed.Path);
        Assert.True(decision.Enabled);
        Assert.Contains(decision.Diagnostics, diagnostic => diagnostic.Contains("differ between projects", StringComparison.Ordinal));
    }

    [Fact]
    public void GlobalUsings_AUsingThatDoesNotResolveInOneProject_DoesNotStopBindingInTheOthers()
    {
        // The union merge must not break other projects' bindings when one project's using
        // names nothing (a missing package namespace): Roslyn errors that directive alone.
        using var fixture = new TempDir();
        var web = System.IO.Path.Combine(fixture.Path, "web");
        var console = System.IO.Path.Combine(fixture.Path, "console");
        Write(web, "web.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <Using Include="Missing.Package.Namespace" />
  </ItemGroup>
</Project>
""");
        Write(console, "console.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk"));
        Write(console, "Program.cs", "class P { static void Main() { System.Console.WriteLine(System.Text.Encoding.UTF8); } }");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        Assert.Contains(result.MethodCalls ?? [], call => call.CalledMethod?.Contains("Console.WriteLine", StringComparison.Ordinal) == true);
        Assert.Contains(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("differ between projects", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_BlazorWebAssembly_RecomputedUsingsFromAStaleGeneratedFile_KeepAddScopedBound()
    {
        // The bug of issue #100: a built BlazorWebAssembly project's GlobalUsings.g.cs goes
        // stale the moment the csproj changes, so the usings are recomputed from the SDK -
        // which used to drop the three Microsoft.Extensions usings, and with them the bound
        // AddScoped call and its lambda delegate target. The recomputed scan must match the
        // fresh-generated-file scan. The fixture declares its own
        // Microsoft.Extensions.DependencyInjection extension so AddScoped binds through the
        // global using alone: nothing here restores packages.
        const string program = """
var builder = new AppBuilder();
builder.Services.AddScoped<AppService>(_ => new AppService());

public class AppBuilder
{
    public Microsoft.Extensions.DependencyInjection.ServiceMap Services { get; } = new();
}

public class AppService { }

namespace Microsoft.Extensions.DependencyInjection
{
    public sealed class ServiceMap { }

    public static class TestExtensions
    {
        public static void AddScoped<TService>(this ServiceMap services, Func<System.IServiceProvider, TService> factory) where TService : class { }
    }
}
""";
        const string generated = """
// <auto-generated/>
global using global::System;
global using global::System.Collections.Generic;
global using global::System.IO;
global using global::System.Linq;
global using global::System.Net.Http;
global using global::System.Threading;
global using global::System.Threading.Tasks;
global using global::Microsoft.Extensions.Configuration;
global using global::Microsoft.Extensions.DependencyInjection;
global using global::Microsoft.Extensions.Logging;
""";

        // Paths differ between the two roots, so the comparison projects each call onto the
        // path-independent fields.
        static List<(string SourceId, string TargetId, string CalledMethod, CallType CallType, int Line, int Column)> BoundCalls(MethodsSlice slice) =>
            (slice.MethodCalls ?? [])
                .Select(call => (SourceId: call.SourceId ?? string.Empty, TargetId: call.TargetId ?? string.Empty, CalledMethod: call.CalledMethod ?? string.Empty,
                    CallType: call.CallType, Line: call.LineNumber, Column: call.ColumnNumber))
                .OrderBy(entry => entry.SourceId, StringComparer.Ordinal).ThenBy(entry => entry.CalledMethod, StringComparer.Ordinal)
                .ThenBy(entry => entry.TargetId, StringComparer.Ordinal).ThenBy(entry => entry.CallType)
                .ThenBy(entry => entry.Line).ThenBy(entry => entry.Column)
                .ToList();

        // Two roots: the per-root usings decision is cached, so one tree cannot be scanned in
        // both states within the process.
        using var stale = new TempDir();
        using var fresh = new TempDir();
        foreach (var (fixture, isStale) in new[] { (stale, true), (fresh, false) })
        {
            var projectPath = Write(fixture.Path, "blazor.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk.BlazorWebAssembly"));
            Write(fixture.Path, "Program.cs", program);
            var generatedPath = Write(System.IO.Path.Combine(fixture.Path, "obj", "Debug", "net8.0"), "blazor.GlobalUsings.g.cs", generated);
            File.SetLastWriteTimeUtc(generatedPath, File.GetLastWriteTimeUtc(projectPath).AddMinutes(isStale ? -5 : 1));
        }

        var staleSlice = Depscan.Dosai.GetMethodsSlice(stale.Path);
        var freshSlice = Depscan.Dosai.GetMethodsSlice(fresh.Path);

        // The stale scan took the recompute path and still binds AddScoped; the fresh one read
        // the generated file and carries no staleness note.
        Assert.Contains(staleSlice.Diagnostics ?? [], diagnostic => diagnostic.Contains("older than the project file", StringComparison.Ordinal));
        Assert.DoesNotContain(freshSlice.Diagnostics ?? [], diagnostic => diagnostic.Contains("older than the project file", StringComparison.Ordinal));
        var staleCalls = BoundCalls(staleSlice);
        var freshCalls = BoundCalls(freshSlice);
        Assert.Contains(staleCalls, call => call.CalledMethod.Contains("AddScoped", StringComparison.Ordinal));
        Assert.Contains(freshCalls, call => call.CalledMethod.Contains("AddScoped", StringComparison.Ordinal));
        // The lambda passed to AddScoped is a delegate target again, and the constructor it
        // calls is reached from it.
        Assert.Contains(staleCalls, call => call.CallType == CallType.DelegateInvoke && call.CalledMethod.Contains("lambda", StringComparison.Ordinal));
        Assert.Contains(staleCalls, call => call.SourceId.Contains("lambda", StringComparison.Ordinal) && call.TargetId.Contains("AppService..ctor", StringComparison.Ordinal));

        // The lambda delegate target (the factory passed to AddScoped) and every other call of
        // the tree match between the two scans: recomputing is as good as a fresh g.cs.
        Assert.Equal(freshCalls, staleCalls);
    }

    [Fact]
    public void TreeFrameworks_DetectsSdksUsingItemsAssetsAndRuntimeConfigs()
    {
        using var fixture = new TempDir();
        var web = System.IO.Path.Combine(fixture.Path, "web");
        Write(web, "web.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk.Web"));
        var desktop = System.IO.Path.Combine(fixture.Path, "desktop");
        Write(desktop, "desktop.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <UseWPF>true</UseWPF>
  </PropertyGroup>
</Project>
""");
        var explicitReference = System.IO.Path.Combine(fixture.Path, "lib");
        Write(explicitReference, "lib.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
</Project>
""");
        Write(System.IO.Path.Combine(web, "obj"), "project.assets.json", """
{"version": 3, "targets": {"net8.0": {}}, "libraries": {}, "project": {"version": "1.0.0", "restore": {"projectUniqueName": "web", "projectName": "web", "projectPath": "web.csproj", "frameworks": {"net8.0": {"targetAlias": "net8.0", "projectReferences": {}}}}, "frameworks": {"net8.0": {"targetAlias": "net8.0", "frameworkReferences": {"Microsoft.AspNetCore.App": {"privateAssets": "none"}}}}}}
""");
        Write(fixture.Path, "app.runtimeconfig.json", """
{"runtimeOptions": {"frameworks": [{"name": "Microsoft.AspNetCore.App", "version": "8.0.31"}]}}
""");

        var detected = Depscan.Projects.TreeFrameworks.Detect(fixture.Path).ToDictionary(framework => framework.Name, framework => framework.Evidence, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Microsoft.AspNetCore.App", detected.Keys);
        Assert.Contains("Microsoft.WindowsDesktop.App.WPF", detected.Keys);
        Assert.DoesNotContain("Microsoft.NETCore.App", detected.Keys);
    }

    /// <summary>A pack directory the way the SDK lays one out: version N carries ref/netN.0 only.</summary>
    private static void WritePack(string packsRoot, string packName, string version)
    {
        var major = version.Split('.')[0];
        Write(System.IO.Path.Combine(packsRoot, packName, version, "ref", $"net{major}.0"), "Test.Framework.dll", "directory shape only");
    }

    [Fact]
    public void FrameworkReferences_PackResolution_UsesRealPackShapesAndTheNearestMajor()
    {
        // Real packs of version N only carry ref/netN.0. The first implementation looked for
        // the analyzed moniker inside every pack, so another major's pack could never match and
        // a net9.0 tree skipped an installed 10.x pack for the newest shared runtime; it also
        // consulted the NuGet cache only when no dotnet pack matched at all.
        using var roots = new TempDir();
        var dotnetPacks = System.IO.Path.Combine(roots.Path, "dotnet", "packs");
        var nugetCache = System.IO.Path.Combine(roots.Path, "nuget");
        WritePack(dotnetPacks, "Test.Framework.Ref", "10.0.10");
        WritePack(dotnetPacks, "Test.Framework.Ref", "11.0.0-rc.1.26425.128");
        WritePack(dotnetPacks, "Test.Framework.Ref", "11.0.0");
        WritePack(nugetCache, "test.framework.ref", "8.0.31");
        WritePack(nugetCache, "test.framework.ref", "8.0.4");

        (string Directory, string Version, bool ExactMajor)? Resolve(int major, List<string> notes) =>
            FrameworkReferences.ResolvePackDirectory("Test.Framework", $"net{major}.0", major, notes, [dotnetPacks], [nugetCache], []);

        // Exact major from the NuGet cache wins over installed packs of other majors; highest patch.
        var notes = new List<string>();
        var net8 = Resolve(8, notes);
        Assert.Equal(("8.0.31", true), (net8!.Value.Version, net8.Value.ExactMajor));
        Assert.EndsWith(System.IO.Path.Combine("8.0.31", "ref", "net8.0"), net8.Value.Directory, StringComparison.Ordinal);
        Assert.Empty(notes);

        // No 9.x pack: the nearest major above (10), read from its own ref/net10.0, with a note.
        var net9 = Resolve(9, notes);
        Assert.Equal(("10.0.10", false), (net9!.Value.Version, net9.Value.ExactMajor));
        Assert.EndsWith(System.IO.Path.Combine("ref", "net10.0"), net9.Value.Directory, StringComparison.Ordinal);
        Assert.Contains(notes, note => note.Contains("No 9.x reference pack", StringComparison.Ordinal) && note.Contains("10.0.10", StringComparison.Ordinal));

        // Exact 11: the release beats the prerelease of the same version, and the label keeps it.
        Assert.Equal("11.0.0", Resolve(11, [])?.Version);

        // Above every installed major: the nearest below.
        Assert.Equal("11.0.0", Resolve(12, [])?.Version);

        // Below every installed major: the nearest above, never the newest.
        Assert.Equal("8.0.31", Resolve(7, [])?.Version);

        Assert.Null(FrameworkReferences.ResolvePackDirectory("Missing.Framework", "net8.0", 8, [], [dotnetPacks], [nugetCache], []));
    }

    [Fact]
    public void FrameworkReferences_PackResolution_FallsBackToTheNearestSharedFrameworkOnlyWithoutAnyPack()
    {
        using var roots = new TempDir();
        var shared = System.IO.Path.Combine(roots.Path, "dotnet", "shared");
        foreach (var version in new[] { "8.0.12", "10.0.5", "11.0.0-rc.1.26425.128" })
        {
            // The desktop sub-frameworks resolve to the one Microsoft.WindowsDesktop.App runtime.
            Write(System.IO.Path.Combine(shared, "Microsoft.WindowsDesktop.App", version), "System.Windows.Forms.dll", "shape only");
        }

        var notes = new List<string>();
        var forms = FrameworkReferences.ResolvePackDirectory("Microsoft.WindowsDesktop.App.WindowsForms", "net9.0", 9, notes, [], [], [shared]);
        Assert.Equal(("10.0.5", false), (forms!.Value.Version, forms.Value.ExactMajor));
        Assert.Contains(notes, note => note.Contains("shared framework 10.0.5", StringComparison.Ordinal));

        // Any reference pack, even of another major, beats a shared runtime directory.
        var packs = System.IO.Path.Combine(roots.Path, "dotnet", "packs");
        WritePack(packs, "Microsoft.WindowsDesktop.App.Ref", "11.0.0-rc.1.26425.128");
        var withPack = FrameworkReferences.ResolvePackDirectory("Microsoft.WindowsDesktop.App.WPF", "net9.0", 9, [], [packs], [], [shared]);
        Assert.Equal("11.0.0-rc.1.26425.128", withPack!.Value.Version);
        Assert.Contains(System.IO.Path.Combine("ref", "net11.0"), withPack.Value.Directory, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalUsings_UsingItems_FollowMSBuildEvaluationOrder_AndItemLists()
    {
        // Directory.Build.props is imported before the project body and Directory.Build.targets
        // after it, so a project's Remove drops a props Include and a targets Remove drops the
        // project's Include. Include/Remove values are ';'-separated item lists, and a
        // commented-out item is not an item.
        using var fixture = new TempDir();
        Write(fixture.Path, "Directory.Build.props", """
<Project>
  <ItemGroup>
    <Using Include="System.Text" />
    <Using Include="System.Buffers" />
  </ItemGroup>
</Project>
""");
        Write(fixture.Path, "Directory.Build.targets", """
<Project>
  <ItemGroup>
    <Using Remove="System.Xml" />
  </ItemGroup>
</Project>
""");
        var projectDirectory = System.IO.Path.Combine(fixture.Path, "app");
        Write(projectDirectory, "app.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <Using Remove="System.Text" />
    <Using Include="System.Xml;System.Numerics" />
    <!-- <Using Include="System.Commented.Out" /> -->
  </ItemGroup>
</Project>
""");
        var text = GlobalUsings.Resolve(fixture.Path).Tree!.GetText().ToString();
        Assert.DoesNotContain("global using System.Text;", text, StringComparison.Ordinal);
        Assert.Contains("global using System.Buffers;", text, StringComparison.Ordinal);
        Assert.Contains("global using System.Numerics;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("global using System.Xml;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("System.Xml;System.Numerics", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Commented", text, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalUsings_BuiltAndUnbuiltProjectsWithTheSameUsings_DoNotDisagree()
    {
        // MSBuild's generated file spells usings global::System; the SDK list spells System.
        // A built and an unbuilt copy of one project shape must merge to one directive each
        // and must not be reported as disagreeing.
        using var fixture = new TempDir();
        foreach (var name in new[] { "built", "unbuilt" })
        {
            Write(System.IO.Path.Combine(fixture.Path, name), $"{name}.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk"));
        }

        var builtProject = System.IO.Path.Combine(fixture.Path, "built", "built.csproj");
        File.SetLastWriteTimeUtc(builtProject, DateTime.UtcNow.AddMinutes(-5));
        Write(System.IO.Path.Combine(fixture.Path, "built", "obj", "Debug", "net8.0"), "built.GlobalUsings.g.cs", """
// <auto-generated/>
global using global::System;
global using global::System.Collections.Generic;
global using global::System.IO;
global using global::System.Linq;
global using global::System.Net.Http;
global using global::System.Threading;
global using global::System.Threading.Tasks;
""");
        var decision = GlobalUsings.Resolve(fixture.Path);
        var text = decision.Tree!.GetText().ToString();
        Assert.Equal(7, text.Split('\n').Count(line => line.StartsWith("global using ", StringComparison.Ordinal)));
        Assert.DoesNotContain("global::", text, StringComparison.Ordinal);
        Assert.DoesNotContain(decision.Diagnostics, diagnostic => diagnostic.Contains("differ between projects", StringComparison.Ordinal));
    }

    [Fact]
    public void GlobalUsings_TargetFrameworkInheritedFromDirectoryBuildProps_GatesTheNet11Using()
    {
        // The project's target comes from Directory.Build.props, as in most monorepos; the
        // .NET 11 System.Net.Http.Json using (and the generated-file target match) depend on it.
        using var fixture = new TempDir();
        Write(fixture.Path, "Directory.Build.props", """
<Project>
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
""");
        Write(System.IO.Path.Combine(fixture.Path, "app"), "app.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
""");
        var text = GlobalUsings.Resolve(fixture.Path).Tree!.GetText().ToString();
        Assert.Contains("global using System.Net.Http.Json;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Mcp_ToolCalls_SeeATreeThatChangedSinceThePreviousCall()
    {
        // The MCP server is one long-lived process: per-root caches must not keep the global
        // usings (or targets, or framework packs) of a tree the user edited between two calls.
        using var fixture = new TempDir();
        var project = Write(fixture.Path, "app.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
  </PropertyGroup>
</Project>
""");
        Write(fixture.Path, "Program.cs", "public static class P { public static void M() => Console.WriteLine(1); }");
        Assert.False(GlobalUsings.Resolve(fixture.Path).Enabled);

        File.WriteAllText(project, string.Format(Net8Csproj, "Microsoft.NET.Sdk"));
        var request = System.Text.Json.JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "dosai.methods", arguments = new { path = fixture.Path } }
        });
        using var input = new StringReader(request + "\n");
        using var output = new StringWriter();
        McpServer.Run(defaultPath: fixture.Path, input: input, output: output);
        Assert.Contains("\"result\"", output.ToString(), StringComparison.Ordinal);
        Assert.True(GlobalUsings.Resolve(fixture.Path).Enabled);
    }

    [Fact]
    public void FrameworkReferences_TreeWithoutExtraFrameworks_KeepsTheProcessWideSet()
    {
        // net11.0 is same-major on every machine (Dosai's runtime is .NET 11), so the tree keeps
        // the process-wide references everywhere; a net8.0 fixture would bind a real 8.x base
        // pack wherever the CI runners preinstall one, and neither equality would hold there.
        using var fixture = new TempDir();
        Write(fixture.Path, "app.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk").Replace("net8.0", "net11.0", StringComparison.Ordinal));
        var tree = FrameworkReferences.ForTree(fixture.Path);
        Assert.Equal(FrameworkReferences.Current.References, tree.References);
        Assert.Equal(FrameworkReferences.Current.Source, tree.Source);
        // The one note the tree adds names the base (issue #127); the set itself is untouched.
        Assert.NotNull(tree.Diagnostic);
        Assert.DoesNotContain("No reference pack", tree.Diagnostic, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Binding through a real installed pack: webprobe-style source with ILogger binds when
    ///     an ASP.NET Core pack exists for the tree's target. Skipped where no pack is installed.
    /// </summary>
    [SkippableFact]
    public void Methods_WebTree_BindsThroughTheAspNetCorePack()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "web.csproj", string.Format(Net8Csproj, "Microsoft.NET.Sdk.Web"));
        Write(fixture.Path, "Program.cs", """
var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.MapGet("/", (ILogger<Program> logger) =>
{
    logger.LogWarning("Serving the root");
    return TypedResults.Ok("hello");
});
app.Run();
""");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        Skip.If((result.Diagnostics ?? []).Any(diagnostic => diagnostic.Contains("No reference pack for 'Microsoft.AspNetCore.App'", StringComparison.Ordinal)), "no ASP.NET Core pack for the target");
        var targets = string.Join("\n", (result.MethodCalls ?? []).Select(call => (call.TargetId ?? string.Empty) + "|" + call.CalledMethod));
        Assert.Contains("WebApplication.CreateBuilder(string[])", targets, StringComparison.Ordinal);
        Assert.Contains("LoggerExtensions.LogWarning", targets, StringComparison.Ordinal);
        Assert.Contains("TypedResults.Ok<string>", targets, StringComparison.Ordinal);
    }

    [Fact]
    public void Methods_DesktopTreeWithoutPacksOnThisOs_ProducesADiagnosticNotAFailure()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "forms.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <UseWindowsForms>true</UseWindowsForms>
  </PropertyGroup>
</Project>
""");
        Write(fixture.Path, "MainForm.cs", """
namespace Forms
{
    public class MainForm : System.Windows.Forms.Form { }
}
""");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        // Either the pack binds the calls, or the missing pack is named - never a crash, and
        // the diagnostic never advises restoring the tree for a pack problem.
        var packDiagnostic = (result.Diagnostics ?? []).FirstOrDefault(diagnostic => diagnostic.Contains("Microsoft.WindowsDesktop.App", StringComparison.Ordinal));
        Assert.True(packDiagnostic is null || !packDiagnostic.Contains("Restore or build the tree", StringComparison.Ordinal),
            $"pack diagnostic must not advise restore/build: {packDiagnostic}");
        Skip.If(packDiagnostic is null && OperatingSystem.IsMacOS(), "this machine has a WindowsDesktop pack installed");
    }

    [Fact]
    public void AssemblyProbing_RuntimeConfigNamesFrameworksBeyondTheBase()
    {
        using var fixture = new TempDir();
        var sharedRoot = System.IO.Path.Combine(fixture.Path, "shared");
        var aspNetCore8 = Directory.CreateDirectory(System.IO.Path.Combine(sharedRoot, "Microsoft.AspNetCore.App", "8.0.31")).FullName;
        var aspNetCore9 = Directory.CreateDirectory(System.IO.Path.Combine(sharedRoot, "Microsoft.AspNetCore.App", "9.0.0")).FullName;
        var netCore11 = Directory.CreateDirectory(System.IO.Path.Combine(sharedRoot, "Microsoft.NETCore.App", "11.0.0")).FullName;
        var appDirectory = System.IO.Path.Combine(fixture.Path, "app");
        Directory.CreateDirectory(appDirectory);

        var frameworks = new List<(string Name, string Version)> { ("Microsoft.AspNetCore.App", "8.0.31") };
        var probing = Depscan.Dosai.GetSharedFrameworkProbingPaths(netCore11, [sharedRoot], appDirectory, _ => frameworks);

        // The running runtime's directory leads, then the exact named version ahead of the
        // newer installed one, and both are present: a non-base framework carries no
        // System.Runtime, so no version floor applies.
        Assert.True(probing.SequenceEqual(new[] { netCore11, aspNetCore8, aspNetCore9 }),
            $"probing order was [{string.Join(", ", probing.Select(directory => $"{Path.GetFileName(Path.GetDirectoryName(directory) ?? string.Empty)}/{Path.GetFileName(directory)}"))}]");
    }
}
