using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Depscan.DataFlow;
using Depscan.Model;
using Depscan.References;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #140: in a minimal-API app, the deserialization weakness and exploit chain of a
///     sink inside a route lambda were attributed to the program's Cli entry point (the
///     data-flow nodes of a lambda body carried the enclosing top-level method's id, which is
///     the Cli entry point's own MethodId, so the reverse-walk resolution landed on it), and
///     <c>PackageReachability.EntryPointIds</c> stayed empty in both reports. The tests pin the
///     two reproducers of the issue (plain, and the RequireAuthorization variant) and the
///     handler shapes a route can take: each sink must be attributed to exactly its own route,
///     a clean route beside it must keep nothing, and the package reachability facts must name
///     the route entry point.
/// </summary>
public sealed class Issue140MinimalApiRouteAttributionTests
{
    private const string ImportEp = "ep:op:svc:minimal-api:_/Program.cs#POST:/import";
    private const string HealthEp = "ep:op:svc:minimal-api:_/Program.cs#GET:/health";
    private const string NewtonsoftPurl = "pkg:nuget/Newtonsoft.Json@12.0.3";

    internal const string PlainProgram = """
using Newtonsoft.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/health", () => Results.Ok("ok"));

app.MapPost("/import", (HttpRequest request) =>
{
    using var reader = new StreamReader(request.Body);
    var body = reader.ReadToEnd();
    var payload = JsonConvert.DeserializeObject<Dictionary<string, string>>(body);
    return Results.Ok(new { imported = payload?.Count ?? 0 });
});

app.Run();
""";

    private const string AuthorizedProgram = """
using Newtonsoft.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAuthentication();
builder.Services.AddAuthorization();
var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok("ok"));

app.MapPost("/import", (HttpRequest request) =>
{
    using var reader = new StreamReader(request.Body);
    var body = reader.ReadToEnd();
    var payload = JsonConvert.DeserializeObject<Dictionary<string, string>>(body);
    return Results.Ok(new { imported = payload?.Count ?? 0 });
}).RequireAuthorization();

app.Run();
""";

    [Fact]
    public void DataFlows_PlainReproducer_AttributesTheSinkChainAndWeaknessToItsRoute()
    {
        using var fixture = new MinimalApiFixture(PlainProgram, emitBuild: true);
        var result = DataFlowAnalyzer.Analyze(fixture.Path, patternPacks: "all");

        var chain = Assert.Single(DeserializationChains(result));
        Assert.Equal(ImportEp, chain.EntryPointId);
        Assert.Equal("anonymous-http", chain.Exposure);

        // Every weakness over the /import sink (the Roslyn pass and the IL pass of the build
        // each hold one) names its own route, never the health route or the Cli entry point.
        var weaknesses = result.WeaknessCandidates.Where(weakness => weakness.SinkCategory == "deserialization").ToList();
        Assert.NotEmpty(weaknesses);
        Assert.All(weaknesses, weakness =>
        {
            Assert.Equal(ImportEp, weakness.EntryPointId);
            Assert.Equal("/import", weakness.Route);
        });
        Assert.DoesNotContain(result.WeaknessCandidates, weakness => weakness.EntryPointId == HealthEp);
        Assert.DoesNotContain(result.WeaknessCandidates, weakness => weakness.EntryPointId is not null && CliEntryPoints(result).Contains(weakness.EntryPointId));
        Assert.DoesNotContain(result.ExploitChains, chain => CliEntryPoints(result).Contains(chain.EntryPointId));

        var newtonsoft = result.PackageReachability.Single(reachability => reachability.Purl == NewtonsoftPurl);
        Assert.True(newtonsoft.Reachable);
        Assert.Contains(ImportEp, newtonsoft.EntryPointIds);
    }

    [Fact]
    public void DataFlows_RequireAuthorizationReproducer_ExposesTheChainAsAuthenticatedHttp()
    {
        using var fixture = new MinimalApiFixture(AuthorizedProgram, emitBuild: true);
        var result = DataFlowAnalyzer.Analyze(fixture.Path, patternPacks: "all");

        var chain = Assert.Single(DeserializationChains(result));
        Assert.Equal(ImportEp, chain.EntryPointId);
        Assert.Equal("authenticated-http", chain.Exposure);

        var weaknesses = result.WeaknessCandidates.Where(weakness => weakness.SinkCategory == "deserialization").ToList();
        Assert.NotEmpty(weaknesses);
        Assert.All(weaknesses, weakness => Assert.Equal(ImportEp, weakness.EntryPointId));
    }

