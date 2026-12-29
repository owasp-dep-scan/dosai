using System.Text.Json;
using Depscan;
using Depscan.DataFlow;
using Depscan.Infrastructure;
using Depscan.Model;
using Depscan.References;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     <c>--restore-output</c>: a project.assets.json that the build writes outside the scanned
///     folder (the artifacts output layout, a redirected obj folder) named by the caller. Each
///     tree here holds its projects under <c>src</c>, its restore output under <c>artifacts</c>
///     and its package cache under <c>cache</c>.
/// </summary>
public sealed class RestoreOutputOptionTests
{
    private const string Reader = """
        public class Reader
        {
            public static void Main(string[] args)
            {
                Sample.Lib.Client.Send(args[0]);
                System.Diagnostics.Process.Start(Sample.Core.Engine.Run(args[0]));
            }
        }
        """;

    private const string LibPurl = "pkg:nuget/Sample.Lib@1.0.0";
    private const string CorePurl = "pkg:nuget/Sample.Core@1.0.0";

    private sealed class Layout : TempTree
    {
        public Layout() : base("restore-output")
        {
            Source = Path.Combine(Root, "src");
            Cache = Path.Combine(Root, "cache");
            Directory.CreateDirectory(Source);
        }

        public string Source { get; }

        public string Cache { get; }

