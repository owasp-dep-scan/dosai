using System.Text.Json;
using System.Text.Json.Serialization;
using Depscan;
using Depscan.Frameworks;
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

    // C2: overloaded conventional actions expand to one path, so one id; every id in the
    // output stays unique.
    [Fact]
    public void ConventionalOverloads_EmitOneRowPerOperationId()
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
        Assert.Single(endpoints, endpoint => endpoint.MethodName == "List");
        var operationIds = endpoints.Select(endpoint => endpoint.OperationId).ToList();
        Assert.Single(operationIds.Distinct(StringComparer.Ordinal));
        var entryPointIds = (slice.EntryPoints ?? []).Where(entryPoint => entryPoint.Kind == "HttpController").Select(entryPoint => entryPoint.Id).ToList();
        Assert.Equal(entryPointIds.Count, entryPointIds.Distinct(StringComparer.Ordinal).Count());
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
}
