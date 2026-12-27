using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #163: the two built-in <c>CopyTo</c> file sinks of the default pattern pack matched
///     in-memory copies and missed the async upload copy. The <c>Name</c>/<c>Exact</c>/<c>CopyTo</c>
///     sink was compared with the method's bare name and the <c>Code</c>/<c>Contains</c>/<c>CopyTo(</c>
///     sink with the call's text, so <c>string.CopyTo</c>, <c>Array.CopyTo</c>,
///     <c>ReadOnlySpan&lt;char&gt;.CopyTo</c>, a <c>TryCopyTo(</c> whose text holds the pattern and a
///     <c>CopyTo</c> of the app's own type all came out as high <c>cli-&gt;file</c> flows although the
///     app writes no file, while <c>IFormFile.CopyToAsync</c> matched neither pattern although
///     docs/pattern-packs.md lists <c>CopyTo</c> under the upload and file copy helpers. The sinks
///     that replaced them are in the defaults every scan without a <c>--patterns</c> file uses, so
///     every test here runs them.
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

    // The in-memory copies the report names, as their sink nodes render the called symbol,
    // plus the copy between two MemoryStreams: it carries the base `Stream.CopyTo(Stream)`
    // signature, but its destination is statically a MemoryStream, so the copy sink skips it
    // by destination (the review's upload shape, in its console form).
    private static readonly string[] InMemoryCopySymbols =
    [
        "string.CopyTo",
        "System.Array.CopyTo",
        "System.ReadOnlySpan<char>.CopyTo",
        "System.ReadOnlySpan<char>.TryCopyTo",
        "System.IO.Stream.CopyTo",
        "CopyApp.Program.Box.CopyTo"
    ];

    // Check A of the reproducer: no in-memory copy is a file sink, neither as a slice's sink nor
    // as a sink node (the combined tree marks `TryCopyTo` sinks that no slice references).
    // Before the fix every row here was a high `cli->file` flow matched by the bare `CopyTo`
    // name pattern and the `CopyTo(` text pattern.
    [Fact]
    public void DataFlows_InMemoryCopyToCalls_AreNotFileSinks()
    {
        using var fixture = new TempTree("issue163");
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
    // `IFormFile.CopyToAsync` call matched the `IFormFile` source pattern before the fix but
    // neither `CopyTo` sink, so the report held no slice at all.
    [Fact]
    public void DataFlows_UploadCopyToAsync_IsAFileSink()
    {
        using var fixture = new TempTree("issue163");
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
    // cannot drop the upload copy surface as a whole. It passed before the fix as well, by
    // design: it guards against over-narrowing rather than at the defect.
    [Fact]
    public void DataFlows_UploadSyncCopyTo_KeepsItsFileSlice()
    {
        using var fixture = new TempTree("issue163");
        File.WriteAllText(Path.Combine(fixture.Root, "Upload.csproj"), UploadProject);
        File.WriteAllText(Path.Combine(fixture.Root, "UploadController.cs"), SyncUploadController);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        var slice = Assert.Single(result.Slices, slice => (nodes[slice.SinkId].Symbol ?? "").Contains("IFormFile.CopyTo(", StringComparison.Ordinal));
        Assert.Equal("file", slice.SinkCategory);
    }

    // The fallback's positive side, the behavior AGENTS.md keeps for legacy trees with missing
    // references: a CopyTo on an unresolved type has no declaring type to resolve, so its bare
    // name and its call text stay file sinks. This held before the fix too; it pins the two
    // fallback patterns against a change that drops them, while the in-memory test above pins
    // their gate against a change that lets them match a resolved call again.
    [Fact]
    public void DataFlows_UnresolvedCopyTo_KeepsTheFileSinkFallback()
    {
        using var fixture = new TempTree("issue163");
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
    // flows. Like the fallback pin, this held before the fix too (the bare CopyTo name counted
    // every argument); it guards the parameter list, not the defect.
    [Fact]
    public void DataFlows_StreamCopyTo_TaintedDestinationIsSinkArgumentZero()
    {
        using var fixture = new TempTree("issue163");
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

    // The review's destination shape: the same upload copied into a MemoryStream (and the
    // request body copied into one) writes no file, so the copy sink must not judge it,
    // while the copy into a File.Create stream beside it keeps its flow. Before the fix all
    // three were high http->file slices because the sink named the declaring type and never
    // looked at where the copy goes.
    private const string MemoryUploadController = """
        using Microsoft.AspNetCore.Mvc;

        namespace UploadApp;

        [ApiController]
        [Route("upload")]
        public class UploadController : ControllerBase
        {
            [HttpPost("disk")]
            public async Task<IActionResult> ToDisk(IFormFile file)
            {
                await using var stream = System.IO.File.Create("upload.bin");
                await file.CopyToAsync(stream);
                return Ok();
            }

            [HttpPost("memory")]
            public async Task<IActionResult> ToMemory(IFormFile file)
            {
                using var buffer = new System.IO.MemoryStream();
                await file.CopyToAsync(buffer);
                return Ok(buffer.Length);
            }

            [HttpPost("body")]
            public async Task<IActionResult> BodyToMemory()
            {
                using var buffer = new System.IO.MemoryStream();
                await Request.Body.CopyToAsync(buffer);
                return Ok(buffer.Length);
            }
        }
        """;

    [Fact]
    public void DataFlows_UploadCopyToMemoryStream_IsNotAFileSink()
    {
        using var fixture = new TempTree("issue163");
        File.WriteAllText(Path.Combine(fixture.Root, "Upload.csproj"), UploadProject);
        File.WriteAllText(Path.Combine(fixture.Root, "UploadController.cs"), MemoryUploadController);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        var fileSlices = result.Slices.Where(slice => slice.SinkCategory == "file").ToList();
        var slice = Assert.Single(fileSlices);
        Assert.Equal("http", slice.SourceCategory);
        // The disk copy is the only file flow: its sink is the CopyToAsync on the File.Create stream.
        Assert.Equal("ToDisk", nodes[slice.SourceId].MethodName);
    }

    // The built-tree half: the source pass suppresses the memory copy and writes no claim
    // fingerprint for it, so the assembly pass must suppress it by destination provenance
    // or it re-adds the flow from IL. The disk copy beside it keeps both passes' one slice.
    private const string BuiltUploadProgram = """
        using System;
        using System.Diagnostics;
        using System.IO;
        using System.Threading.Tasks;

        namespace UploadApp;

        public static class Program
        {
            public static async Task Main(string[] args)
            {
                await using var disk = File.Create("upload.bin");
                await File.OpenRead(args[0]).CopyToAsync(disk);
                using var buffer = new MemoryStream();
                await File.OpenRead(args[0]).CopyToAsync(buffer);
                _ = buffer.Length;
            }
        }
        """;

    [Fact]
    public void DataFlows_BuiltTree_UploadCopyToMemoryStream_IsNotAFileSinkInEitherPass()
    {
        using var fixture = new TempTree("issue163");
        var bin = Path.Combine(fixture.Root, "bin", "Release", "net11.0");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), BuiltUploadProgram);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ConsoleProject);
        EmitFixture.EmitApplication(Path.Combine(bin, "App.dll"), "App",
            (Path.Combine(fixture.Root, "obj", "Release", "net11.0", "App.GlobalUsings.g.cs"), "global using System;\nglobal using System.IO;\n"),
            (Path.Combine(fixture.Root, "Program.cs"), BuiltUploadProgram));

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        var copySlices = result.Slices
            .Where(slice => slice.SinkCategory == "file" && nodes[slice.SinkId].Name == "CopyToAsync")
            .ToList();
        Assert.Single(copySlices);
    }

    private const string MemoryThenDiskController = """
        using Microsoft.AspNetCore.Mvc;

        namespace UploadApp;

        [ApiController]
        [Route("upload")]
        public class UploadController : ControllerBase
        {
            private readonly System.IO.MemoryStream _held = new();

            [HttpPost("bytes")]
            public async Task<IActionResult> Bytes(IFormFile file)
            {
                using var buffer = new System.IO.MemoryStream();
                await file.CopyToAsync(buffer);
                await System.IO.File.WriteAllBytesAsync("upload.bin", buffer.ToArray());
                return Ok();
            }

            [HttpPost("field")]
            public IActionResult Field(IFormFile file)
            {
                file.CopyTo(_held);
                System.IO.File.WriteAllBytes("upload.bin", _held.ToArray());
                return Ok();
            }

            [HttpPost("write-to")]
            public IActionResult WriteTo(IFormFile file)
            {
                using var buffer = new System.IO.MemoryStream();
                file.CopyTo(buffer);
                using var disk = System.IO.File.Create("upload.bin");
                buffer.WriteTo(disk);
                return Ok();
            }

            [HttpPost("both")]
            public IActionResult Both(IFormFile first, IFormFile second)
            {
                using var buffer = new System.IO.MemoryStream();
                first.CopyTo(buffer);
                second.CopyTo(buffer);
                System.IO.File.WriteAllBytes("upload.bin", buffer.ToArray());
                return Ok();
            }

            [HttpPost("memory")]
            public IActionResult Memory(IFormFile file)
            {
                using var buffer = new System.IO.MemoryStream();
                file.CopyTo(buffer);
                using var second = new System.IO.MemoryStream();
                buffer.WriteTo(second);
                return Ok(second.Length);
            }
        }
        """;

    [Fact]
    public void DataFlows_UploadSavedThroughAMemoryStream_IsReportedWhereItIsWrittenToDisk()
    {
        using var fixture = new TempTree("issue163");
        File.WriteAllText(Path.Combine(fixture.Root, "Upload.csproj"), UploadProject);
        File.WriteAllText(Path.Combine(fixture.Root, "UploadController.cs"), MemoryThenDiskController);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);

        Assert.Equal(["Both WriteAllBytes", "Bytes WriteAllBytesAsync", "Field WriteAllBytes", "WriteTo WriteTo"], FileSinks(result, "http"));
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var both = Assert.Single(result.Slices, slice => nodes[slice.SinkId].MethodName == "Both");
        Assert.Equal(["first", "second"], both.NodeIds.Select(id => nodes[id]).Where(node => node.IsSource).Select(node => node.Name));
    }

    private const string StreamThenDiskProgram = """
        using System;
        using System.IO;
        using System.Threading.Tasks;

        namespace CopyApp;

        public static class Program
        {
            public static void Main()
            {
                Bytes();
                BytesAsync().Wait();
                WriteTo();
                Save(Console.OpenStandardInput());
            }

            private static void Bytes()
            {
                using var buffer = new MemoryStream();
                Console.OpenStandardInput().CopyTo(buffer);
                File.WriteAllBytes("input.bin", buffer.ToArray());
            }

            private static async Task BytesAsync()
            {
                using var buffer = new MemoryStream();
                await Console.OpenStandardInput().CopyToAsync(buffer);
                await File.WriteAllBytesAsync("input.bin", buffer.ToArray());
            }

            private static void WriteTo()
            {
                using var buffer = new MemoryStream();
                Console.OpenStandardInput().CopyTo(buffer);
                using var disk = File.Create("input.bin");
                buffer.WriteTo(disk);
            }

            private static void Save(Stream source)
            {
                using var buffer = new MemoryStream();
                source.CopyTo(buffer);
                File.WriteAllBytes("input.bin", buffer.ToArray());
            }
        }
        """;

    [Fact]
    public void DataFlows_BuildOutputAlone_InputSavedThroughAMemoryStreamIsReported()
    {
        using var fixture = new TempTree("issue163");
        EmitFixture.EmitApplication(Path.Combine(fixture.Root, "App.dll"), "App", (Path.Combine(fixture.Root, "Program.cs"), StreamThenDiskProgram));

        var result = DataFlowAnalyzer.Analyze(Path.Combine(fixture.Root, "App.dll"));

        Assert.Equal(["Bytes WriteAllBytes", "Main Save", "MoveNext WriteAllBytesAsync", "WriteTo WriteTo"], FileSinks(result, "cli"));
    }

    private const string KeptInMemoryProgram = """
        using System;
        using System.IO;

        namespace CopyApp;

        public class Program
        {
            private static readonly MemoryStream Shared = new MemoryStream();
            private readonly MemoryStream _held = new MemoryStream();

            private MemoryStream Held => _held;

            public static void Main()
            {
                Disk();
                Chosen(true);
                ChosenInTheCall(true);
                FileOrMemoryInTheCall(true);
                GivenOrMemory(null);
                GivenMemoryOrMemory(null);
                EitherBuffer(true);
                StaticField();
                Returned();
                Constructed();
                Parameter(new MemoryStream());
                Cast(new MemoryStream());
                Own(Console.OpenStandardInput());
                new Program().Members();
                new Program().InstanceDisk(null, null);
                new Program().InstanceMemory(null);
            }

            private static void Disk()
            {
                using var target = File.Create("input.bin");
                Console.OpenStandardInput().CopyTo(target);
            }

            private static void Chosen(bool keep)
            {
                using Stream target = keep ? new MemoryStream() : File.Create("input.bin");
                Console.OpenStandardInput().CopyTo(target);
            }

            private static void ChosenInTheCall(bool keep)
            {
                Console.OpenStandardInput().CopyTo(keep ? new MemoryStream() : File.Create("input.bin"));
            }

            private static void FileOrMemoryInTheCall(bool keep)
            {
                Console.OpenStandardInput().CopyTo(keep ? File.Create("input.bin") : new MemoryStream());
            }

            private static void GivenOrMemory(Stream given)
            {
                Console.OpenStandardInput().CopyTo(given ?? new MemoryStream());
            }

            private static void GivenMemoryOrMemory(MemoryStream given)
            {
                Console.OpenStandardInput().CopyTo(given ?? new MemoryStream());
            }

            private static void EitherBuffer(bool first)
            {
                Console.OpenStandardInput().CopyTo(first ? Shared : Make());
            }

            private static void StaticField()
            {
                Console.OpenStandardInput().CopyTo(Shared);
            }

            private static MemoryStream Make() => new MemoryStream();

            private static void Returned()
            {
                Console.OpenStandardInput().CopyTo(Make());
            }

            private static void Constructed()
            {
                Console.OpenStandardInput().CopyTo(new MemoryStream());
            }

            private static void Parameter(MemoryStream target)
            {
                Console.OpenStandardInput().CopyTo(target);
            }

            private static void Cast(Stream target)
            {
                Console.OpenStandardInput().CopyTo((MemoryStream)target);
            }

            private static void Own(Stream source)
            {
                using var buffer = new MemoryStream();
                source.CopyTo(buffer);
            }

            private void Members()
            {
                Console.OpenStandardInput().CopyTo(_held);
                Console.OpenStandardInput().CopyTo(Held);
            }

            private void InstanceDisk(Stream disk, MemoryStream memory)
            {
                Console.OpenStandardInput().CopyTo(disk);
            }

            private void InstanceMemory(MemoryStream memory)
            {
                Console.OpenStandardInput().CopyTo(memory);
            }
        }
        """;

    [Fact]
    public void DataFlows_BuiltTree_CopyIntoADeclaredMemoryStream_IsNotAFileSinkInEitherPass()
    {
        using var fixture = new TempTree("issue163");
        var bin = Path.Combine(fixture.Root, "bin", "Release", "net11.0");
        Directory.CreateDirectory(bin);
        var program = Path.Combine(fixture.Root, "Program.cs");
        File.WriteAllText(program, KeptInMemoryProgram);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), ConsoleProject);
        var build = EmitFixture.EmitApplication(Path.Combine(bin, "App.dll"), "App", (program, KeptInMemoryProgram));

        foreach (var root in new[] { fixture.Root, build })
        {
            var result = DataFlowAnalyzer.Analyze(root);

            Assert.Equal(
                ["Chosen CopyTo", "ChosenInTheCall CopyTo", "Disk CopyTo", "FileOrMemoryInTheCall CopyTo", "GivenOrMemory CopyTo", "InstanceDisk CopyTo"],
                FileSinks(result, "cli"));
            Assert.Equal(6, result.Slices.Count);
        }
    }

    private const string StoredThenSavedProgram = """
        using System;
        using System.IO;

        namespace CopyApp;

        public class Store
        {
            private readonly MemoryStream _held = new MemoryStream();

            public void Keep(Stream source) => source.CopyTo(_held);

            public void Save() => File.WriteAllBytes("input.bin", _held.ToArray());
        }

        public static class Program
        {
            private static readonly MemoryStream Shared = new MemoryStream();

            public static void Main()
            {
                var store = new Store();
                store.Keep(Console.OpenStandardInput());
                store.Save();
                Console.OpenStandardInput().CopyTo(Shared);
                File.WriteAllBytes("input.bin", Shared.ToArray());
            }
        }
        """;

    [Fact]
    public void DataFlows_BuildOutputAlone_InputKeptInAFieldIsReportedWhereItIsSaved()
    {
        using var fixture = new TempTree("issue163");
        var build = EmitFixture.EmitApplication(Path.Combine(fixture.Root, "App.dll"), "App", (Path.Combine(fixture.Root, "Program.cs"), StoredThenSavedProgram));

        var result = DataFlowAnalyzer.Analyze(build);

        Assert.Equal(["Main Save", "Main WriteAllBytes"], FileSinks(result, "cli"));
    }

    private static List<string> FileSinks(DataFlowResult result, string sourceCategory)
    {
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        return result.Slices
            .Where(slice => slice.SinkCategory == "file" && slice.SourceCategory == sourceCategory)
            .Select(slice => $"{nodes[slice.SinkId].MethodName} {nodes[slice.SinkId].Name}")
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    // The interprocedural shape: the wrapper forwards its destination parameter, so the
    // summary records the sink parameter without the destination type — the call site that
    // passes a MemoryStream must not fire, the one passing a file stream must.
    private const string WrapperUploadController = """
        using System.IO;
        using System.Threading.Tasks;
        using Microsoft.AspNetCore.Mvc;

        namespace UploadApp;

        [ApiController]
        [Route("upload")]
        public class UploadController : ControllerBase
        {
            private static async Task Save(IFormFile file, Stream destination) => await file.CopyToAsync(destination);

            [HttpPost("memory")]
            public async Task<IActionResult> ToMemory(IFormFile file)
            {
                using var buffer = new MemoryStream();
                await Save(file, buffer);
                return Ok(buffer.Length);
            }

            [HttpPost("disk")]
            public async Task<IActionResult> ToDisk(IFormFile file)
            {
                await using var stream = System.IO.File.Create("upload.bin");
                await Save(file, stream);
                return Ok();
            }
        }
        """;

    [Fact]
    public void DataFlows_WrapperCopyToMemoryStreamDestination_IsNotAFileSink()
    {
        using var fixture = new TempTree("issue163");
        File.WriteAllText(Path.Combine(fixture.Root, "Upload.csproj"), UploadProject);
        File.WriteAllText(Path.Combine(fixture.Root, "UploadController.cs"), WrapperUploadController);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        var fileSlices = result.Slices.Where(slice => slice.SinkCategory == "file" && nodes[slice.SinkId].MethodName == "Save").ToList();
        var slice = Assert.Single(fileSlices);
        Assert.Equal("http", slice.SourceCategory);
    }

    private static bool IsInMemoryCopy(DataFlowNode node) =>
        InMemoryCopySymbols.Any(prefix => (node.Symbol ?? node.Name).StartsWith(prefix, StringComparison.Ordinal));
}