        public string Project(string name, string source = Reader, string extension = ".csproj", string file = "Reader.cs")
        {
            var directory = Path.Combine(Source, name);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, file), source);
            var project = Path.Combine(directory, name + extension);
            File.WriteAllText(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup>
                  <ItemGroup><PackageReference Include="Sample.Lib" Version="1.0.0" /></ItemGroup>
                </Project>
                """);
            return project;
        }

        /// <summary>Puts Sample.Lib and its dependency Sample.Core in the cache.</summary>
        public void Packages(string coreVersion = "1.0.0")
        {
            Package("Sample.Lib", "1.0.0", "namespace Sample.Lib; public static class Client { public static void Send(string s) { } }");
            Package("Sample.Core", coreVersion, "namespace Sample.Core; public static class Engine { public static string Run(string s) => s; }");
        }

        private void Package(string id, string version, string source)
        {
            var directory = Path.Combine(Cache, id.ToLowerInvariant(), version, "lib", "net8.0");
            Directory.CreateDirectory(directory);
            EmitFixture.Emit(directory, id, source, id + ".cs");
        }

        /// <summary>The assets file restore writes for <paramref name="projectFile" />, by default in <c>artifacts/obj</c>.</summary>
        public string Assets(string projectFile, string coreVersion = "1.0.0", string? directory = null)
        {
            directory ??= Path.Combine(Root, "artifacts", "obj", Path.GetFileNameWithoutExtension(projectFile));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "project.assets.json");
            var core = $"Sample.Core/{coreVersion}";
            var assets = new Dictionary<string, object>
            {
                ["version"] = 3,
                ["targets"] = new Dictionary<string, object>
                {
                    ["net8.0"] = new Dictionary<string, object>
                    {
                        [core] = Library("Sample.Core", new Dictionary<string, string>()),
                        ["Sample.Lib/1.0.0"] = Library("Sample.Lib", new Dictionary<string, string> { ["Sample.Core"] = coreVersion }),
                    },
                },
                ["libraries"] = new Dictionary<string, object>
                {
                    [core] = new { type = "package", path = $"sample.core/{coreVersion}" },
                    ["Sample.Lib/1.0.0"] = new { type = "package", path = "sample.lib/1.0.0" },
                },
                ["packageFolders"] = new Dictionary<string, object> { [Cache + Path.DirectorySeparatorChar] = new { } },
                ["project"] = new
                {
                    version = "1.0.0",
                    restore = new { projectPath = projectFile, projectStyle = "PackageReference", outputPath = directory },
                    frameworks = new Dictionary<string, object> { ["net8.0"] = new { targetAlias = "net8.0" } },
                },
            };
            File.WriteAllText(path, JsonSerializer.Serialize(assets));
            return path;
        }

        private static object Library(string id, Dictionary<string, string> dependencies) => new
        {
            type = "package",
            dependencies,
            compile = new Dictionary<string, object> { [$"lib/net8.0/{id}.dll"] = new { } },
            runtime = new Dictionary<string, object> { [$"lib/net8.0/{id}.dll"] = new { } },
        };

        /// <summary>A pattern file that makes the call into Sample.Core a sink.</summary>
        public string CoreSinkPatterns()
        {
            var path = Path.Combine(Root, "patterns.json");
            File.WriteAllText(path, """
                { "sinks": [ { "pattern": "Sample.Core.Engine.Run", "kind": "Method", "category": "command" } ] }
                """);
            return path;
        }

        public IDisposable TrustCache() => NuGetRestoreCache.OverrideTrustedPackageFoldersForTesting(Cache);
    }

    private static List<string> Purls(MethodsSlice slice) =>
        (slice.PackageReachability ?? []).Where(row => row.Reachable).Select(row => row.Purl).Order(StringComparer.Ordinal).ToList();

    private static MethodsSlice Scan(string root, params string[] named)
    {
        using var restoreOutput = RestoreOutputFiles.Apply(named);
        return Depscan.Dosai.GetMethodsSlice(root);
    }

    private static string Skipped(MethodsSlice slice) =>
        Assert.Single(slice.Diagnostics!, line => line.StartsWith("--restore-output ", StringComparison.Ordinal));

    [Fact]
    public void NamedFile_GivesDirectAndTransitivePackagesTheirPurls()
    {
        using var layout = new Layout();
        var project = layout.Project("App");
        layout.Packages();
        var assets = layout.Assets(project);
        var root = Path.GetDirectoryName(project)!;
        using var trust = layout.TrustCache();

        var without = Scan(root);
        var with = Scan(root, assets);
        var after = Scan(root);

        Assert.DoesNotContain(CorePurl, Purls(without));
        Assert.Contains(LibPurl, Purls(with));
        Assert.Contains(CorePurl, Purls(with));
        Assert.DoesNotContain(CorePurl, Purls(after));
    }

    [Fact]
    public void NamedFile_ReachesTheDataFlowReport()
    {
        using var layout = new Layout();
        var project = layout.Project("App");
        layout.Packages();
        var assets = layout.Assets(project);
        using var trust = layout.TrustCache();
        var root = Path.GetDirectoryName(project)!;
        var patterns = layout.CoreSinkPatterns();

        var without = DataFlowAnalyzer.Analyze(root, patterns);
        using var restoreOutput = RestoreOutputFiles.Apply([assets]);
        var with = DataFlowAnalyzer.Analyze(root, patterns);

        Assert.DoesNotContain(without.PackageReachability, row => row.Purl == CorePurl);
        Assert.Contains(with.PackageReachability, row => row.Purl == CorePurl && row.Reachable);
    }

    [Fact]
    public void NamedFile_CountsAsTheProjectsRestoreOutput()
    {
        using var layout = new Layout();
        var project = layout.Project("App");
        var assets = layout.Assets(project);
        var root = Path.GetDirectoryName(project)!;

        Assert.False(NuGetRestoreCache.IsEveryProjectRestored(root));
        using var restoreOutput = RestoreOutputFiles.Apply([assets]);

        Assert.True(NuGetRestoreCache.IsEveryProjectRestored(root));
    }

    [Fact]
    public void TwoProjects_EachKeepTheirOwnVersion()
    {
        using var layout = new Layout();
        var app = layout.Project("App");
        var tool = layout.Project("Tool", Reader.Replace("class Reader", "class Writer", StringComparison.Ordinal));
        layout.Packages("1.0.0");
        layout.Packages("2.0.0");
        var appAssets = layout.Assets(app);
        var toolAssets = layout.Assets(tool, coreVersion: "2.0.0");
        using var trust = layout.TrustCache();

        var slice = Scan(layout.Source, appAssets, toolAssets);

        Assert.Equal(CorePurl, CorePurlIn(slice, "App"));
        Assert.Equal("pkg:nuget/Sample.Core@2.0.0", CorePurlIn(slice, "Tool"));
    }

    private static string CorePurlIn(MethodsSlice slice, string project) =>
        Assert.Single(slice.MethodCalls!
            .Where(call => call.ClassName == "Engine" && call.Path!.StartsWith(project, StringComparison.Ordinal))
            .Select(call => call.Purl)
            .Distinct())!;

    [Fact]
    public void CSharpAndVisualBasic_BothBindThroughTheirNamedFiles()
    {
        using var layout = new Layout();
        var app = layout.Project("App");
        var tool = layout.Project("Tool", """
            Public Class Writer
                Public Sub Write()
                    Sample.Core.Engine.Run("x")
                End Sub
            End Class
            """, ".vbproj", "Writer.vb");
        layout.Packages("1.0.0");
        layout.Packages("2.0.0");
        var appAssets = layout.Assets(app);
        var toolAssets = layout.Assets(tool, coreVersion: "2.0.0");
        using var trust = layout.TrustCache();

        var slice = Scan(layout.Source, appAssets, toolAssets);

        Assert.Equal(CorePurl, CorePurlIn(slice, "App"));
        Assert.Equal("pkg:nuget/Sample.Core@2.0.0", CorePurlIn(slice, "Tool"));
    }

    [Fact]
    public void FileOfAnotherProject_IsSkippedWithItsReason()
    {
        using var layout = new Layout();
        var project = layout.Project("App");
        var other = Path.Combine(layout.Root, "elsewhere", "App.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "<Project />");
        layout.Packages();
        var assets = layout.Assets(other);
        using var trust = layout.TrustCache();

        var slice = Scan(Path.GetDirectoryName(project)!, assets);

        Assert.Contains("is not a project file of the scanned tree", Skipped(slice));
        Assert.DoesNotContain(CorePurl, Purls(slice));
    }

    [Theory]
    [InlineData("""{ "version": 3, "libraries": {} }""", "it records no project")]
    [InlineData("""{ "project": { "restore": { "projectPath": "App.csproj" } } }""", "is not a project file")]
    [InlineData("""[1]""", "it records no project")]
    [InlineData("{ broken", "it is not valid JSON")]
    public void UnusableFile_IsSkippedWithItsReason(string content, string reason)
    {
        using var layout = new Layout();
        var project = layout.Project("App");
        var assets = layout.Assets(project);
        File.WriteAllText(assets, content);

        var slice = Scan(Path.GetDirectoryName(project)!, assets);

        Assert.Contains(reason, Skipped(slice));
    }

    [Fact]
    public void BrokenFileBesideAGoodOne_CostsOnlyItself()
    {
        using var layout = new Layout();
        var project = layout.Project("App");
        layout.Packages();
        var assets = layout.Assets(project);
        var broken = layout.Assets(project, directory: Path.Combine(layout.Root, "broken"));
        File.WriteAllText(broken, "{ broken");
        var missing = Path.Combine(layout.Root, "missing", "project.assets.json");
        var renamed = Path.Combine(layout.Root, "broken", "other.json");
        File.Copy(assets, renamed);
        using var trust = layout.TrustCache();

        var slice = Scan(Path.GetDirectoryName(project)!, assets, broken, missing, renamed);

        Assert.Contains(CorePurl, Purls(slice));
        var skipped = slice.Diagnostics!.Where(line => line.StartsWith("--restore-output ", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, skipped.Count);
        Assert.Contains(skipped, line => line.Contains(broken) && line.Contains("not valid JSON"));
        Assert.Contains(skipped, line => line.Contains(missing) && line.Contains("does not exist"));
        Assert.Contains(skipped, line => line.Contains(renamed) && line.Contains("is not named project.assets.json"));
    }

    [Fact]
    public void ProjectUnderAnExcludedFolder_DoesNotTakeItsNamedFile()
    {
        using var layout = new Layout();
        var app = layout.Project("App");
        var tool = layout.Project("Tool");
        var toolAssets = layout.Assets(tool);

        using var exclusions = PathExclusions.Apply(layout.Source, ["Tool/**"]);
        var slice = Scan(layout.Source, toolAssets);

        Assert.Contains("is not a project file of the scanned tree", Skipped(slice));
        Assert.True(File.Exists(app));
    }

    [Fact]
    public void ExclusionThatMatchesTheNamedFile_DoesNotHideIt()
    {
        using var layout = new Layout();
        var project = layout.Project("App");
        layout.Packages();
        var assets = layout.Assets(project, directory: Path.Combine(layout.Source, "App", "intermediate"));
        using var trust = layout.TrustCache();

        using var exclusions = PathExclusions.Apply(layout.Source, ["**/intermediate/**"]);
        var slice = Scan(Path.Combine(layout.Source, "App"), assets);

        Assert.Contains(CorePurl, Purls(slice));
    }

    [Fact]
    public void FileTheWalkAlreadyFinds_IsReadOnce()
    {
        using var layout = new Layout();
        var project = layout.Project("App");
        layout.Packages();
        var assets = layout.Assets(project, directory: Path.Combine(layout.Source, "App", "obj"));
        using var trust = layout.TrustCache();

        var slice = Scan(Path.GetDirectoryName(project)!, assets);

        Assert.Contains("Resolved 2 package assemblies from NuGet restore output (1 project.assets.json).", slice.Diagnostics!);
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void LinkOnTheWayToTheTree_DoesNotMatter(bool scanThroughTheLink)
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        using var layout = new Layout();
        var project = layout.Project("App");
        layout.Packages();
        var link = Path.Combine(layout.Root, "link");
        Directory.CreateSymbolicLink(link, layout.Source);
        var linked = Path.Combine(link, "App", "App.csproj");
        var assets = layout.Assets(scanThroughTheLink ? project : linked);
        var root = Path.GetDirectoryName(scanThroughTheLink ? linked : project)!;
        using var trust = layout.TrustCache();

        var slice = Scan(root, assets);

        Assert.Contains(CorePurl, Purls(slice));
    }

    [Theory]
    [InlineData("methods", CorePurl, false)]
    [InlineData("dataflows", CorePurl, true)]
    [InlineData("agent-context", CorePurl, true)]
    [InlineData("crypto", "Resolved 2 package assemblies from NuGet restore output (1 project.assets.json).", false)]
    public void Command_ListsAndTakesTheOption(string command, string expected, bool takesPatterns)
    {
        using var layout = new Layout();
        var project = layout.Project("App");
        layout.Packages();
        var assets = layout.Assets(project);
        var output = Path.Combine(layout.Root, "out.json");
        string[] patterns = takesPatterns ? ["--patterns", layout.CoreSinkPatterns()] : [];

        var exit = CommandLine.Main([command, "--path", Path.GetDirectoryName(project)!, "--o", output,
            "--trust-package-folder", layout.Cache, "--restore-output", assets, .. patterns]);

        Assert.Equal(0, exit);
        Assert.Contains(expected, File.ReadAllText(output));
        Assert.Contains("--restore-output", HelpOf(command));
    }

    private static string HelpOf(string command)
    {
        var original = Console.Out;
        var help = new StringWriter();
        try
        {
            Console.SetOut(help);
            CommandLine.Main([command, "--help"]);
        }
        finally
        {
            Console.SetOut(original);
        }

        return help.ToString();
    }
}
