using System.Reflection.Metadata;
using Depscan.Assemblies;
using Depscan.CallGraphs;
using Depscan.DataFlow;
using Depscan.Infrastructure;
using Xunit;
using static Dosai.Tests.MixedModeAssemblyFixture;

namespace Dosai.Tests;

public sealed class MixedModeAssemblyTests
{
    private const string LauncherSource = """
        namespace Plain;

        public static class Launcher
        {
            public static void Run()
            {
                var command = System.Console.ReadLine();
                System.Diagnostics.Process.Start(command!);
            }
        }
        """;

    private const string MvcSource = """
        namespace Microsoft.AspNetCore.Mvc;

        public abstract class ControllerBase
        {
        }

        public sealed class HttpGetAttribute : System.Attribute
        {
            public HttpGetAttribute(string template)
            {
            }
        }

        public sealed class AutoValidateAntiforgeryTokenAttribute : System.Attribute
        {
        }
        """;

    private const string WebSource = """
        namespace Web;

        public sealed class PingController : Microsoft.AspNetCore.Mvc.ControllerBase
        {
            [Microsoft.AspNetCore.Mvc.HttpGet("ping")]
            public string Get() => "pong";
        }

        public sealed class RunController : Microsoft.AspNetCore.Mvc.ControllerBase
        {
            [Microsoft.AspNetCore.Mvc.HttpGet("run")]
            public void Get(string command) => System.Diagnostics.Process.Start(command);
        }

        public static class Filters
        {
            public static object Global() => new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute();
        }
        """;

    private const string ControllersSource = """
        namespace Microsoft.AspNetCore.Mvc
        {
            public abstract class Controller
            {
            }
        }

        namespace Shop
        {
            public sealed class HomeController : Microsoft.AspNetCore.Mvc.Controller
            {
                public string Index() => "home";
            }
        }
        """;

    private const string HostSource = """
        namespace Microsoft.AspNetCore.Routing
        {
            public interface IEndpointRouteBuilder
            {
            }
        }

        namespace Microsoft.AspNetCore.Builder
        {
            public static class ControllerEndpointRouteBuilderExtensions
            {
                public static object MapDefaultControllerRoute(this Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) => endpoints;
            }
        }

        namespace Host
        {
            public sealed class Startup : Microsoft.AspNetCore.Routing.IEndpointRouteBuilder
            {
                public static int BrokenBody() => 0x12345678;

                public static void Main()
                {
                    System.Console.WriteLine(typeof(Shop.HomeController).Name);
                    Microsoft.AspNetCore.Builder.ControllerEndpointRouteBuilderExtensions.MapDefaultControllerRoute(new Startup());
                }
            }
        }
        """;

    private const string FiltersSource = """
        namespace Web;

        public static class Filters
        {
            public static int BrokenBody() => 0x12345678;

            public static object Global() => new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute();
        }
        """;

    private const string MinimalApiSource = """
        namespace Microsoft.AspNetCore.Builder
        {
            public interface IEndpointRouteBuilder
            {
            }

            public sealed class WebApplication : IEndpointRouteBuilder
            {
            }

            public sealed class RouteHandlerBuilder
            {
            }

            public static class EndpointRouteBuilderExtensions
            {
                public static RouteHandlerBuilder MapGet(this IEndpointRouteBuilder endpoints, string pattern, System.Delegate handler) => new();
            }
        }

        namespace Api
        {
            public static class Handlers
            {
                public static string Get(string id) => id;
            }

            public static class Startup
            {
                public static int BrokenBody() => 0x12345678;

                public static void Main()
                {
                    Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions.MapGet(
                        new Microsoft.AspNetCore.Builder.WebApplication()
                        , "/handler"
                        , new System.Func<string, string>(Handlers.Get)
                    );
                }
            }
        }
        """;

    private const string ContractsSource = """
        namespace Contracts;

        public interface IContract
        {
            void Bodiless();
        }
        """;

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-mixed-" + Guid.NewGuid().ToString("N"));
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

