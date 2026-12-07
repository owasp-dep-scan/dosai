using Depscan;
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
}
