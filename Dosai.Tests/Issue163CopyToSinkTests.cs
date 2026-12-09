using Depscan;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #163: the two built-in <c>CopyTo</c> file sinks of the default pattern pack match
///     in-memory copies and miss the async upload copy. The <c>Name</c>/<c>Exact</c>/<c>CopyTo</c>
///     sink is compared with the method's bare name and the <c>Code</c>/<c>Contains</c>/<c>CopyTo(</c>
///     sink with the call's text, so <c>string.CopyTo</c>, <c>Array.CopyTo</c>,
///     <c>ReadOnlySpan&lt;char&gt;.CopyTo</c>, a <c>TryCopyTo(</c> whose text holds the pattern and a
///     <c>CopyTo</c> of the app's own type all come out as high <c>cli-&gt;file</c> flows although the
///     app writes no file, while <c>IFormFile.CopyToAsync</c> matches neither pattern although
///     docs/pattern-packs.md lists <c>CopyTo</c> under the upload and file copy helpers. Both sinks
///     live in the defaults every scan without a <c>--patterns</c> file uses, so every test here
///     runs them.
/// </summary>
public sealed class Issue163CopyToSinkTests
{
    private const string ConsoleProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net11.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
        </Project>
        """;

    // The report's console tree: five in-memory copies and no file write.
    private const string ConsoleProgram = """
        using System.Text;

        namespace CopyApp;

        public static class Program
        {
            public static void Main(string[] args)
            {
                var buffer = new char[64];
                args[0].CopyTo(0, buffer, 0, 1);

                var numbers = new int[4];
                args.CopyTo(numbers, 0);

                args[0].AsSpan().CopyTo(buffer);
                args[0].AsSpan().TryCopyTo(buffer);

                using var source = new MemoryStream(Encoding.UTF8.GetBytes(args[0]));
                using var target = new MemoryStream();
                source.CopyTo(target);

                var box = new Box();
                box.CopyTo(args[0]);
            }

            private sealed class Box
            {
                public void CopyTo(string destination)
                {
                }
            }
        }
        """;

    private const string UploadProject = """
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
        </Project>
        """;

    private const string AsyncUploadController = """
        using Microsoft.AspNetCore.Mvc;

        namespace UploadApp;

        [ApiController]
        [Route("upload")]
        public class UploadController : ControllerBase
        {
            [HttpPost]
            public async Task<IActionResult> Upload(IFormFile file)
            {
                await using var stream = System.IO.File.Create("upload.bin");
                await file.CopyToAsync(stream);
                return Ok();
            }
        }
        """;

    // The report's control: the same action copying with the sync overload.
    private const string SyncUploadController = """
        using Microsoft.AspNetCore.Mvc;

        namespace UploadApp;

