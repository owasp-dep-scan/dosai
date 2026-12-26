using System.Text.Json;
using System.Text.Json.Serialization;
using Depscan.Frameworks;
using Depscan.Model;
using Depscan.Tests;
using Dosai.Tests.Roadmap;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     The MVC endpoint review after the model-ASP.NET rewrite (#169): verbless operation ids
///     keep their bare name, an empty class route still routes, overloaded conventional actions
///     keep one id, MapAreaControllerRoute is collected, IL action slots tell same-arity
///     overloads apart, route attributes follow the override chain's root, the parts of a
///     partial controller merge their raw URLs, and conventional paths drop constraint markers
///     like the attribute paths do. Ground truth is the ASP.NET model and the 5.0 output.
/// </summary>
public sealed class MvcReviewTests
{
    private static readonly string Stubs = """
using Microsoft.AspNetCore.Mvc;

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public class Controller : ControllerBase { }
    public class ControllerAttribute : System.Attribute { }
    public class NonControllerAttribute : System.Attribute { }
    public class RouteAttribute : System.Attribute { public RouteAttribute(string template) { Template = template; } public string Template { get; } }
    public class HttpGetAttribute : System.Attribute { public HttpGetAttribute() { } public HttpGetAttribute(string template) { Template = template; } public string? Template { get; } }
    public class HttpPostAttribute : System.Attribute { public HttpPostAttribute() { } public HttpPostAttribute(string template) { Template = template; } public string? Template { get; } }
    public class AcceptVerbsAttribute : System.Attribute { public AcceptVerbsAttribute(params string[] verbs) { } public string? Route { get; set; } }
    public class NonActionAttribute : System.Attribute { }
    public class ActionNameAttribute : System.Attribute { public ActionNameAttribute(string name) { } }
    public class AreaAttribute : System.Attribute { public AreaAttribute(string name) { } }
    public class AuthorizeAttribute : System.Attribute { }
    public class AllowAnonymousAttribute : System.Attribute { }
}
""";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-test-" + Guid.NewGuid().ToString("N"));

        public TempDir()
        {
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch (IOException) { }
        }
    }

    private static MethodsSlice Scan(string controllers, string program)
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "Controllers.cs"), Stubs + controllers);
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "Program.cs"), program);
        return JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
    }

    private static List<ApiEndpoint> MvcEndpoints(MethodsSlice slice) =>
        (slice.ApiEndpoints ?? []).Where(endpoint => endpoint.Framework == "aspnetcore-mvc").ToList();

    private static List<ApiEndpoint> ScanIl(string source)
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, source, assemblyName: "App");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), JsonOptions)!;
        return (slice.ApiEndpoints ?? []).Where(endpoint => endpoint.Framework == "assembly-il").ToList();
    }

    // R4: a verbless operation (a hub method, a hosted worker, a gRPC action, a queue
    // consumer) is named by its operation name alone. Only a verb of ANY takes the path.
    [Fact]
    public void OperationIds_VerblessOperations_KeepTheBareName()
    {
        Assert.Equal("op:svc:x#Send", FrameworkIds.Operation("svc:x", null, null, "Send"));
        Assert.Equal("op:svc:x#Send", FrameworkIds.Operation("svc:x", null, "/p", "Send"));
        Assert.Equal("op:svc:x#Send", FrameworkIds.Operation("svc:x", "", null, "Send"));
        Assert.Equal("op:svc:x#Send:/p", FrameworkIds.Operation("svc:x", "ANY", "/p", "Send"));
        Assert.Equal("op:svc:x#Send:Send", FrameworkIds.Operation("svc:x", "ANY", null, "Send"));
        Assert.Equal("op:svc:x#GET:/p", FrameworkIds.Operation("svc:x", "GET", "/p", "Send"));
    }

    [Fact]
    public void SignalRHub_OperationId_IsBareName()
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "Chat.cs"), """
public class Hub { }

public class ChatHub : Hub
{
    public void Broadcast(string message) { }
}
""");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        var service = Assert.Single(slice.Services ?? [], s => s.Framework == "signalr" && s.Name == "ChatHub");
        var operation = Assert.Single(service.Operations);
        Assert.Equal("op:svc:signalr:_/ChatHub#Broadcast", operation.Id);
    }

    [Fact]
    public void BackgroundService_OperationId_IsBareName()
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "Worker.cs"), """
public interface IHostedService { }
public abstract class BackgroundService : IHostedService { }

public static class ServiceCollectionExtensions
{
    public static void AddHostedService<T>() where T : IHostedService { }
}

public class Program
{
    public static void Main()
    {
        ServiceCollectionExtensions.AddHostedService<CleanupWorker>();
    }
}

public class CleanupWorker : BackgroundService
{
    protected override async System.Threading.Tasks.Task ExecuteAsync(System.Threading.CancellationToken stoppingToken) { }
}
""");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        var service = Assert.Single(slice.Services ?? [], s => s.Framework == "background-jobs" && s.Name == "CleanupWorker");
        Assert.Contains(service.Operations, operation => operation.Id == "op:svc:background-jobs:_/CleanupWorker#ExecuteAsync");
    }

    [Fact]
    public void GrpcOperation_OperationId_IsBareName()
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "greet.proto"), """
syntax = "proto3";
package greet;
service Greeter { rpc SayHello (HelloRequest) returns (HelloReply); }
message HelloRequest { string name = 1; }
message HelloReply { string message = 1; }
""");
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "GreeterService.cs"), """
namespace Services;

public class GreeterService : Greeter.GreeterBase
{
    public override System.Threading.Tasks.Task<HelloReply> SayHello(HelloRequest request, ServerCallContext context) => null;
}
public class HelloRequest { public string Name { get; set; } = ""; }
public class HelloReply { public string Message { get; set; } = ""; }
public class ServerCallContext { }
""");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        var service = Assert.Single(slice.Services ?? [], s => s.Framework == "grpc");
        var operation = Assert.Single(service.Operations);
        Assert.Equal("op:svc:grpc:Services/GreeterService#SayHello", operation.Id);
    }

    [Fact]
    public void MessagingConsumer_OperationId_IsBareName()
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "Consumer.cs"), """
namespace MassTransit
{
    public interface IConsumer<T> where T : class { }
}

public class SubmitOrderConsumer : MassTransit.IConsumer<SubmitOrder>
{
    public void Consume(SubmitOrder message) { }
}

public class SubmitOrder { }
""");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        var service = Assert.Single(slice.Services ?? [], s => s.Framework == "messaging" && s.Direction == "inbound");
        var operation = Assert.Single(service.Operations);
        Assert.Equal("op:svc:messaging:_/SubmitOrderConsumer#Consume", operation.Id);
    }

    // C1: an empty class route is a route to the root, not no route.
    [Fact]
    public void EmptyClassRoute_KeepsTheControllerRouted()
    {
        var slice = Scan("""
[Route("")]
public class HomeController : Controller
{
    public Microsoft.AspNetCore.Mvc.IActionResult Index() => null!;
}
""", """
public static class Program
{
    public static void Map(dynamic app)
    {
        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
    }
}
""");

        var endpoint = Assert.Single(MvcEndpoints(slice));
        Assert.Equal("HomeController", endpoint.ClassName);
        Assert.Equal("/", endpoint.Path);
        Assert.Equal("ANY", endpoint.HttpMethod);
        Assert.Equal("Attribute", endpoint.RoutingKind);
        Assert.Equal("op:svc:aspnetcore-mvc:<global namespace>/Home#Index:/", endpoint.OperationId);
    }

    // C2: overloaded conventional actions expand to one path, and ASP.NET maps one endpoint
    // per overload, so each keeps its row and its entry point; every id in the output stays
    // unique.
    [Fact]
    public void ConventionalOverloads_KeepOneRowPerMethodWithUniqueIds()
    {
        var slice = Scan("""
public class OverloadController : Controller
{
    public string List() => "all";

    public string List(int page) => "page";
}
""", """
public static class Program
{
    public static void Map(dynamic app)
    {
        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
    }
}
""");

        var endpoints = MvcEndpoints(slice);
        Assert.Equal(2, endpoints.Count(endpoint => endpoint.MethodName == "List"));
        var operationIds = endpoints.Select(endpoint => endpoint.OperationId!).ToList();
        Assert.Equal(2, operationIds.Distinct(StringComparer.Ordinal).Count());
        var entryPoints = (slice.EntryPoints ?? []).Where(entryPoint => entryPoint.Kind == "HttpController").ToList();
        Assert.Equal(entryPoints.Count, entryPoints.Select(entryPoint => entryPoint.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(2, entryPoints.Select(entryPoint => entryPoint.MethodId).Distinct(StringComparer.Ordinal).Count());
    }

    // C3: MapAreaControllerRoute(name, areaName, pattern[, defaults]) is collected, and the
    // area name is a default that also constrains the match.
    [Fact]
    public void MapAreaControllerRoute_IsCollectedAndConstrainsTheArea()
    {
        var slice = Scan("""
[Microsoft.AspNetCore.Mvc.Area("Admin")]
public class PanelController : Controller
{
    public string Index() => "panel";
}

public class HomeController : Controller
{
    public string Index() => "home";
}
""", """
public static class Program
{
    public static void Map(dynamic app)
    {
        app.MapAreaControllerRoute("admin", "Admin", "Admin/{controller=Panel}/{action=Index}/{id?}");
        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
    }
}
""");

        var endpoints = MvcEndpoints(slice);
        var panel = Assert.Single(endpoints, endpoint => endpoint.ClassName == "PanelController");
        Assert.Equal("/Admin/Panel/Index/{id}", panel.Path);
        Assert.Equal("Conventional", panel.RoutingKind);
        var home = Assert.Single(endpoints, endpoint => endpoint.ClassName == "HomeController");
        Assert.Equal("/Home/Index/{id}", home.Path);
    }

    // C4: IL action slots key on the decoded signature, so same-arity overloads keep their
    // own routes and an override follows its own base member.
    [Fact]
    public void AssemblyOnly_SameArityOverloads_KeepDistinctRoutes()
    {
        var endpoints = ScanIl("""
using System;
using Microsoft.AspNetCore.Mvc;

[Route("api/[controller]")]
public class ItemsController : ControllerBase
{
    [HttpGet("byid/{id}")] public virtual string Get(int id) => "";
    [HttpGet("byname/{name}")] public virtual string Get(string name) => "";
}

[Route("api/[controller]")]
public class BaseThingsController : ControllerBase
{
    [HttpGet("s/{s}")] public virtual string Find(string s) => "";
    [HttpGet("i/{i}")] public virtual string Find(int i) => "";
}

public class ThingsController : BaseThingsController
{
    public override string Find(int i) => "";
}

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public sealed class RouteAttribute : Attribute { public RouteAttribute(string template) { } }
    public sealed class HttpGetAttribute : Attribute { public HttpGetAttribute() { } public HttpGetAttribute(string template) { } }
}
""");

        Assert.Equal(6, endpoints.Count);
        Assert.Single(endpoints, endpoint => endpoint.Path == "/api/Items/byid/{id}" && endpoint.DeclaringType == "ItemsController");
        Assert.Single(endpoints, endpoint => endpoint.Path == "/api/Items/byname/{name}" && endpoint.DeclaringType == "ItemsController");
        Assert.Single(endpoints, endpoint => endpoint.Path == "/api/BaseThings/s/{s}" && endpoint.DeclaringType == "BaseThingsController");
        Assert.Single(endpoints, endpoint => endpoint.Path == "/api/BaseThings/i/{i}" && endpoint.DeclaringType == "BaseThingsController");
        // The override carries the route of the base member it overrides, not the route of the
        // same-arity overload beside it.
        Assert.Single(endpoints, endpoint => endpoint.Path == "/api/Things/i/{i}" && endpoint.DeclaringType == "ThingsController");
        Assert.Single(endpoints, endpoint => endpoint.Path == "/api/Things/s/{s}" && endpoint.DeclaringType == "BaseThingsController");
    }

    // C5: ASP.NET reads route attributes from the action itself or from the root of its
    // override chain (GetBaseDefinition), never from a middle override.
    [Fact]
    public void OverrideWithoutAttributes_TakesTheRootDeclarationsRoute()
    {
        var slice = Scan("""
public abstract class RootController : ControllerBase
{
    [HttpGet("root")]
    public virtual string Find(string q) => "root";
}

public abstract class MiddleController : RootController
{
    [HttpGet("middle")]
    public override string Find(string q) => "middle";
}

public class LeafController : MiddleController
{
    public override string Find(string q) => "leaf";
}
""", """
public static class Program
{
    public static void Map(dynamic app)
    {
    }
}
""");

        var endpoint = Assert.Single(MvcEndpoints(slice));
        Assert.Equal("LeafController", endpoint.ClassName);
        Assert.Equal("/root", endpoint.Path);
    }

    [Fact]
    public void AssemblyOnly_OverrideWithoutAttributes_TakesTheRootDeclarationsRoute()
    {
        var endpoints = ScanIl("""
using System;
using Microsoft.AspNetCore.Mvc;

public abstract class RootController : ControllerBase
{
    [HttpGet("root")]
    public virtual string Find(string q) => "root";
}

public abstract class MiddleController : RootController
{
    [HttpGet("middle")]
    public override string Find(string q) => "middle";
}

public class LeafController : MiddleController
{
    public override string Find(string q) => "leaf";
}

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public sealed class HttpGetAttribute : Attribute { public HttpGetAttribute() { } public HttpGetAttribute(string template) { } }
}
""");

        var endpoint = Assert.Single(endpoints);
        Assert.Equal("LeafController", endpoint.DeclaringType);
        Assert.Equal("/root", endpoint.Path);
    }

    // C6: the parts of one partial controller merge their raw URLs in tree order.
    [Fact]
    public void PartialController_MergesRawUrlsOfAllParts()
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "Controllers.cs"), Stubs + """
// webhook target: https://hooks.example.com/alpha
[Route("parts")]
public partial class PartsController : ControllerBase
{
    [HttpGet]
    public string A() => "a";
}
""");
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "Parts2.cs"), """
// webhook target: https://hooks.example.com/beta
public partial class PartsController
{
}
""");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        var endpoint = Assert.Single(MvcEndpoints(slice));
        Assert.Multiple(
            () => Assert.Contains("https://hooks.example.com/alpha", endpoint.RawUrls),
            () => Assert.Contains("https://hooks.example.com/beta", endpoint.RawUrls));
    }

    // R-a: conventional paths drop constraint markers the way attribute paths do, one form
    // for both sides.
    [Fact]
    public void ConventionalPaths_DropConstraintMarkers()
    {
        var slice = Scan("""
public class ProductsController : Controller
{
    public string Paged(int page) => "paged";

    public string Detail(int id) => "detail";
}
""", """
public static class Program
{
    public static void Map(dynamic app)
    {
        app.MapControllerRoute("main", "{controller}/{action}/{id:int?}");
        app.MapControllerRoute("detail", "detail/{controller}/{id:int}", new { action = "Detail" });
    }
}
""");

        var endpoints = MvcEndpoints(slice);
        var paged = Assert.Single(endpoints, endpoint => endpoint.MethodName == "Paged");
        Assert.Equal("/Products/Paged/{id}", paged.Path);
        // The parameter metadata keeps the constraint; only the path drops the markers.
        Assert.Contains(paged.RouteParameters, parameter => parameter.Name == "id" && parameter.Constraints.Contains("int") && parameter.Optional);
        var detail = endpoints.Where(endpoint => endpoint.MethodName == "Detail").ToList();
        Assert.Equal(2, detail.Count);
        Assert.Equal(["/Products/Detail/{id}", "/detail/Products/{id}"], detail.Select(endpoint => endpoint.Path).Order(StringComparer.Ordinal).ToList());
        Assert.All(detail, endpoint => Assert.Contains(endpoint.RouteParameters, parameter => parameter.Name == "id" && parameter.Constraints.Contains("int")));
    }

    [Fact]
    public void AttributePaths_DropConstraintMarkers()
    {
        var slice = Scan("""
[Route("api")]
public class UsersController : ControllerBase
{
    [HttpGet("user/{userid:int}")]
    public string Get(int userid) => "user";
}
""", """
public static class Program
{
    public static void Map(dynamic app)
    {
    }
}
""");

        var endpoint = Assert.Single(MvcEndpoints(slice));
        Assert.Equal("/api/user/{userid}", endpoint.Path);
        Assert.Contains(endpoint.RouteParameters, parameter => parameter.Name == "userid" && parameter.Constraints.Contains("int"));
    }

    [Fact]
    public void AssemblyOnly_ConventionalPaths_DropConstraintMarkers()
    {
        var endpoints = ScanIl("""
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;

public static class Program
{
    public static void Main()
    {
        var app = new WebApplication();
        app.MapControllerRoute("required", "p2/{controller=Alpha}/{action=One}/{id:int}");
    }
}

public class AlphaController : Controller
{
    public string One() => "one";
}

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public abstract class Controller : ControllerBase { }
}

namespace Microsoft.AspNetCore.Builder
{
    public interface IEndpointRouteBuilder { }
    public sealed class WebApplication : IEndpointRouteBuilder { }
    public static class ControllerEndpointRouteBuilderExtensions
    {
        public static object MapControllerRoute(this IEndpointRouteBuilder endpoints, string name, string pattern) => new();
    }
}
""");

        var endpoint = Assert.Single(endpoints, endpoint => endpoint.RoutingKind == "Conventional");
        Assert.Equal("AlphaController", endpoint.ClassName);
        Assert.Equal("/p2/Alpha/One/{id}", endpoint.Path);
    }

    // The second review of #169. The fixture is the review's `rv` fixture, built against
    // ASP.NET Core 11.0.0; the expected rows are the endpoints its RouteEndpoint list holds.
    // One source text is scanned twice, as source and as a compiled assembly, and both passes
    // must give the rows ASP.NET maps.
    private const string ParityStubs = """
namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public abstract class Controller : ControllerBase { }
    public sealed class RouteAttribute : System.Attribute { public RouteAttribute(string template) { } }
    public sealed class HttpGetAttribute : System.Attribute { public HttpGetAttribute() { } public HttpGetAttribute(string template) { } }
    public sealed class HttpPostAttribute : System.Attribute { public HttpPostAttribute() { } public HttpPostAttribute(string template) { } }
    public sealed class NonActionAttribute : System.Attribute { }
    public sealed class AreaAttribute : System.Attribute { public AreaAttribute(string name) { } }
}

namespace Microsoft.AspNetCore.Builder
{
    public interface IEndpointRouteBuilder { }
    public sealed class WebApplication : IEndpointRouteBuilder { }
    public static class ControllerEndpointRouteBuilderExtensions
    {
        public static object MapControllerRoute(this IEndpointRouteBuilder endpoints, string name, string pattern, object? defaults = null) => new();
        public static object MapAreaControllerRoute(this IEndpointRouteBuilder endpoints, string name, string areaName, string pattern, object? defaults = null) => new();
    }
}

""";

    private const string ReviewFixture = """
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;

namespace Rv.Reports { [Area("Reports")] public class HomeController : Controller { public string Index() => ""; } }
namespace Rv.Other { [Area("Other")] public class StatsController : Controller { public string Index() => ""; } }
namespace Rv
{
    [Route("api/[controller]")]
    public class GenBase<T> : ControllerBase { [HttpGet("g/{v}")] public virtual string Find(T v) => ""; [HttpGet("s/{s}")] public virtual string Find(string s) => ""; }
    public class GenController : GenBase<int> { public override string Find(int v) => ""; }
    [Route("api/[controller]")]
    public class GenOne<T> : ControllerBase { [HttpGet("one/{v}")] public virtual string Find(T v) => ""; }
    public class Gen1Controller : GenOne<int> { public override string Find(int v) => ""; }
    [Route("api/[controller]")]
    public class RootBase : ControllerBase { [HttpGet("root")] public virtual string Run() => ""; }
    public class MidBase : RootBase { }
    public class SkipController : MidBase { public override string Run() => ""; }
    [Route("api/[controller]")]
    public class Root2 : ControllerBase { [HttpGet("root2")] public virtual string Go() => ""; }
    public class Mid2 : Root2 { [HttpGet("mid")] public override string Go() => ""; }
    public class Leaf2Controller : Mid2 { public override string Go() => ""; }
    public class A { public class Dto { } }
    public class B { public class Dto { } }
    [Route("api/[controller]")]
    public class NestController : ControllerBase { [HttpPost("a")] public virtual string Put(A.Dto d) => ""; [HttpPost("b")] public virtual string Put(B.Dto d) => ""; }
    [Route("api/[controller]")]
    public class NaBase : ControllerBase { [HttpGet("na")] public virtual string Hide() => ""; }
    public class NaController : NaBase { [NonAction] public override string Hide() => ""; }
    [Route("api/[controller]")]
    public class DupController : ControllerBase { [HttpGet("x")] public string X(int a) => ""; [HttpGet("x")] public string X(string b) => ""; }
    [Route("api/[controller]")]
    public class RefController : ControllerBase { [HttpGet("r")] public virtual string M(in int a) => ""; [HttpGet("q")] public virtual string M(ref long a) => ""; }
    public class Ref2Controller : RefController { public override string M(in int a) => ""; }
    public class ShopController : Controller { public string List() => ""; public string List(int page) => ""; }
    public static class Startup
    {
        public static void M(WebApplication app)
        {
            app.MapAreaControllerRoute("rep", "reports", "r/{controller=Home}/{action=Index}/{id:int?}", new { foo = "bar" });
            app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
        }
    }
}
""";

    // What ASP.NET Core 11.0.0 maps for the fixture: verb, path, controller, the type that
    // declares the running method, and the method's parameter count.
    private static readonly string[] ReviewFixtureGroundTruth =
    [
        "ANY /r/Home/Index/{id} HomeController HomeController.Index/0",
        "ANY /Shop/List/{id} ShopController ShopController.List/0",
        "ANY /Shop/List/{id} ShopController ShopController.List/1",
        "GET /api/Dup/x DupController DupController.X/1",
        "GET /api/Dup/x DupController DupController.X/1",
        "GET /api/Gen/g/{v} GenController GenController.Find/1",
        "GET /api/Gen/s/{s} GenController GenBase`1.Find/1",
        "GET /api/Gen1/one/{v} Gen1Controller Gen1Controller.Find/1",
        "GET /api/Leaf2/root2 Leaf2Controller Leaf2Controller.Go/0",
        "GET /api/Mid2/mid Mid2 Mid2.Go/0",
        "GET /api/MidBase/root MidBase RootBase.Run/0",
        "GET /api/NaBase/na NaBase NaBase.Hide/0",
        "GET /api/Ref/q RefController RefController.M/1",
        "GET /api/Ref/r RefController RefController.M/1",
        "GET /api/Ref2/q Ref2Controller RefController.M/1",
        "GET /api/Ref2/r Ref2Controller Ref2Controller.M/1",
        "GET /api/Root2/root2 Root2 Root2.Go/0",
        "GET /api/RootBase/root RootBase RootBase.Run/0",
        "GET /api/Skip/root SkipController SkipController.Run/0",
        "POST /api/Nest/a NestController NestController.Put/1",
        "POST /api/Nest/b NestController NestController.Put/1"
    ];

    private static (MethodsSlice Slice, List<ApiEndpoint> Endpoints) ScanSourceText(string source)
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "App.cs"), source);
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        return (slice, MvcEndpoints(slice));
    }

    private static (MethodsSlice Slice, List<ApiEndpoint> Endpoints) ScanAssemblyText(string source)
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, source, assemblyName: "App");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), JsonOptions)!;
        return (slice, (slice.ApiEndpoints ?? []).Where(endpoint => endpoint.Framework == "assembly-il").ToList());
    }

    private static string Row(MethodsSlice slice, ApiEndpoint endpoint)
    {
        var entryPoint = Assert.Single(slice.EntryPoints ?? [], candidate => candidate.Id == "ep:" + endpoint.OperationId);
        var methodId = entryPoint.MethodId ?? string.Empty;
        var close = methodId.LastIndexOf("):", StringComparison.Ordinal);
        var open = methodId.LastIndexOf('(', close);
        var parameters = methodId[(open + 1)..close];
        var count = parameters.Length == 0 ? 0 : parameters.Count(character => character == ',') + 1;
        return $"{endpoint.HttpMethod} {endpoint.Path} {endpoint.ClassName} {endpoint.DeclaringType}.{endpoint.MethodName}/{count}";
    }

    private static void AssertGroundTruth(MethodsSlice slice, List<ApiEndpoint> endpoints, string[] expected)
    {
        var operationIds = endpoints.Select(endpoint => endpoint.OperationId!).ToList();
        Assert.Equal(operationIds.Count, operationIds.Distinct(StringComparer.Ordinal).Count());
        var entryPointIds = (slice.EntryPoints ?? []).Select(entryPoint => entryPoint.Id).ToList();
        Assert.Equal(entryPointIds.Count, entryPointIds.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(expected.Order(StringComparer.Ordinal).ToList(), endpoints.Select(endpoint => Row(slice, endpoint)).Order(StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void ReviewFixture_SourcePass_MatchesAspNet()
    {
        var (slice, endpoints) = ScanSourceText(ReviewFixture + ParityStubs);
        AssertGroundTruth(slice, endpoints, ReviewFixtureGroundTruth);
    }

    [Fact]
    public void ReviewFixture_AssemblyPass_MatchesAspNet()
    {
        var (slice, endpoints) = ScanAssemblyText(ReviewFixture + ParityStubs);
        AssertGroundTruth(slice, endpoints, ReviewFixtureGroundTruth);
    }

    // The raw URLs of a file are cached per file, so merging a later part's URLs into that
    // list must not leak them onto the other controllers of the first part's file.
    [Fact]
    public void PartialController_MergeDoesNotLeakIntoTheFirstPartsFile()
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "P1.cs"), Stubs + """
public partial class PartController : ControllerBase { [HttpGet("/p1")] public string One() => "https://a.example/a"; }
public class OtherController : ControllerBase { [HttpGet("/o")] public string O() => ""; }
""");
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "P2.cs"), """
using Microsoft.AspNetCore.Mvc;
public partial class PartController { [HttpGet("/p2")] public string Two() => "https://b.example/b"; }
""");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        var endpoints = MvcEndpoints(slice);
        var other = Assert.Single(endpoints, endpoint => endpoint.ClassName == "OtherController");
        Assert.Equal(["https://a.example/a"], other.RawUrls);
        Assert.All(endpoints.Where(endpoint => endpoint.ClassName == "PartController"),
            endpoint => Assert.Equal(["https://a.example/a", "https://b.example/b"], endpoint.RawUrls));
    }

    // An area registration fixes the area; other defaults do not constrain the match; the
    // area name may be a constant and the arguments may be named.
    private const string AreaFixture = """
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;

namespace Ar
{
    public static class AreaNames { public const string Admin = "Admin"; public const string Pattern = "adm/{controller=Panel}/{action=Index}"; }
    [Area(AreaNames.Admin)] public class PanelController : Controller { public string Index() => ""; }
    [Area("Reports")] public class ChartController : Controller { public string Index() => ""; }
    public class HomeController : Controller { public string Index() => ""; }
    public static class Startup
    {
        public static void M(WebApplication app)
        {
            app.MapAreaControllerRoute(pattern: AreaNames.Pattern, areaName: AreaNames.Admin, name: "admin");
            app.MapAreaControllerRoute("rep", "Reports", "rep/{controller}/{action}", new { foo = "bar" });
            app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
        }
    }
}
""";

    private static readonly string[] AreaFixtureGroundTruth =
    [
        "ANY /adm/Panel/Index PanelController PanelController.Index/0",
        "ANY /rep/Chart/Index ChartController ChartController.Index/0",
        "ANY /Home/Index/{id} HomeController HomeController.Index/0"
    ];

    [Fact]
    public void AreaRegistration_SourcePass_FixesTheAreaAndIgnoresOtherDefaults()
    {
        var (slice, endpoints) = ScanSourceText(AreaFixture + ParityStubs);
        AssertGroundTruth(slice, endpoints, AreaFixtureGroundTruth);
    }

    [Fact]
    public void AreaRegistration_AssemblyPass_FixesTheAreaAndIgnoresOtherDefaults()
    {
        var (slice, endpoints) = ScanAssemblyText(AreaFixture + ParityStubs);
        AssertGroundTruth(slice, endpoints, AreaFixtureGroundTruth);
    }

    // Two methods on one path keep two rows, the way ASP.NET maps both; the first keeps the
    // plain id and a later one takes its method name and parameter list.
    [Fact]
    public void CollidingIds_TakeTheMethodsParameterList()
    {
        var (sourceSlice, sourceEndpoints) = ScanSourceText(ReviewFixture + ParityStubs);
        var dup = sourceEndpoints.Where(endpoint => endpoint.ClassName == "DupController").Select(endpoint => endpoint.OperationId!).ToList();
        Assert.Equal(["op:svc:aspnetcore-mvc:Rv/Dup#GET:/api/Dup/x", "op:svc:aspnetcore-mvc:Rv/Dup#GET:/api/Dup/x:X(string)"], dup);
        var shop = sourceEndpoints.Where(endpoint => endpoint.ClassName == "ShopController").Select(endpoint => endpoint.OperationId!).ToList();
        Assert.Equal(["op:svc:aspnetcore-mvc:Rv/Shop#List:/Shop/List/{id}", "op:svc:aspnetcore-mvc:Rv/Shop#List:/Shop/List/{id}:List(int)"], shop);
        var service = Assert.Single(sourceSlice.Services ?? [], candidate => candidate.Id == "svc:aspnetcore-mvc:Rv/Shop");
        Assert.Equal(shop, service.Operations.Select(operation => operation.Id).ToList());

        var (_, ilEndpoints) = ScanAssemblyText(ReviewFixture + ParityStubs);
        var ilDup = ilEndpoints.Where(endpoint => endpoint.ClassName == "DupController").Select(endpoint => endpoint.OperationId!).ToList();
        Assert.Equal(["op:assembly-il:App.dll#GET:/api/Dup/x:X", "op:assembly-il:App.dll#GET:/api/Dup/x:X(string)"], ilDup);
        var ilShop = ilEndpoints.Where(endpoint => endpoint.ClassName == "ShopController").Select(endpoint => endpoint.OperationId!).ToList();
        Assert.Equal(["op:assembly-il:App.dll#ANY:/Shop/List/{id}:List", "op:assembly-il:App.dll#ANY:/Shop/List/{id}:List(int)"], ilShop);

        // The two passes name their ids from different roots (the service, the assembly file),
        // but a discriminated id ends in the same method name and parameter list in both, so
        // the two scans of one application tell the same endpoints apart the same way.
        static List<string> Discriminators(List<ApiEndpoint> endpoints) =>
            endpoints.Select(endpoint => endpoint.OperationId!).Where(id => id.EndsWith(')'))
                .Select(id => id[(id.LastIndexOf(':') + 1)..]).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["List(int)", "X(string)"], Discriminators(sourceEndpoints));
        Assert.Equal(Discriminators(sourceEndpoints), Discriminators(ilEndpoints));
    }

    // The path keeps the bare `{id}` form, and RouteParameters says the parameter is
    // optional, in both passes and for both routing kinds.
    private const string OptionalFixture = """
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;

namespace Op
{
    public class ShopController : Controller { public string List() => ""; }
    [Route("api/items")]
    public class ItemsController : ControllerBase { [HttpGet("{id?}")] public string Get(int? id) => ""; [HttpGet("n/{n:int?}")] public string Num(int? n) => ""; }
    public static class Startup
    {
        public static void M(WebApplication app)
        {
            app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id:int?}");
        }
    }
}
""";

    [Fact]
    public void OptionalParameters_KeepTheBareFormAndAreMarkedOptional()
    {
        foreach (var (_, endpoints) in new[] { ScanSourceText(OptionalFixture + ParityStubs), ScanAssemblyText(OptionalFixture + ParityStubs) })
        {
            Assert.Equal(["/Shop/List/{id}", "/api/items/n/{n}", "/api/items/{id}"], endpoints.Select(endpoint => endpoint.Path!).Order(StringComparer.Ordinal).ToList());
            Assert.All(endpoints, endpoint => Assert.True(Assert.Single(endpoint.RouteParameters).Optional));
        }
    }

    // The verbless operation ids of the remaining providers keep their bare name.
    [Fact]
    public void ProtobufRpc_OperationId_IsBareName()
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "greet.proto"), """
syntax = "proto3";
package greet;
service Greeter { rpc SayHello (HelloRequest) returns (HelloReply); }
message HelloRequest { string name = 1; }
message HelloReply { string message = 1; }
""");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        var service = Assert.Single(slice.Services ?? [], s => s.Framework == "protobuf");
        var operation = Assert.Single(service.Operations);
        Assert.Equal("op:svc:protobuf:greet/Greeter#SayHello", operation.Id);
    }

    [Fact]
    public void McpTool_OperationId_IsBareName()
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "Tools.cs"), """
public class McpServerToolTypeAttribute : System.Attribute { }
public class McpServerToolAttribute : System.Attribute { }

[McpServerToolType]
public class EchoTools
{
    [McpServerTool]
    public static string Echo(string message) => message;
}
""");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        var service = Assert.Single(slice.Services ?? [], s => s.Framework == "mcp" && s.Direction == "inbound");
        var operation = Assert.Single(service.Operations);
        Assert.Equal("op:svc:mcp:_/mcp-server#Echo", operation.Id);
    }

    [Fact]
    public void OrleansGrain_OperationId_IsBareName()
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "Grain.cs"), """
namespace Orleans
{
    public abstract class Grain { }
    public interface IGrainWithIntegerKey { }
}

namespace Chat
{
    public interface IChatGrain : Orleans.IGrainWithIntegerKey { string Say(string message); }
    public class ChatGrain : Orleans.Grain, IChatGrain { public string Say(string message) => message; }
}
""");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        var service = Assert.Single(slice.Services ?? [], s => s.Framework == "orleans" && s.Direction == "inbound");
        var operation = Assert.Single(service.Operations);
        Assert.Equal("op:svc:orleans:Chat/ChatGrain#Say", operation.Id);
    }

    [Fact]
    public void ServerlessFunction_OperationId_IsBareName()
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(System.IO.Path.Combine(tempDirectory.Path, "Functions.cs"), """
namespace Microsoft.Azure.Functions.Worker
{
    public sealed class FunctionAttribute : System.Attribute { public FunctionAttribute(string name) { } }
    public sealed class QueueTriggerAttribute : System.Attribute { public QueueTriggerAttribute(string queue) { } }
}

namespace Jobs
{
    using Microsoft.Azure.Functions.Worker;

    public class OrderFunctions
    {
        [Function("ProcessOrder")]
        public void Run([QueueTrigger("orders")] string message) { }
    }
}
""");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), JsonOptions)!;
        var service = Assert.Single(slice.Services ?? [], s => s.Framework == "azure-functions");
        var operation = Assert.Single(service.Operations);
        Assert.Equal("op:svc:azure-functions:Jobs/ProcessOrder#ProcessOrder", operation.Id);
    }
}
