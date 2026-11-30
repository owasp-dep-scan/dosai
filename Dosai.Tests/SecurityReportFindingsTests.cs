// Drop-in regression tests for the security reports reviewed on 2026-11-30 (findings 2, 3, 5,
// 7 and the variants found during review). They compile against main at b5a6365 and every
// test below is red there unless marked "control". Copy into Dosai.Tests/ (rename to taste),
// then make them green. Finding 1 lives in SafeFileReadConfinementProbeTests.cs, finding 6
// (regex) in RegexLinearTimeTests.cs.
using System.Diagnostics;
using System.Text.Json;
using Depscan;
using Xunit;

namespace Depscan.Tests;

public class SecurityReportFindingsTests
{
    // ---------------------------------------------------------------- finding 2: unresolved cap

    private const string NewtonsoftProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>
</Project>
""";

    private static string PaddedFile(int padding, bool newtonsoftFirst = false)
    {
        var pads = string.Join('\n', Enumerable.Range(0, padding).Select(i => $"        Missing.Lib.Tool.M{i}();"));
        const string Reach = "        Newtonsoft.Json.JsonConvert.SerializeObject(1);";
        var body = newtonsoftFirst ? Reach + "\n" + pads : pads + "\n" + Reach;
        return $"public static class Padded\n{{\n    public static void Run()\n    {{\n{body}\n    }}\n}}\n";
    }

    [Theory]
    [InlineData(511)] // control: the package call is the 512th unresolved call and is kept today
    [InlineData(512)]
    [InlineData(4096)]
    public void UnresolvedCallCap_PackageReachingCallAfterThePadding_KeepsThePackageReachable(int padding)
    {
        using var root = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(root.Path, "App.csproj"), NewtonsoftProject);
        File.WriteAllText(Path.Combine(root.Path, "Padded.cs"), PaddedFile(padding));

        var slice = Dosai.GetMethodsSlice(root.Path);

        Assert.Contains(slice.MethodCalls, call => call.Namespace == "Newtonsoft.Json" && call.CalledMethod == "SerializeObject");
        Assert.Contains(slice.PackageReachability ?? [], entry => JsonSerializer.Serialize(entry).Contains("pkg:nuget/Newtonsoft.Json", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void UnresolvedCallCap_WhenReached_SaysSoInTheDiagnostics()
    {
        using var root = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(root.Path, "App.csproj"), NewtonsoftProject);
        File.WriteAllText(Path.Combine(root.Path, "Padded.cs"), PaddedFile(600));

        var slice = Dosai.GetMethodsSlice(root.Path);

        // The wording is the implementer's; it must name the file and say calls were not recorded.
        Assert.Contains(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("Padded.cs", StringComparison.Ordinal)
            && diagnostic.Contains("512", StringComparison.Ordinal));
    }

    [Fact]
    public void UnresolvedCallCap_SliceIsIdenticalAtWorkerCountsOneAndFour()
    {
        using var root = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(root.Path, "App.csproj"), NewtonsoftProject);
        File.WriteAllText(Path.Combine(root.Path, "Padded.cs"), PaddedFile(600));

        var one = WithoutTimestamp(JsonSerializer.Serialize(WithSymbolAnalysisWorkers(1, () => Dosai.GetMethodsSlice(root.Path))));
        var four = WithoutTimestamp(JsonSerializer.Serialize(WithSymbolAnalysisWorkers(4, () => Dosai.GetMethodsSlice(root.Path))));

        Assert.Equal(one, four);
    }

    /// <summary>The serialized slice with the per-run timestamp masked: it is the one property that is supposed to differ between runs.</summary>
    private static string WithoutTimestamp(string serialized)
    {
        var match = System.Text.RegularExpressions.Regex.Match(serialized, "\"GeneratedAt\":\"[^\"]*\"");
        return match.Success ? serialized[..match.Index] + "\"GeneratedAt\":\"<run>\"" + serialized[(match.Index + match.Length)..] : serialized;
    }

    /// <summary>Runs <paramref name="scan" /> with the symbol-analysis worker count pinned.</summary>
    private static T WithSymbolAnalysisWorkers<T>(int workers, Func<T> scan)
    {
        var previous = Depscan.Dosai.MaxSymbolAnalysisWorkers;
        try
        {
            Depscan.Dosai.MaxSymbolAnalysisWorkers = workers;
            return scan();
        }
        finally
        {
            Depscan.Dosai.MaxSymbolAnalysisWorkers = previous;
        }
    }

    [Fact]
    public void UnresolvedCallCap_MemberInitializersFannedOutOverConstructors_DoNotExhaustTheCapEarly()
    {
        // 130 initializer call sites under 4 constructors were 520 keys: the cap counted callers,
        // so a file far below 512 call sites was cut.
        using var root = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(root.Path, "App.csproj"), NewtonsoftProject);
        var initializers = string.Join('\n', Enumerable.Range(0, 130).Select(i => $"    private object f{i} = Missing.Lib.Tool.M{i}();"));
        var constructors = string.Join('\n', Enumerable.Range(1, 4).Select(k => $"    public Padded({string.Join(", ", Enumerable.Range(0, k).Select(j => $"int a{j}"))}) {{ }}"));
        File.WriteAllText(Path.Combine(root.Path, "Padded.cs"), $"public class Padded\n{{\n{initializers}\n{constructors}\n    public static void Run() {{ Newtonsoft.Json.JsonConvert.SerializeObject(1); }}\n}}\n");

        var slice = Dosai.GetMethodsSlice(root.Path);

        Assert.Contains(slice.MethodCalls, call => call.Namespace == "Newtonsoft.Json" && call.CalledMethod == "SerializeObject");
    }

    // ------------------------------------------------- finding 3: scan root under a build dir

    private static void WriteSmallWebApp(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "Pages"));
        Directory.CreateDirectory(Path.Combine(root, "VbApi"));
        File.WriteAllText(Path.Combine(root, "App.csproj"), """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(Path.Combine(root, "Program.cs"), """
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
var app = WebApplication.CreateBuilder(args).Build();
app.MapGet("/run", (string cmd) => System.Diagnostics.Process.Start(cmd));
app.Run();
public class ItemsController : Controller
{
    [HttpGet("/items/{id}")]
    public IActionResult Get(string id)
    {
        using var md5 = MD5.Create();
        System.Diagnostics.Process.Start("sh", id);
        return Ok(md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(id)));
    }
}
""");
        File.WriteAllText(Path.Combine(root, "Pages", "Index.cshtml"), "@page \"/razor-index\"\n<h1>Hi</h1>\n");
        File.WriteAllText(Path.Combine(root, "VbApi", "Values.vb"), """
Imports Microsoft.AspNetCore.Mvc
<Route("api/vbvalues")>
Public Class VbValuesController
    Inherits ControllerBase
    <HttpGet>
    Public Function GetAll() As String
        Return "x"
    End Function
End Class
""");
    }

    [Theory]
    [InlineData("src")] // control
    [InlineData("bin")]
    [InlineData("obj")]
    [InlineData("node_modules")]
    [InlineData("Bin")]
    public void ScanRootUnderABuildDirectoryName_IsAnalyzedLikeAnyOtherRoot(string parent)
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, parent, "app");
        WriteSmallWebApp(root);

        var slice = Dosai.GetMethodsSlice(root);
        var dataFlows = DataFlowAnalyzer.Analyze(root);
        var crypto = CryptoAnalyzer.Analyze(root);

        Assert.Contains(slice.ApiEndpoints, endpoint => endpoint.FilePath == "Pages/Index.cshtml");
        Assert.Contains(slice.ApiEndpoints, endpoint => endpoint.FilePath == "VbApi/Values.vb");
        Assert.NotEmpty(dataFlows.Slices);
        Assert.NotEmpty(crypto.Assets);
    }

    [Theory]
    [InlineData("bin/Debug")]
    [InlineData("obj/Debug")]
    public void BuildDirectoriesBelowTheRoot_AreStillSkipped(string below)
    {
        // control: must stay green after the fix
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "app");
        WriteSmallWebApp(root);
        WriteSmallWebApp(Path.Combine(root, below, "copy"));

        var dataFlows = DataFlowAnalyzer.Analyze(root);
        var crypto = CryptoAnalyzer.Analyze(root);

        Assert.DoesNotContain(dataFlows.Slices, slice => JsonSerializer.Serialize(slice).Contains("copy", StringComparison.Ordinal));
        Assert.DoesNotContain(crypto.Assets, asset => JsonSerializer.Serialize(asset).Contains("copy", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void GlobalUsingsGeneratedFile_RootUnderADirectoryNamedLikeATargetFramework_PicksTheTargetOfItsOwnObj()
    {
        // The generated-file match ran on the full path, so a scan root below a directory
        // named like a target framework made a stale <tfm> output of another major look like
        // the project's own: the pick ran on the path relative to the project's obj now.
        Skip.If(OperatingSystem.IsWindows(), "Nothing Windows-specific, but the fixture names a case-sensitive-looking parent.");
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "net10.0", "app");
        Directory.CreateDirectory(Path.Combine(root, "obj", "net8.0"));
        Directory.CreateDirectory(Path.Combine(root, "obj", "net10.0"));
        var project = Path.Combine(root, "App.csproj");
        File.WriteAllText(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>""");
        var correct = Path.Combine(root, "obj", "net8.0", "App.GlobalUsings.g.cs");
        File.WriteAllText(correct, "global using System.IO;\n");
        var stale = Path.Combine(root, "obj", "net10.0", "App.GlobalUsings.g.cs");
        File.WriteAllText(stale, "global using System.Xml;\n");
        // The pick also refuses output older than the project file.
        var newer = DateTime.UtcNow.AddMinutes(1);
        File.SetLastWriteTimeUtc(correct, newer);
        File.SetLastWriteTimeUtc(stale, newer);
        File.SetLastWriteTimeUtc(project, DateTime.UtcNow);

        GlobalUsings.ResetCache();
        var text = GlobalUsings.Resolve(root).Tree!.GetText().ToString();

        Assert.Contains("global using System.IO;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("global using System.Xml;", text, StringComparison.Ordinal);
    }

    // ------------------------------------- finding 5: project.assets.json library and asset paths

    private static string EvilAssembly(string directory)
    {
        // A real assembly with one public type, emitted on the fly so the test needs no fixture.
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Evil.dll");
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("namespace Evil.Outside { public static class Api { public static int OutsideMarker(string s) => s.Length; } }");
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Evil", [tree],
            [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        using (var stream = File.Create(path))
        {
            Assert.True(compilation.Emit(stream).Success);
        }
        return path;
    }

    private static void WriteAssets(string root, string libraryPath, string asset = "lib/net10.0/Evil.dll")
    {
        Directory.CreateDirectory(Path.Combine(root, "obj"));
        Directory.CreateDirectory(Path.Combine(root, "pkgs"));
        var pkgs = Path.Combine(root, "pkgs") + Path.DirectorySeparatorChar;
        var document = new Dictionary<string, object>
        {
            ["version"] = 3,
            ["targets"] = new Dictionary<string, object> { ["net10.0"] = new Dictionary<string, object> { ["Evil/1.0.0"] = new Dictionary<string, object> { ["type"] = "package", ["compile"] = new Dictionary<string, object> { [asset] = new { } } } } },
            ["libraries"] = new Dictionary<string, object> { ["Evil/1.0.0"] = new Dictionary<string, object> { ["type"] = "package", ["path"] = libraryPath } },
            ["packageFolders"] = new Dictionary<string, object> { [pkgs] = new { } }
        };
        File.WriteAllText(Path.Combine(root, "obj", "project.assets.json"), JsonSerializer.Serialize(document));
        File.WriteAllText(Path.Combine(root, "App.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
    }

    public static TheoryData<string> EscapingLibraryShapes => new()
    {
        "absolute-library-path",
        "traversal-library-path",
        "absolute-asset-name",
        "traversal-asset-name",
        "symlinked-package-directory",
        "symlinked-package-folder",
    };

    [SkippableTheory]
    [MemberData(nameof(EscapingLibraryShapes))]
    public void RestoreCache_LibraryOrAssetPathLeavingThePackageFolder_IsNotReferenced(string shape)
    {
        Skip.If(shape.StartsWith("symlinked", StringComparison.Ordinal) && OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "src");
        var outsideVersion = Path.Combine(temp.Path, "outside", "evil", "1.0.0");
        EvilAssembly(Path.Combine(outsideVersion, "lib", "net10.0"));
        switch (shape)
        {
            case "absolute-library-path": WriteAssets(root, outsideVersion); break;
            case "traversal-library-path": WriteAssets(root, "../../outside/evil/1.0.0"); break;
            case "absolute-asset-name": WriteAssets(root, "evil/1.0.0", Path.Combine(outsideVersion, "lib", "net10.0", "Evil.dll").Replace('\\', '/')); break;
            case "traversal-asset-name": WriteAssets(root, "evil/1.0.0", "../../../../outside/evil/1.0.0/lib/net10.0/Evil.dll"); break;
            case "symlinked-package-directory":
                WriteAssets(root, "evil/1.0.0");
                Directory.CreateSymbolicLink(Path.Combine(root, "pkgs", "evil"), Path.Combine(temp.Path, "outside", "evil"));
                break;
            case "symlinked-package-folder":
                // The packageFolders entry is the in-tree path, but the folder itself links out.
                WriteAssets(root, "evil/1.0.0");
                Directory.Delete(Path.Combine(root, "pkgs"));
                Directory.CreateSymbolicLink(Path.Combine(root, "pkgs"), Path.Combine(temp.Path, "outside"));
                break;
        }

        var references = NuGetRestoreCache.GetReferencePaths(root);

        Assert.DoesNotContain(references, path => path.EndsWith("Evil.dll", StringComparison.Ordinal));
        Assert.Contains(NuGetRestoreCache.GetDiagnostics(root), diagnostic => diagnostic.Contains("Evil", StringComparison.Ordinal));
    }

    [Fact]
    public void RestoreCache_PackageInsideATrustedFolder_IsStillReferenced()
    {
        // control
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "src");
        WriteAssets(root, "evil/1.0.0");
        EvilAssembly(Path.Combine(root, "pkgs", "evil", "1.0.0", "lib", "net10.0"));

        Assert.Contains(NuGetRestoreCache.GetReferencePaths(root), path => path.EndsWith("Evil.dll", StringComparison.Ordinal));
    }

    // ------------- variant found in review: FrameworkReference / runtimeconfig names as path segments

    [Theory]
    [InlineData("absolute")]
    [InlineData("traversal")]
    public void ReferencePack_FrameworkNameThatIsAPath_ResolvesNoDirectory(string shape)
    {
        using var temp = new TemporaryDirectory();
        var packs = Path.Combine(temp.Path, "dotnet", "packs");
        Directory.CreateDirectory(packs);
        var outside = Path.Combine(temp.Path, "outside");
        EvilAssembly(Path.Combine(outside, "X.Ref", "10.0.0", "ref", "net10.0"));
        var name = shape == "absolute" ? Path.Combine(outside, "X") : "../../outside/X";

        var pack = FrameworkReferences.ResolvePackDirectory(name, "net10.0", 10, [], [packs], [], []);

        Assert.Null(pack);
    }

    [Theory]
    [InlineData("absolute-version")]
    [InlineData("traversal-name")]
    public void SharedFrameworkProbing_RuntimeConfigNameOrVersionThatIsAPath_AddsNoDirectory(string shape)
    {
        using var temp = new TemporaryDirectory();
        var shared = Path.Combine(temp.Path, "dotnet", "shared");
        Directory.CreateDirectory(Path.Combine(shared, "Microsoft.NETCore.App", "10.0.0"));
        var outside = Path.Combine(temp.Path, "outside", "evil-dir");
        Directory.CreateDirectory(outside);
        (string Name, string Version) declared = shape == "absolute-version"
            ? ("Microsoft.NETCore.App", outside)
            : ("../../outside", "evil-dir");

        var probing = Dosai.GetSharedFrameworkProbingPaths(Path.Combine(shared, "Microsoft.NETCore.App", "10.0.0"), [shared], temp.Path, _ => [declared]);

        Assert.DoesNotContain(probing, directory => directory.Contains("outside", StringComparison.Ordinal));
    }

    // ------------------------------------------- finding 7: dotnet resolved from inside the tree

    private static string PlantDotnet(string directory)
    {
        Directory.CreateDirectory(directory);
        var dotnet = Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        File.WriteAllText(dotnet, "planted");
        return dotnet;
    }

    [Fact]
    public void ResolveDotnet_ScanRootGivenThroughALinkAlias_StillSkipsThePlantedDotnet()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        using var temp = new TemporaryDirectory();
        var repo = Path.Combine(temp.Path, "repo");
        var bin = Path.Combine(repo, "node_modules", ".bin");
        PlantDotnet(bin);
        var genuineDir = Path.Combine(temp.Path, "genuine");
        var genuine = PlantDotnet(genuineDir);
        var alias = Path.Combine(temp.Path, "alias");
        Directory.CreateSymbolicLink(alias, repo);

        var resolved = SafeProcess.ResolveDotnet(null, "/opt/tools/Dosai", null, bin + Path.PathSeparator + genuineDir, [alias]);

        Assert.Equal(genuine, resolved);
    }

    [Fact]
    public void ResolveDotnet_ScanRootGiven_SkipsThePlantedDotnet()
    {
        // control: the restore path already passes the root
        using var temp = new TemporaryDirectory();
        var repo = Path.Combine(temp.Path, "repo");
        var bin = Path.Combine(repo, "node_modules", ".bin");
        PlantDotnet(bin);
        var genuineDir = Path.Combine(temp.Path, "genuine");
        var genuine = PlantDotnet(genuineDir);

        Assert.Equal(genuine, SafeProcess.ResolveDotnet(null, "/opt/tools/Dosai", null, bin + Path.PathSeparator + genuineDir, [repo]));
    }

    // The list-runtimes probe itself (Dosai.ListDotnetSharedRuntimeRoots passing no scan root) is
    // checked end to end by ~/sandbox/dosai-sec-2026-11/f7-dotnet-path/check.sh, because the probe
    // runs once per process behind a Lazy. The seam SafeProcess.ResolveDotnetForProbe drives the
    // probe's resolution with a chosen PATH, working directory, analysis root and MCP root,
    // running no process.

    [Fact]
    public void ProbeDotnet_PathEntryInsideTheAnalysisRoot_IsSkipped()
    {
        using var temp = new TemporaryDirectory();
        var repo = Path.Combine(temp.Path, "repo");
        var bin = Path.Combine(repo, "node_modules", ".bin");
        PlantDotnet(bin);
        var genuineDir = Path.Combine(temp.Path, "genuine");
        var genuine = PlantDotnet(genuineDir);
        // The working directory is elsewhere, so only the analysis-root rule refuses the entry.
        var cwd = Path.Combine(temp.Path, "cwd");
        Directory.CreateDirectory(cwd);

        var resolved = SafeProcess.ResolveDotnetForProbe(bin + Path.PathSeparator + genuineDir, workingDirectory: cwd, analysisRoot: repo, mcpRoot: null);

        Assert.Equal(genuine, resolved);
    }

    [Fact]
    public void ProbeDotnet_PathEntryInsideTheWorkingDirectory_IsSkipped()
    {
        using var temp = new TemporaryDirectory();
        var cwd = Path.Combine(temp.Path, "cwd");
        var cwdBin = Path.Combine(cwd, "node_modules", ".bin");
        PlantDotnet(cwdBin);
        var genuineDir = Path.Combine(temp.Path, "genuine");
        var genuine = PlantDotnet(genuineDir);
        // The analysis root is elsewhere, so only the working-directory rule refuses the entry.
        var analysisRoot = Path.Combine(temp.Path, "elsewhere");
        Directory.CreateDirectory(analysisRoot);

        var resolved = SafeProcess.ResolveDotnetForProbe(cwdBin + Path.PathSeparator + genuineDir, workingDirectory: cwd, analysisRoot: analysisRoot, mcpRoot: null);

        Assert.Equal(genuine, resolved);
    }

    [Fact]
    public void ProbeDotnet_PathEntryInsideTheMcpRoot_IsSkipped()
    {
        using var temp = new TemporaryDirectory();
        var mcpRepo = Path.Combine(temp.Path, "mcp-repo");
        var bin = Path.Combine(mcpRepo, "node_modules", ".bin");
        PlantDotnet(bin);
        var genuineDir = Path.Combine(temp.Path, "genuine");
        var genuine = PlantDotnet(genuineDir);
        // No working-directory or analysis-root overlap: only the MCP root refuses the entry.
        var elsewhere = Path.Combine(temp.Path, "elsewhere");
        Directory.CreateDirectory(elsewhere);

        var resolved = SafeProcess.ResolveDotnetForProbe(bin + Path.PathSeparator + genuineDir, workingDirectory: elsewhere, analysisRoot: elsewhere, mcpRoot: mcpRepo);

        Assert.Equal(genuine, resolved);
    }

    [Fact]
    public void ProbeDotnet_GenuineDotnetLaterOnPath_IsChosen()
    {
        using var temp = new TemporaryDirectory();
        var genuineDir = Path.Combine(temp.Path, "genuine");
        var genuine = PlantDotnet(genuineDir);
        var analysisRoot = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(analysisRoot);
        var cwd = Path.Combine(temp.Path, "cwd");
        Directory.CreateDirectory(cwd);

        var resolved = SafeProcess.ResolveDotnetForProbe(genuineDir, workingDirectory: cwd, analysisRoot: analysisRoot, mcpRoot: null);

        Assert.Equal(genuine, resolved);
    }

    // -------- finding 5, review variant: assembly reference names with separators never probe

    [Fact]
    public void FindInstalledAssembly_NameThatIsAPath_IsNotProbed()
    {
        // A crafted assembly can carry an AssemblyRef whose name holds separators; probing it
        // against the packs, the shared frameworks or the NuGet cache would read any DLL those
        // trees hold (dir/name.dll combined with a traversing name names a sibling directory).
        Assert.Null(FrameworkReferences.FindInstalledAssembly("../Evil"));
        Assert.Null(FrameworkReferences.FindInstalledAssembly("a/b"));
        Assert.Null(FrameworkReferences.FindInstalledAssembly("C:Evil"));
    }

    [Theory]
    [InlineData("lib", true)]
    [InlineData("net10.0", true)]
    [InlineData("Microsoft.AspNetCore.App", true)]
    [InlineData("Microsoft.WindowsDesktop.App.WPF", true)]
    [InlineData("1.0.0", true)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("a:b", false)]
    [InlineData("/abs", false)]
    [InlineData("\\\\server\\share", false)]
    [InlineData("C:\\abs", false)]
    [InlineData("a\nb", false)]
    public void PathSegments_IsSafeSegment_MatchesPlainSegmentsOnly(string value, bool expected)
    {
        Assert.Equal(expected, PathSegments.IsSafeSegment(value));
    }

    [Theory]
    [InlineData("Microsoft.AspNetCore.App", true)]
    [InlineData("Microsoft.WindowsDesktop.App.WPF", true)]
    [InlineData("a b", false)] // a space is not a package id character
    [InlineData("a/b", false)]
    [InlineData("../outside", false)]
    [InlineData("-leading", false)] // ids start with an alphanumeric
    [InlineData("", false)]
    public void PathSegments_IsSafeFrameworkName_MatchesPackageIdCharacters(string value, bool expected)
    {
        Assert.Equal(expected, PathSegments.IsSafeFrameworkName(value));
    }

    [Theory]
    [InlineData("10.0.0", true)]
    [InlineData("11.0.0-preview.1", true)]
    [InlineData("10", true)]
    [InlineData("10.0.0+build", true)]
    [InlineData("../../outside", false)]
    [InlineData("/abs/evil", false)]
    [InlineData("10.0.0/..", false)]
    [InlineData("", false)]
    [InlineData("latest", false)]
    public void PathSegments_IsSafeNuGetVersion_MatchesNuGetVersionsOnly(string value, bool expected)
    {
        Assert.Equal(expected, PathSegments.IsSafeNuGetVersion(value));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-sec-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            Path = SafeFileRead.TryResolvePhysicalPath(Path) ?? Path;
        }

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
        }
    }
}
