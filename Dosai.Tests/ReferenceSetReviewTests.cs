using Depscan;
using Depscan.Model;
using Depscan.References;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Review findings against the reference set and the in-tree package folder (PR #169): a
///     <c>HintPath</c> into an in-tree v3 package folder of an unrestored tree keeps binding
///     (A4), the restored-folder walk recognizes the deeper layouts a package ships
///     (<c>runtimes/</c>, <c>analyzers/</c>) and still defers to restore offers (A5), and a
///     hint path into such a folder names the right package id and version instead of splitting
///     the version folder as a packages.config composite.
/// </summary>
public class ReferenceSetReviewTests
{
    private const string ClockSource = "namespace Clock { public static class Instant { public static long Now(long seconds) => seconds; } }";

    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-refset-review-" + Guid.NewGuid().ToString("N"));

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
        var file = System.IO.Path.Combine(directory, name);
        File.WriteAllText(file, content);
        return file;
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    /// <summary>
    ///     Emits <c>packages/clock/1.0.0/&lt;layout&gt;</c> under the root, with the
    ///     <c>.nupkg.metadata</c> marker NuGet writes into every extracted package, and when
    ///     <paramref name="restored" /> holds the project's restore output, which names the same
    ///     file inside the folder.
    /// </summary>
    private static void WriteClockPackage(string root, string layout, bool restored, string projectDirectory)
    {
        var dllDirectory = System.IO.Path.Combine(root, "packages", "clock", "1.0.0", Path.GetDirectoryName(layout.Replace('/', System.IO.Path.DirectorySeparatorChar))!);
        Directory.CreateDirectory(dllDirectory);
        global::Dosai.Tests.EmitFixture.Emit(dllDirectory, "Clock", ClockSource, "Clock.cs");
        File.WriteAllText(System.IO.Path.Combine(root, "packages", "clock", "1.0.0", ".nupkg.metadata"), "{}");
        if (!restored)
        {
            return;
        }

        Write(System.IO.Path.Combine(root, projectDirectory, "obj"), "project.assets.json", $$"""
{
  "version": 3,
  "targets": { "net11.0": { "Clock/1.0.0": { "type": "package", "compile": { "{{layout}}": {} } } } },
  "libraries": { "Clock/1.0.0": { "type": "package", "path": "clock/1.0.0" } },
  "packageFolders": { "{{Escape(System.IO.Path.Combine(root, "packages") + System.IO.Path.DirectorySeparatorChar)}}": {} },
  "project": { "restore": { "projectPath": "{{Escape(System.IO.Path.Combine(root, projectDirectory, "App.csproj"))}}" }, "frameworks": { "net11.0": {} } }
}
""");
    }

    private static void WriteApp(string root, string layout, bool restored)
    {
        Write(System.IO.Path.Combine(root, "App"), "App.csproj", $"""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
  <ItemGroup><Reference Include="Clock"><HintPath>../packages/clock/1.0.0/{layout}</HintPath></Reference></ItemGroup>
</Project>
""");
        Write(System.IO.Path.Combine(root, "App"), "Program.cs", """
namespace App;
public static class Gateway
{
    public static long Now() => Clock.Instant.Now(2);
}
""");
        WriteClockPackage(root, layout, restored, "App");
    }

    private static MethodCalls NowCall(MethodsSlice slice) =>
        Assert.Single(slice.MethodCalls!, call => call.Path == "App/Program.cs" && call.CalledMethod is { } called && called.Contains("Now", StringComparison.Ordinal));

    [Fact]
    public void Methods_HintPathIntoAnUnrestoredInTreePackageFolder_KeepsBinding()
    {
        using var fixture = new TempDir();
        WriteApp(fixture.Path, "lib/net11.0/Clock.dll", restored: false);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var call = NowCall(slice);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, call.EvidenceKind);
        Assert.StartsWith("Clock,", call.Assembly, StringComparison.Ordinal);
        Assert.DoesNotContain(slice.Diagnostics!, diagnostic => diagnostic.Contains("inside a restored NuGet package folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_RestoredInTreePackageFolder_StaysARestoreCache()
    {
        using var fixture = new TempDir();
        WriteApp(fixture.Path, "lib/net11.0/Clock.dll", restored: true);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var call = NowCall(slice);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, call.EvidenceKind);
        Assert.StartsWith("Clock,", call.Assembly, StringComparison.Ordinal);
        Assert.Equal("pkg:nuget/Clock@1.0.0", call.Purl);
        Assert.Contains(slice.Diagnostics!, diagnostic => diagnostic.Contains("inside a restored NuGet package folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_RuntimesLayoutOfAnUnrestoredInTreePackageFolder_KeepsBinding()
    {
        using var fixture = new TempDir();
        WriteApp(fixture.Path, "runtimes/linux-x64/lib/net11.0/Clock.dll", restored: false);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var call = NowCall(slice);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, call.EvidenceKind);
        Assert.StartsWith("Clock,", call.Assembly, StringComparison.Ordinal);
        Assert.DoesNotContain(slice.Diagnostics!, diagnostic => diagnostic.Contains("inside a restored NuGet package folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_RestoredRuntimesLayout_StaysARestoreCache()
    {
        using var fixture = new TempDir();
        WriteApp(fixture.Path, "runtimes/linux-x64/lib/net11.0/Clock.dll", restored: true);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var call = NowCall(slice);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, call.EvidenceKind);
        Assert.Contains(slice.Diagnostics!, diagnostic => diagnostic.Contains("inside a restored NuGet package folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_HintPathIntoAV3LayoutFolder_NamesTheRightPackage()
    {
        using var fixture = new TempDir();
        WriteApp(fixture.Path, "lib/net11.0/Clock.dll", restored: false);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The version folder is not a packages.config composite: the id is the folder above it.
        Assert.Equal("pkg:nuget/clock@1.0.0", NowCall(slice).Purl);
    }

    [Fact]
    public void Methods_AnalyzersLayoutOfAnUnrestoredInTreePackageFolder_KeepsBinding()
    {
        using var fixture = new TempDir();
        WriteApp(fixture.Path, "analyzers/dotnet/roslyn4.x/cs/Clock.dll", restored: false);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var call = NowCall(slice);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, call.EvidenceKind);
        Assert.DoesNotContain(slice.Diagnostics!, diagnostic => diagnostic.Contains("inside a restored NuGet package folder", StringComparison.Ordinal));
    }

    [Fact]
    public void ReferenceSet_AnalyzersLayoutOfARestoredPackageFolder_IsRestoreCache()
    {
        using var fixture = new TempDir();
        WriteClockPackage(fixture.Path, "lib/net11.0/Clock.dll", restored: true, "App");
        var analyzerDirectory = System.IO.Path.Combine(fixture.Path, "packages", "clock", "1.0.0", "analyzers", "dotnet", "roslyn4.x", "cs");
        Directory.CreateDirectory(analyzerDirectory);
        var analyzer = global::Dosai.Tests.EmitFixture.Emit(analyzerDirectory, "Clock.Analyzers", "namespace Clock.Analyzers { public class A { } }", "A.cs");

        var set = new CompilationReferenceSet([], fixture.Path) { RestoreOffers = NuGetRestoreCache.GetReferencePaths(fixture.Path) };
        set.AddBuildOutput(analyzer, path => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path));

        Assert.Empty(set.References());
        Assert.Contains(set.Diagnostics(), diagnostic => diagnostic.Contains("inside a restored NuGet package folder", StringComparison.Ordinal));
    }

    // Two projects restore two versions of one package into an in-tree folder (Hangfire's
    // %USERPROFILE% folder holds several). The merged restore offers keep one file per name, so
    // the second version's folder is named only by its own project's assets file; it is restore
    // cache all the same, and none of its target frameworks may compete as build output.
    [Fact]
    public void ReferenceSet_SecondVersionOfARestoredPackage_IsRestoreCache()
    {
        using var fixture = new TempDir();
        var packages = System.IO.Path.Combine(fixture.Path, "pkgs");
        string EmitVersion(string version, string tfm)
        {
            var directory = System.IO.Path.Combine(packages, "clock", version, "lib", tfm);
            Directory.CreateDirectory(directory);
            File.WriteAllText(System.IO.Path.Combine(packages, "clock", version, ".nupkg.metadata"), "{}");
            return global::Dosai.Tests.EmitFixture.Emit(directory, "Clock", ClockSource, "Clock.cs");
        }

        EmitVersion("1.0.0", "net11.0");
        EmitVersion("2.0.0", "net11.0");
        var older = EmitVersion("2.0.0", "net45");
        foreach (var (project, version) in new[] { ("A", "1.0.0"), ("B", "2.0.0") })
        {
            Write(System.IO.Path.Combine(fixture.Path, project), project + ".csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(System.IO.Path.Combine(fixture.Path, project, "obj"), "project.assets.json", $$"""
{
  "version": 3,
  "targets": { "net11.0": { "Clock/{{version}}": { "type": "package", "compile": { "lib/net11.0/Clock.dll": {} } } } },
  "libraries": { "Clock/{{version}}": { "type": "package", "path": "clock/{{version}}" } },
  "packageFolders": { "{{Escape(packages + System.IO.Path.DirectorySeparatorChar)}}": {} },
  "project": { "restore": { "projectPath": "{{Escape(System.IO.Path.Combine(fixture.Path, project, project + ".csproj"))}}" }, "frameworks": { "net11.0": {} } }
}
""");
        }

        var offers = NuGetRestoreCache.GetReferencePaths(fixture.Path);
        Assert.DoesNotContain(offers, offer => offer.Contains("2.0.0", StringComparison.Ordinal));
        var set = new CompilationReferenceSet([], fixture.Path) { RestoreOffers = offers };
        set.AddBuildOutput(older, path => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path));

        Assert.Empty(set.References());
    }

    // A project that targets an older .NET downloads that version's reference pack into the
    // same folder. The pack is no library of the assets file, only a download dependency, and
    // its System.Runtime beside the analyzed pack's made every predefined type CS0518.
    [Fact]
    public void ReferenceSet_DownloadedReferencePackInATreePackageFolder_IsRestoreCache()
    {
        using var fixture = new TempDir();
        var packages = System.IO.Path.Combine(fixture.Path, "pkgs");
        var pack = System.IO.Path.Combine(packages, "microsoft.netcore.app.ref", "3.0.0");
        var refDirectory = System.IO.Path.Combine(pack, "ref", "netcoreapp3.0");
        Directory.CreateDirectory(refDirectory);
        File.WriteAllText(System.IO.Path.Combine(pack, ".nupkg.metadata"), "{}");
        var runtime = global::Dosai.Tests.EmitFixture.Emit(refDirectory, "Sample.Runtime", "namespace Sample { public class R { } }", "R.cs");
        Write(System.IO.Path.Combine(fixture.Path, "A"), "A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write(System.IO.Path.Combine(fixture.Path, "A", "obj"), "project.assets.json", $$"""
{
  "version": 3,
  "targets": { "netcoreapp3.0": { } },
  "libraries": { },
  "packageFolders": { "{{Escape(packages + System.IO.Path.DirectorySeparatorChar)}}": {} },
  "project": {
    "restore": { "projectPath": "{{Escape(System.IO.Path.Combine(fixture.Path, "A", "A.csproj"))}}" },
    "frameworks": { "netcoreapp3.0": { "downloadDependencies": [ { "name": "Microsoft.NETCore.App.Ref", "version": "[3.0.0, 3.0.0]" } ] } }
  }
}
""");

        var set = new CompilationReferenceSet([], fixture.Path) { RestoreOffers = NuGetRestoreCache.GetReferencePaths(fixture.Path) };
        set.AddBuildOutput(runtime, path => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path));

        Assert.Empty(set.References());
    }
}