    [Fact]
    public void Methods_PlainReproducer_PackageReachabilityListsTheRouteEntryPoint()
    {
        using var fixture = new MinimalApiFixture(PlainProgram, emitBuild: true);
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), Roadmap.RoadmapTemporaryDirectory.JsonOptions)!;

        var newtonsoft = slice.PackageReachability!.Single(reachability => reachability.Purl == NewtonsoftPurl);
        Assert.True(newtonsoft.Reachable);
        Assert.Contains(ImportEp, newtonsoft.EntryPointIds);
    }

    public static TheoryData<string, string, string> HandlerShapes() => new()
    {
        // An inline lambda handler: the dominant form, the issue's reproducer.
        {
            "inline-lambda", """
using Newtonsoft.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/health", () => Results.Ok("ok"));
app.MapPost("/import", (HttpRequest request) =>
{
    var payload = JsonConvert.DeserializeObject<Dictionary<string, string>>(new StreamReader(request.Body).ReadToEnd());
    return Results.Ok(payload?.Count ?? 0);
});

app.Run();
""", ImportEp
        },
        // A method group: the handler is a static method of its own.
        {
            "method-group", """
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/health", () => Results.Ok("ok"));
app.MapPost("/import", Handlers.Import);

app.Run();

public static class Handlers
{
    public static IResult Import(HttpRequest request)
    {
        var payload = JsonConvert.DeserializeObject<Dictionary<string, string>>(new StreamReader(request.Body).ReadToEnd());
        return Results.Ok(payload?.Count ?? 0);
    }
}
""", ImportEp
        },
        // A local function handler.
        {
            "local-function", """
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/health", () => Results.Ok("ok"));
app.MapPost("/import", Import);

app.Run();

IResult Import(HttpRequest request)
{
    var payload = JsonConvert.DeserializeObject<Dictionary<string, string>>(new StreamReader(request.Body).ReadToEnd());
    return Results.Ok(payload?.Count ?? 0);
}
""", ImportEp
        },
        // A route under a MapGroup whose own RequireAuthorization applies to every route in it.
        {
            "authorized-group", """
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAuthentication();
builder.Services.AddAuthorization();
var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

var api = app.MapGroup("/api").RequireAuthorization();
api.MapPost("/import", (HttpRequest request) =>
{
    var payload = JsonConvert.DeserializeObject<Dictionary<string, string>>(new StreamReader(request.Body).ReadToEnd());
    return Results.Ok(payload?.Count ?? 0);
});
app.MapGet("/health", () => Results.Ok("ok"));

app.Run();
""", "ep:op:svc:minimal-api:_/Program.cs#POST:/api/import"
        },
        // Two registrations on one line: the line heuristic cannot tell the two lambdas apart,
        // the handler's own id must.
        {
            "same-line", """
using Newtonsoft.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/health", () => Results.Ok("ok"));
app.MapPost("/a", (HttpRequest request) => JsonConvert.DeserializeObject<Dictionary<string, string>>(new StreamReader(request.Body).ReadToEnd())); app.MapPost("/b", (HttpRequest request) => Results.Ok("ok"));

app.Run();
""", "ep:op:svc:minimal-api:_/Program.cs#POST:/a"
        },
        // The sink sits in a lambda nested in the route lambda: the flow still belongs to the
        // route, the nearest enclosing function that is an entry point.
        {
            "nested-lambda", """
using Newtonsoft.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/health", () => Results.Ok("ok"));
app.MapPost("/import", (HttpRequest request) =>
{
    Func<object?> work = () =>
    {
        using var reader = new StreamReader(request.Body);
        return JsonConvert.DeserializeObject<Dictionary<string, string>>(reader.ReadToEnd());
    };
    return Results.Ok(work());
});

app.Run();
""", ImportEp
        },
        // The sink sits in a local function declared inside the route lambda, which the walk
        // analyzes as its own root.
        {
            "local-function-in-route", """
using Newtonsoft.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/health", () => Results.Ok("ok"));
app.MapPost("/import", (HttpRequest request) =>
{
    object? Parse()
    {
        using var reader = new StreamReader(request.Body);
        return JsonConvert.DeserializeObject<Dictionary<string, string>>(reader.ReadToEnd());
    }

    return Results.Ok(Parse());
});

app.Run();
""", ImportEp
        }
    };

    [Theory]
    [MemberData(nameof(HandlerShapes))]
    public void DataFlows_HandlerShape_AttributesEachSinkToExactlyItsOwnRoute(string name, string program, string expectedEntryPointId)
    {
        using var fixture = new MinimalApiFixture(program, emitBuild: false);
        var result = DataFlowAnalyzer.Analyze(fixture.Path, patternPacks: "all");

        var weaknesses = result.WeaknessCandidates.Where(weakness => weakness.SinkCategory == "deserialization").ToList();
        Assert.NotEmpty(weaknesses);
        Assert.All(weaknesses, weakness => Assert.Equal(expectedEntryPointId, weakness.EntryPointId));

        var chain = Assert.Single(DeserializationChains(result));
        Assert.Equal(expectedEntryPointId, chain.EntryPointId);
        Assert.Equal(name == "authorized-group" ? "authenticated-http" : "anonymous-http", chain.Exposure);

        Assert.DoesNotContain(result.WeaknessCandidates, weakness => weakness.EntryPointId is not null && CliEntryPoints(result).Contains(weakness.EntryPointId));
        Assert.DoesNotContain(result.ExploitChains, chain => CliEntryPoints(result).Contains(chain.EntryPointId));

        var newtonsoft = result.PackageReachability.Single(reachability => reachability.Purl == NewtonsoftPurl);
        Assert.Contains(expectedEntryPointId, newtonsoft.EntryPointIds);
    }

    private static List<ExploitChain> DeserializationChains(DataFlowResult result)
    {
        var sinksBySlice = result.Slices.ToDictionary(slice => slice.Id, slice => slice.SinkCategory, StringComparer.Ordinal);
        return result.ExploitChains.Where(chain => chain.SliceId is not null && sinksBySlice.GetValueOrDefault(chain.SliceId) == "deserialization").ToList();
    }

    private static HashSet<string> CliEntryPoints(DataFlowResult result) => [.. result.EntryPoints.Where(entry => entry.Kind == "Cli").Select(entry => entry.Id)];

    /// <summary>
    ///     A minimal-API tree shaped like the issue's reproducer: a web project whose only
    ///     package is an emitted Newtonsoft.Json (a real assembly named and namespaced like the
    ///     real one, so the deserialization sink pattern and the package purl both bind), a
    ///     project.assets.json offering it, and, for the reproducer tests, a build of the program
    ///     under <c>bin/Debug/net11.0</c> so the IL pass holds the same flows as the real tree.
    ///     The build is emitted by Roslyn against minimal hosting stubs; the tree's own analysis
    ///     binds the real framework reference pack.
    /// </summary>
    internal sealed class MinimalApiFixture : IDisposable
    {
        public MinimalApiFixture(string program, bool emitBuild)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue140-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "aspnet-service.csproj"), """
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Newtonsoft.Json" Version="12.0.3" />
  </ItemGroup>
</Project>
""");
            File.WriteAllText(System.IO.Path.Combine(Path, "Program.cs"), program);

            var packageLibrary = System.IO.Path.Combine(Path, "pkgs", "newtonsoft.json", "12.0.3", "lib", "net11.0");
            Directory.CreateDirectory(packageLibrary);
            var newtonsoft = EmitFixture.Emit(packageLibrary, "Newtonsoft.Json", """
namespace Newtonsoft.Json
{
    public static class JsonConvert
    {
        public static T? DeserializeObject<T>(string value) => default;
    }
}
""", "JsonConvert.cs");

            Directory.CreateDirectory(System.IO.Path.Combine(Path, "obj"));
            File.WriteAllText(System.IO.Path.Combine(Path, "obj", "project.assets.json"), $$"""
{
  "version": 3,
  "targets": {
    "net11.0": { "Newtonsoft.Json/12.0.3": { "type": "package", "compile": { "lib/net11.0/Newtonsoft.Json.dll": {} } } }
  },
  "libraries": { "Newtonsoft.Json/12.0.3": { "type": "package", "path": "newtonsoft.json/12.0.3" } },
  "packageFolders": { "{{Escape(System.IO.Path.Combine(Path, "pkgs") + System.IO.Path.DirectorySeparatorChar)}}": {} },
  "project": {
    "version": "1.0.0",
    "restore": { "projectPath": "{{Escape(System.IO.Path.Combine(Path, "aspnet-service.csproj"))}}" },
    "frameworks": { "net11.0": { "targetAlias": "net11.0" } }
  }
}
""");

            if (emitBuild)
            {
                var bin = System.IO.Path.Combine(Path, "bin", "Debug", "net11.0");
                Directory.CreateDirectory(bin);
                EmitApp(bin, program, newtonsoft);
                File.WriteAllText(System.IO.Path.Combine(bin, "aspnet-service.deps.json"), $$"""
{
  "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0", "signature": "" },
  "targets": {
    ".NETCoreApp,Version=v11.0": {
      "aspnet-service/1.0.0": { "dependencies": { "Newtonsoft.Json": "12.0.3" }, "runtime": { "aspnet-service.dll": {} } },
      "Newtonsoft.Json/12.0.3": { "runtime": { "lib/net11.0/Newtonsoft.Json.dll": {} } }
    }
  },
  "libraries": {
    "aspnet-service/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
    "Newtonsoft.Json/12.0.3": { "type": "package", "serviceable": true, "sha512": "", "path": "newtonsoft.json/12.0.3", "hashPath": "newtonsoft.json.12.0.3.nupkg.sha512" }
  }
}
""");
            }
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
            catch (UnauthorizedAccessException)
            {
            }
        }

        /// <summary>Emits the program as a console application with a portable PDB, against the emitted package and minimal hosting stubs.</summary>
        private static void EmitApp(string bin, string program, string newtonsoftDll)
        {
            var references = FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference)
                .Concat([MetadataReference.CreateFromFile(newtonsoftDll)])
                .ToList();
            var compilation = CSharpCompilation.Create("aspnet-service",
            [
                CSharpSyntaxTree.ParseText(SourceText.From(program, Encoding.UTF8), path: "Program.cs"),
                CSharpSyntaxTree.ParseText(SourceText.From(HostingStubs, Encoding.UTF8), path: "HostingStubs.g.cs"),
                // The analyzed tree gets its usings from the Web SDK's implicit set; the emitted
                // build mirrors that with global usings of its own, so Program.cs stays byte-identical.
                CSharpSyntaxTree.ParseText(SourceText.From("""
global using System;
global using System.Collections.Generic;
global using System.IO;
global using Microsoft.AspNetCore.Builder;
global using Microsoft.AspNetCore.Http;
""", Encoding.UTF8), path: "GlobalUsings.g.cs")
            ], references,
                new CSharpCompilationOptions(OutputKind.ConsoleApplication, deterministic: true));
            using (var dll = File.Create(System.IO.Path.Combine(bin, "aspnet-service.dll")))
            using (var pdb = File.Create(System.IO.Path.Combine(bin, "aspnet-service.pdb")))
            {
                var emit = compilation.Emit(dll, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
                Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
            }
        }

        /// <summary>The hosting surface the program uses, enough for the emitted build; the tree's analysis never sees it.</summary>
        private const string HostingStubs = """
namespace Microsoft.AspNetCore.Builder
{
    public sealed class ServiceCollection
    {
        public void AddAuthentication() { }
        public void AddAuthorization() { }
    }
    public sealed class WebApplicationBuilder
    {
        public ServiceCollection Services { get; } = new();
        public WebApplication Build() => new();
    }
    public sealed class WebApplication
    {
        public static WebApplicationBuilder CreateBuilder(string[] args) => new();
        public RouteHandlerBuilder MapGet(string pattern, Delegate handler) => new();
        public RouteHandlerBuilder MapPost(string pattern, Delegate handler) => new();
        public void UseAuthentication() { }
        public void UseAuthorization() { }
        public void Run() { }
    }
    public sealed class RouteHandlerBuilder
    {
        public RouteHandlerBuilder RequireAuthorization() => this;
    }
}
namespace Microsoft.AspNetCore.Http
{
    public sealed class HttpRequest
    {
        public System.IO.Stream Body { get; } = System.IO.Stream.Null;
    }
    public static class Results
    {
        public static object Ok(object? value) => value!;
    }
}
""";

        private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);
    }
}