        [ApiController]
        [Route("upload")]
        public class UploadController : ControllerBase
        {
            [HttpPost]
            public async Task<IActionResult> Upload(IFormFile file)
            {
                await using var stream = System.IO.File.Create("upload.bin");
                file.CopyTo(stream);
                return Ok();
            }
        }
        """;

    // The in-memory copies the report names, as their sink nodes render the called symbol. The
    // copy between the two MemoryStreams is deliberately absent: it carries the base
    // `Stream.CopyTo(Stream)` signature, the real file-copy surface a symbol-resolved sink keeps
    // matching, so its row says nothing about correctness either way.
    private static readonly string[] InMemoryCopySymbols =
    [
        "string.CopyTo",
        "System.Array.CopyTo",
        "System.ReadOnlySpan<char>.CopyTo",
        "System.ReadOnlySpan<char>.TryCopyTo",
        "CopyApp.Program.Box.CopyTo"
    ];

    // Check A of the reproducer: no in-memory copy is a file sink, neither as a slice's sink nor
    // as a sink node (the combined tree marks `TryCopyTo` sinks that no slice references). On the
    // baseline every row here is a high `cli->file` flow matched by the bare `CopyTo` name
    // pattern and the `CopyTo(` text pattern.
    [Fact]
    public void DataFlows_InMemoryCopyToCalls_AreNotFileSinks()
    {
        using var fixture = new TempTree();
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ConsoleProject);
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), ConsoleProgram);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        var sinkNodes = nodes.Values
            .Where(node => node.IsSink && IsInMemoryCopy(node))
            .Select(node => $"{node.Symbol} matched {string.Join(" and ", node.MatchedPatterns)}")
            .ToList();
        Assert.True(sinkNodes.Count == 0,
            "in-memory copies became file sinks although the app writes no file:\n" + string.Join("\n", sinkNodes));

        var slices = result.Slices
            .Where(slice => slice.SinkCategory == "file" && IsInMemoryCopy(nodes[slice.SinkId]))
            .Select(slice =>
            {
                var sink = nodes[slice.SinkId];
                return $"{slice.Severity} {slice.SourceCategory}->{slice.SinkCategory} {sink.Symbol} matched {string.Join(" and ", sink.MatchedPatterns)}";
            })
            .ToList();
        Assert.True(slices.Count == 0,
            "in-memory copies were reported as file flows although the app writes no file:\n" + string.Join("\n", slices));
    }

    // Check B of the reproducer: the upload copy the docs list under the file copy helpers. The
    // `IFormFile.CopyToAsync` call matched the `IFormFile` source pattern on the baseline but
    // neither `CopyTo` sink, so the report held no slice at all.
    [Fact]
    public void DataFlows_UploadCopyToAsync_IsAFileSink()
    {
        using var fixture = new TempTree();
        File.WriteAllText(Path.Combine(fixture.Root, "Upload.csproj"), UploadProject);
        File.WriteAllText(Path.Combine(fixture.Root, "UploadController.cs"), AsyncUploadController);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        var callNodes = nodes.Values.Where(node => (node.Symbol ?? "").Contains("IFormFile.CopyToAsync", StringComparison.Ordinal)).ToList();
        Assert.True(callNodes.Count > 0, "no node bound IFormFile.CopyToAsync; the ASP.NET reference pack did not resolve");
        Assert.Contains(callNodes, node => node.IsSink);

        var slices = result.Slices
            .Where(slice => (nodes[slice.SinkId].Symbol ?? "").Contains("IFormFile.CopyToAsync", StringComparison.Ordinal))
            .ToList();
        Assert.True(slices.Count > 0,
            "MISS: no IFormFile.CopyToAsync file slice (expected the upload copy as a file sink)");
        Assert.All(slices, slice => Assert.Equal("file", slice.SinkCategory));
    }

    // The report's control: the sync overload of the same copy must keep flowing, so the fix
    // cannot drop the upload copy surface as a whole. It passes on the baseline as well as the
    // fix, by design: it guards against over-narrowing rather than at the defect.
    [Fact]
    public void DataFlows_UploadSyncCopyTo_KeepsItsFileSlice()
    {
        using var fixture = new TempTree();
        File.WriteAllText(Path.Combine(fixture.Root, "Upload.csproj"), UploadProject);
        File.WriteAllText(Path.Combine(fixture.Root, "UploadController.cs"), SyncUploadController);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        var slice = Assert.Single(result.Slices, slice => (nodes[slice.SinkId].Symbol ?? "").Contains("IFormFile.CopyTo(", StringComparison.Ordinal));
        Assert.Equal("file", slice.SinkCategory);
    }

    // The fallback's positive side, the behavior AGENTS.md keeps for legacy trees with missing
    // references: a CopyTo on an unresolved type has no declaring type to resolve, so its bare
    // name and its call text stay file sinks. This holds on the baseline too; it pins the two
    // fallback patterns against a change that drops them, while the in-memory test above pins
    // their gate against a change that lets them match a resolved call again.
    [Fact]
    public void DataFlows_UnresolvedCopyTo_KeepsTheFileSinkFallback()
    {
        using var fixture = new TempTree();
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ConsoleProject);
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), """
            namespace MissingApp;

            public static class Program
            {
                public static void Main(string[] args)
                {
                    // Missing.Package never resolves: the CopyTo target binds nothing.
                    Missing.Package.File file = default;
                    file.CopyTo(args[0]);
                }
            }
            """);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        Assert.Contains(result.Patterns.Sinks, pattern => pattern is { Kind: DataFlowPatternKind.Name, Pattern: "CopyTo" });
        Assert.Contains(result.Patterns.Sinks, pattern => pattern is { Kind: DataFlowPatternKind.Code, Pattern: "CopyTo(" });

        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var slice = Assert.Single(result.Slices, slice => slice.SinkCategory == "file" && nodes[slice.SinkId].MatchedPatterns.Contains("CopyTo(", StringComparer.Ordinal));
        Assert.Equal("cli", slice.SourceCategory);
    }

    // The destination parameter names the new sinks' SinkParameters depend on (`destination` of
    // Stream.CopyTo, read here from the .NET 11 metadata): a tainted destination must stay the
    // copy's argument 0, so a future rename fails this test instead of silently dropping the
    // flows. Like the fallback pin, this holds on the baseline too (the bare CopyTo name counted
    // every argument); it guards the parameter list, not the defect.
    [Fact]
    public void DataFlows_StreamCopyTo_TaintedDestinationIsSinkArgumentZero()
    {
        using var fixture = new TempTree();
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ConsoleProject);
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), """
            namespace DestApp;

            public static class Program
            {
                public static void Main(string[] args)
                {
                    using var source = new MemoryStream();
                    source.CopyTo(System.IO.File.Create(args[0]));
                }
            }
            """);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var slice = Assert.Single(result.Slices, slice => slice.SinkCategory == "file" && (nodes[slice.SinkId].Symbol ?? "").StartsWith("System.IO.Stream.CopyTo", StringComparison.Ordinal));
        Assert.Equal(0, slice.SinkArgumentIndex);
    }

    private static bool IsInMemoryCopy(DataFlowNode node) =>
        InMemoryCopySymbols.Any(prefix => (node.Symbol ?? node.Name).StartsWith(prefix, StringComparison.Ordinal));

    private sealed class TempTree : IDisposable
    {
        public TempTree() => Directory.CreateDirectory(Root);

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dosai-issue163-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