    private static void WriteTree(string directory)
    {
        WriteMixedModeAssembly(Path.Combine(directory, "Mixed.dll"), NativeMethod("Jump"));
        EmitFixture.Emit(directory, "Plain", LauncherSource, "Launcher.cs");
    }

    [Fact]
    public void CallGraph_AnIlMethodAfterANativeMethodBody_KeepsItsCall()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(
            Path.Combine(fixture.Path, "Mixed.dll")
            , NativeMethod("Jump")
            , IlMethod("Caller", calls: "Callee")
            , IlMethod("Callee")
        );

        var (_, graph) = AssemblyCallGraphAnalyzer.Analyze(fixture.Path, [], new List<string>());

        Assert.Contains(
            ("<Module>.Caller()", "<Module>.Callee()")
            , graph.Edges.Select(edge => (edge.SourceId, edge.TargetId))
        );
    }

    [Fact]
    public void CallGraph_AnIlMethodAfterAnInvalidIlBody_KeepsItsCall()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(
            Path.Combine(fixture.Path, "Broken.dll")
            , IlMethodWithInvalidBody("Broken")
            , IlMethod("Caller", calls: "Callee")
            , IlMethod("Callee")
        );

        var (_, graph) = AssemblyCallGraphAnalyzer.Analyze(fixture.Path, [], new List<string>());

        Assert.Contains(
            ("<Module>.Caller()", "<Module>.Callee()")
            , graph.Edges.Select(edge => (edge.SourceId, edge.TargetId))
        );
    }

    [Fact]
    public void CallGraph_AnInvalidIlBody_IsReportedOnceWithItsAssemblyAndMethod()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(
            Path.Combine(fixture.Path, "Mixed.dll")
            , IlMethodWithInvalidBody("BrokenBody")
            , IlMethod("Caller", calls: "Callee")
            , IlMethod("Callee")
        );
        var diagnostics = new List<string>();

        AssemblyCallGraphAnalyzer.Analyze(fixture.Path, [], diagnostics);

        var report = Assert.Single(diagnostics, diagnostic => diagnostic.Contains("BrokenBody", StringComparison.Ordinal));
        Assert.Contains("Mixed.dll", report, StringComparison.Ordinal);
    }

    [Fact]
    public void CallGraph_AnIlMethodAfterAnUnresolvableToken_KeepsItsCall()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(
            Path.Combine(fixture.Path, "Mixed.dll")
            , IlMethodCallingAMissingMember("BrokenBody")
            , IlMethod("Caller", calls: "Callee")
            , IlMethod("Callee")
        );

        var (_, graph) = AssemblyCallGraphAnalyzer.Analyze(fixture.Path, [], new List<string>());

        Assert.Contains(
            ("<Module>.Caller()", "<Module>.Callee()")
            , graph.Edges.Select(edge => (edge.SourceId, edge.TargetId))
        );
    }

    [Fact]
    public void CallGraph_AnUnresolvableToken_IsReportedOnceWithItsAssemblyAndMethod()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(
            Path.Combine(fixture.Path, "Mixed.dll")
            , IlMethodCallingAMissingMember("BrokenBody")
            , IlMethod("Caller", calls: "Callee")
            , IlMethod("Callee")
        );
        var diagnostics = new List<string>();

        AssemblyCallGraphAnalyzer.Analyze(fixture.Path, [], diagnostics);

        var report = Assert.Single(diagnostics, diagnostic => diagnostic.Contains("BrokenBody", StringComparison.Ordinal));
        Assert.Contains("Mixed.dll", report, StringComparison.Ordinal);
    }

    [Fact]
    public void CallGraph_AnInvalidIlBodyWithAnUnreadableName_KeepsTheCallAfterItAndReportsItsToken()
    {
        using var fixture = new TempDir();
        var mixed = Path.Combine(fixture.Path, "Mixed.dll");
        WriteMixedModeAssembly(
            mixed
            , IlMethodWithInvalidBody("BrokenBody")
            , IlMethod("Caller", calls: "Callee")
            , IlMethod("Callee")
        );
        BreakMethodName(mixed, typeName: "<Module>", methodName: "BrokenBody");
        var diagnostics = new List<string>();

        var (_, graph) = AssemblyCallGraphAnalyzer.Analyze(fixture.Path, [], diagnostics);

        Assert.Contains(
            ("<Module>.Caller()", "<Module>.Callee()")
            , graph.Edges.Select(edge => (edge.SourceId, edge.TargetId))
        );
        var report = Assert.Single(diagnostics, diagnostic => diagnostic.Contains("0x06000001", StringComparison.Ordinal));
        Assert.Contains("Mixed.dll", report, StringComparison.Ordinal);
    }

    [Fact]
    public void CallGraph_ANativeMethodBody_GetsNoNode()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(
            Path.Combine(fixture.Path, "Mixed.dll")
            , NativeMethod("Jump")
            , IlMethod("Caller", calls: "Callee")
            , IlMethod("Callee")
        );

        var (_, graph) = AssemblyCallGraphAnalyzer.Analyze(fixture.Path, [], new List<string>());

        var nodeIds = graph.Nodes.Select(node => node.Id).ToList();
        Assert.DoesNotContain("<Module>.Jump()", nodeIds);
        Assert.Contains("<Module>.Caller()", nodeIds);
    }

    [Fact]
    public void CallGraph_ANativeBodyThatReadsAsIl_GivesNoCall()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(
            Path.Combine(fixture.Path, "Mixed.dll")
            , NativeMethodReadableAsIl("Jump", calls: "Callee")
            , IlMethod("Callee")
        );

        var (_, graph) = AssemblyCallGraphAnalyzer.Analyze(fixture.Path, [], new List<string>());

        Assert.DoesNotContain("<Module>.Jump()", graph.Edges.Select(edge => edge.SourceId));
    }

    [Fact]
    public void CallGraph_MethodsWithoutAnIlBody_AreNotReported()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(
            Path.Combine(fixture.Path, "Mixed.dll")
            , NativeMethod("NativeBody")
            , IlMethod("Caller", calls: "Callee")
            , IlMethod("Callee")
        );
        EmitFixture.Emit(fixture.Path, "Contracts", ContractsSource, "Contracts.cs");
        var diagnostics = new List<string>();

        var (_, graph) = AssemblyCallGraphAnalyzer.Analyze(fixture.Path, [], diagnostics);

        Assert.Contains(
            ("<Module>.Caller()", "<Module>.Callee()")
            , graph.Edges.Select(edge => (edge.SourceId, edge.TargetId))
        );
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Contains("NativeBody", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Contains("Bodiless", StringComparison.Ordinal));
    }

    [Fact]
    public void Endpoints_MethodsWithoutAnIlBody_AreNotReported()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(Path.Combine(fixture.Path, "Mixed.dll"), NativeMethod("NativeBody"));
        EmitFixture.Emit(fixture.Path, "Contracts", ContractsSource, "Contracts.cs");
        EmitFixture.Emit(fixture.Path, "Api", MinimalApiSource, "Api.cs");
        var diagnostics = new List<string>();

        var result = AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, diagnostics);

        Assert.Contains("/handler", result.Endpoints.Select(endpoint => endpoint.Route));
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Contains("NativeBody", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Contains("Bodiless", StringComparison.Ordinal));
    }

    [Fact]
    public void Endpoints_AnAssemblyWithAnInvalidIlBody_KeepsTheEndpointsOfTheAssembliesAfterIt()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(Path.Combine(fixture.Path, "Broken.dll"), IlMethodWithInvalidBody("Broken"));
        var mvc = EmitFixture.Emit(fixture.Path, "Mvc", MvcSource, "Mvc.cs");
        EmitFixture.Emit(fixture.Path, "Web", WebSource, "Web.cs", mvc);

        var result = AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, new List<string>());

        Assert.True(result.GlobalAntiforgery);
        Assert.Contains("PingController", result.Endpoints.Select(endpoint => endpoint.ClassName));
    }

    [Fact]
    public void Endpoints_AnInvalidIlBodyInTheAssemblyThatMapsTheConventionalRoute_KeepsTheRouteOfTheControllerItLoads()
    {
        using var fixture = new TempDir();
        var controllers = EmitFixture.Emit(fixture.Path, "Controllers", ControllersSource, "Controllers.cs");
        var host = EmitFixture.EmitHost(fixture.Path, "Host", HostSource, "Host.cs", controllers);
        BreakMethodBodyHeader(host, typeName: "Startup", methodName: "BrokenBody");

        var result = AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, new List<string>());

        Assert.Contains("/Home/Index/{id}", result.Endpoints.Select(endpoint => endpoint.Path));
    }

    [Fact]
    public void Endpoints_AnInvalidIlBodyBeforeTheAntiforgeryRegistration_KeepsGlobalAntiforgery()
    {
        using var fixture = new TempDir();
        var mvc = EmitFixture.Emit(fixture.Path, "Mvc", MvcSource, "Mvc.cs");
        var web = EmitFixture.Emit(fixture.Path, "Web", FiltersSource, "Web.cs", mvc);
        BreakMethodBodyHeader(web, typeName: "Filters", methodName: "BrokenBody");

        var result = AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, new List<string>());

        Assert.True(result.GlobalAntiforgery);
    }

    [Fact]
    public void Endpoints_AnInvalidIlBodyBeforeAMapCall_KeepsTheMinimalApiEndpoint()
    {
        using var fixture = new TempDir();
        var api = EmitFixture.Emit(fixture.Path, "Api", MinimalApiSource, "Api.cs");
        BreakMethodBodyHeader(api, typeName: "Startup", methodName: "BrokenBody");

        var result = AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, new List<string>());

        Assert.Contains("/handler", result.Endpoints.Select(endpoint => endpoint.Route));
    }

    [Fact]
    public void Endpoints_AnInvalidIlBody_IsReportedOnceWithItsAssemblyAndMethod()
    {
        using var fixture = new TempDir();
        var api = EmitFixture.Emit(fixture.Path, "Api", MinimalApiSource, "Api.cs");
        BreakMethodBodyHeader(api, typeName: "Startup", methodName: "BrokenBody");
        var diagnostics = new List<string>();

        AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, diagnostics);

        var report = Assert.Single(diagnostics, diagnostic => diagnostic.Contains("BrokenBody", StringComparison.Ordinal));
        Assert.Contains("Api.dll", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Endpoints_AnUnresolvableTokenInTheAssemblyThatMapsTheConventionalRoute_KeepsTheRouteOfTheControllerItLoads()
    {
        using var fixture = new TempDir();
        var controllers = EmitFixture.Emit(fixture.Path, "Controllers", ControllersSource, "Controllers.cs");
        var host = EmitFixture.EmitHost(fixture.Path, "Host", HostSource, "Host.cs", controllers);
        PointFirstInstructionAtMissingMetadata(host, typeName: "Startup", methodName: "BrokenBody", ILOpCode.Ldstr);

        var result = AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, new List<string>());

        Assert.Contains("/Home/Index/{id}", result.Endpoints.Select(endpoint => endpoint.Path));
    }

    [Fact]
    public void Endpoints_AnUnresolvableTokenBeforeTheAntiforgeryRegistration_KeepsGlobalAntiforgery()
    {
        using var fixture = new TempDir();
        var mvc = EmitFixture.Emit(fixture.Path, "Mvc", MvcSource, "Mvc.cs");
        var web = EmitFixture.Emit(fixture.Path, "Web", FiltersSource, "Web.cs", mvc);
        PointFirstInstructionAtMissingMetadata(web, typeName: "Filters", methodName: "BrokenBody", ILOpCode.Newobj);

        var result = AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, new List<string>());

        Assert.True(result.GlobalAntiforgery);
    }

    [Fact]
    public void Endpoints_AnUnresolvableTokenBeforeAMapCall_KeepsTheMinimalApiEndpoint()
    {
        using var fixture = new TempDir();
        var api = EmitFixture.Emit(fixture.Path, "Api", MinimalApiSource, "Api.cs");
        PointFirstInstructionAtMissingMetadata(api, typeName: "Startup", methodName: "BrokenBody", ILOpCode.Ldstr);

        var result = AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, new List<string>());

        Assert.Contains("/handler", result.Endpoints.Select(endpoint => endpoint.Route));
    }

    [Fact]
    public void Endpoints_AnUnresolvableToken_IsReportedOnceWithItsAssemblyAndMethod()
    {
        using var fixture = new TempDir();
        var api = EmitFixture.Emit(fixture.Path, "Api", MinimalApiSource, "Api.cs");
        PointFirstInstructionAtMissingMetadata(api, typeName: "Startup", methodName: "BrokenBody", ILOpCode.Ldstr);
        var diagnostics = new List<string>();

        AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, diagnostics);

        var report = Assert.Single(diagnostics, diagnostic => diagnostic.Contains("BrokenBody", StringComparison.Ordinal));
        Assert.Contains("Api.dll", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Endpoints_AnInvalidIlBodyWithAnUnreadableName_IsReportedByItsToken()
    {
        using var fixture = new TempDir();
        var api = EmitFixture.Emit(fixture.Path, "Api", MinimalApiSource, "Api.cs");
        BreakMethodBodyHeader(api, typeName: "Startup", methodName: "BrokenBody");
        BreakMethodName(api, typeName: "Startup", methodName: "BrokenBody");
        var diagnostics = new List<string>();

        var result = AssemblyEndpointAnalyzer.Analyze(fixture.Path, null, diagnostics);

        Assert.Contains("/handler", result.Endpoints.Select(endpoint => endpoint.Route));
        var report = Assert.Single(diagnostics, diagnostic => diagnostic.Contains("0x06", StringComparison.Ordinal));
        Assert.Contains("Api.dll", report, StringComparison.Ordinal);
    }

    [Fact]
    public void DataFlows_AnAssemblyWithAnInvalidIlBody_KeepsTheRoutesOfTheOtherAssemblies()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(Path.Combine(fixture.Path, "Broken.dll"), IlMethodWithInvalidBody("Broken"));
        var mvc = EmitFixture.Emit(fixture.Path, "Mvc", MvcSource, "Mvc.cs");
        EmitFixture.Emit(fixture.Path, "Web", WebSource, "Web.cs", mvc);

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        Assert.Contains(
            "/run"
            , result.Nodes.Where(node => node.IsSource).Select(node => node.Properties.GetValueOrDefault("route"))
        );
    }

    [Fact]
    public void Methods_AnAssemblyWithAnInvalidIlBody_KeepsTheOtherAssemblyInTheReport()
    {
        using var fixture = new TempDir();
        WriteMixedModeAssembly(Path.Combine(fixture.Path, "Broken.dll"), IlMethodWithInvalidBody("Broken"));
        EmitFixture.Emit(fixture.Path, "Plain", LauncherSource, "Launcher.cs");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Contains("Plain.Launcher.Run():System.Void", slice.Methods!.Select(method => method.AssemblySignature));
    }

    [Fact]
    public void Methods_AnAssemblyWithANativeMethodBody_KeepsTheOtherAssemblyInTheReport()
    {
        using var fixture = new TempDir();
        WriteTree(fixture.Path);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Contains("Plain.Launcher.Run():System.Void", slice.Methods!.Select(method => method.AssemblySignature));
    }

    [Fact]
    public void DataFlows_AnAssemblyWithANativeMethodBody_KeepsTheOtherAssemblysSink()
    {
        using var fixture = new TempDir();
        WriteTree(fixture.Path);

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        Assert.Contains("System.Diagnostics.Process.Start(string):System.Diagnostics.Process", result.Nodes.Where(node => node.IsSink).Select(node => node.Symbol));
    }
}
