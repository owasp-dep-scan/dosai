using System.Text.Json;
using Depscan.DataFlow;
using Depscan.Model;
using Xunit;

namespace Dosai.Tests;

// December 2026 security report, finding 6: the GHSA-pw49 fix stops an assembly reached
// through an in-tree link whose target is outside the scan root from joining the source
// compilation and the inventory, but the IL passes (the call graph and the data-flow pass,
// through AssemblyScope) and crypto's build-output reference sweep still opened and read it,
// so source lines from a file outside the tree reached the exported graphs.
public class OutOfTreeAssemblyLinkTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private const string VendorSource = """
namespace Vendor
{
    public class Tool
    {
        public string Run(string input) { return input; }
    }
}
""";

    private const string Project =
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>";

    [SkippableFact]
    public void OutOfTreeSymlink_TheIlPassesSkipIt()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating links needs elevation on Windows.");
        RunLinkScenario(tree => Directory.CreateSymbolicLink(Path.Combine(tree, "lib"), Path.Combine("..", "outside-lib")));
    }

    [SkippableFact]
    public void OutOfTreeJunction_TheIlPassesSkipIt()
    {
        Skip.If(!OperatingSystem.IsWindows(), "A junction is the Windows directory link that needs no elevation.");
        RunLinkScenario(tree => CreateJunction(Path.Combine(tree, "lib"), Path.GetFullPath(Path.Combine(tree, "..", "outside-lib"))));
    }

    [SkippableFact]
    public void OutOfTreeDirectorySymlink_TheIlPassesSkipIt()
    {
        Skip.If(!OperatingSystem.IsWindows(), "A directory symbolic link needs developer mode or elevation on Windows.");
        RunLinkScenario(tree =>
        {
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(tree, "lib"), Path.Combine("..", "outside-lib"));
            }
            catch (IOException ex)
            {
                Skip.If(true, $"Symbolic link creation refused on this host: {ex.Message}");
            }
        });
    }

    private static void RunLinkScenario(Action<string> createLink)
    {
        var root = Path.Combine(Path.GetTempPath(), "dosai-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // The library builds outside the tree; the tree holds only a link to it, and the
            // tree's own source so the tree counts as one holding source files.
            var outside = Path.Combine(root, "outside-lib");
            Directory.CreateDirectory(outside);
            EmitFixture.Emit(outside, "Vendor", VendorSource, "Tool.cs");
            var tree = Path.Combine(root, "tree");
            Directory.CreateDirectory(tree);
            File.WriteAllText(Path.Combine(tree, "App.csproj"), Project);
            File.WriteAllText(Path.Combine(tree, "Program.cs"), "class Program { static void Main() { System.Console.WriteLine(1); } }\n");
            createLink(tree);
            Skip.If(!Directory.Exists(Path.Combine(tree, "lib")), "The link was not created on this host.");

            var methods = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree), JsonOptions)!;
            Assert.DoesNotContain(methods.CallGraph!.Nodes, node => (node.Id ?? string.Empty).Contains("Vendor.Tool.Run", StringComparison.Ordinal));

            var dataflows = DataFlowAnalyzer.Analyze(tree);
            Assert.DoesNotContain(dataflows.Nodes, node => (node.Symbol ?? node.Name ?? string.Empty).Contains("Tool.Run", StringComparison.Ordinal));
            Assert.Equal(1, dataflows.Statistics.FilesAnalyzed);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.NotNull(process);
        process.WaitForExit();
    }
}
