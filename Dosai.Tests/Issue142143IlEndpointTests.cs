using System.Text.Json;
using Depscan.Model;
using Dosai.Tests.Roadmap;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Assembly-only controller endpoints on the model ASP.NET builds (issues #142 and #143):
///     actions inherited from bases of other assemblies, new-slot hiding versus overrides, the
///     selector grouping of verb attributes beside routes, conventional patterns with anonymous
///     defaults and areas, and the host rule that keeps a host without conventional
///     registrations from inventing the {controller}/{action} fallback. Each fixture is compiled
///     by Roslyn with a PDB and no source beside it.
/// </summary>
public class Issue142143IlEndpointTests
{
    [Fact]
    public void AssemblyOnlyInput_InheritsActionsFromABaseOfAnotherAssembly()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        var lib = IlDataFlowParityTests.EmitAssembly(fixture.Path, """
using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Route("api/Jobs"), Authorize]
public abstract class AdminControllerBase : ControllerBase
{
    [HttpGet("run")] public string Run() => "run";

    [HttpGet("health"), AllowAnonymous] public string Health() => "health";
}

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public sealed class RouteAttribute : Attribute { public RouteAttribute(string template) { } }
    public sealed class HttpGetAttribute : Attribute { public HttpGetAttribute() { } public HttpGetAttribute(string template) { } }
}

namespace Microsoft.AspNetCore.Authorization
{
    public sealed class AuthorizeAttribute : Attribute { }
    public sealed class AllowAnonymousAttribute : Attribute { }
}
""", assemblyName: "Lib");
        IlDataFlowParityTests.EmitAssembly(fixture.Path, """
using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

public static class Program
{
    public static void Main() { }
}

public class JobsController : AdminControllerBase
{
    [HttpGet("own")] public string Own() => "own";
}

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public sealed class RouteAttribute : Attribute { public RouteAttribute(string template) { } }
    public sealed class HttpGetAttribute : Attribute { public HttpGetAttribute() { } public HttpGetAttribute(string template) { } }
}

namespace Microsoft.AspNetCore.Authorization
{
    public sealed class AuthorizeAttribute : Attribute { }
    public sealed class AllowAnonymousAttribute : Attribute { }
}
""", outputKind: OutputKind.ConsoleApplication, assemblyName: "App", extraReferences: [lib]);

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), RoadmapTemporaryDirectory.JsonOptions)!;
        var endpoints = slice.ApiEndpoints!.Where(endpoint => endpoint.Framework == "assembly-il").ToList();
        Assert.Equal(3, endpoints.Count);

        // The base's actions keep their own templates and declaring type, and its [Authorize]
        // stays on the endpoint beside the [AllowAnonymous] of Health.
        var run = Assert.Single(endpoints, endpoint => endpoint.Path == "/api/Jobs/run");
        Assert.Equal("AdminControllerBase", run.DeclaringType);
        Assert.True(run.AuthorizationRequired);
        var health = Assert.Single(endpoints, endpoint => endpoint.Path == "/api/Jobs/health");
        Assert.True(health.AuthorizationRequired);
        Assert.True(health.AllowAnonymous);
        var own = Assert.Single(endpoints, endpoint => endpoint.Path == "/api/Jobs/own");
        Assert.Equal("JobsController", own.DeclaringType);
        Assert.True(own.AuthorizationRequired);

        // A host assembly with no conventional registration maps none: the
        // {controller}/{action} fallback must not invent /Jobs/run here.
        Assert.DoesNotContain(endpoints, endpoint => endpoint.RoutingKind == "Conventional");
    }

    [Fact]
    public void AssemblyOnlyInput_NewSlotsStandAloneAndOverridesInherit()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, """
using System;
using Microsoft.AspNetCore.Mvc;

[Route("api/tools")]
public abstract class ToolsBase : ControllerBase
{
    [HttpGet("hidden")] public string Hidden() => "hidden";

    [HttpGet("virtual")] public virtual string Virtual() => "virtual";

    [HttpGet("base")] public virtual string Replaced() => "base";
}

[Route("api/tools")]
public class ToolsController : ToolsBase
{
    public new string Hidden() => "own";

    public override string Virtual() => "override";

    [HttpPost("replaced")] public override string Replaced() => "override";
}

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public sealed class RouteAttribute : Attribute { public RouteAttribute(string template) { } }
    public sealed class HttpGetAttribute : Attribute { public HttpGetAttribute(string template) { } }
    public sealed class HttpPostAttribute : Attribute { public HttpPostAttribute(string template) { } }
}
""", assemblyName: "App");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), RoadmapTemporaryDirectory.JsonOptions)!;
        var endpoints = slice.ApiEndpoints!.Where(endpoint => endpoint.Framework == "assembly-il").ToList();
        Assert.Equal(4, endpoints.Count);

        // The new slot hides the base member, so it keeps none of its attributes: the derived
        // Hidden is the attribute-less action under the class route, and the base keeps its own.
        var own = Assert.Single(endpoints, endpoint => endpoint.Path == "/api/tools");
        Assert.Equal("ANY", own.HttpMethod);
        Assert.Equal("ToolsController", own.DeclaringType);
        var baseHidden = Assert.Single(endpoints, endpoint => endpoint.Path == "/api/tools/hidden");
        Assert.Equal("ToolsBase", baseHidden.DeclaringType);

        // An override without routing attributes inherits the base's, and one with its own
        // replaces it.
        var virtualEndpoint = Assert.Single(endpoints, endpoint => endpoint.Path == "/api/tools/virtual");
        Assert.Equal("ToolsController", virtualEndpoint.DeclaringType);
        Assert.Equal("POST", Assert.Single(endpoints, endpoint => endpoint.Path == "/api/tools/replaced").HttpMethod);
    }

    [Fact]
    public void AssemblyOnlyInput_TemplatelessActionUnderAClassRouteAndNoPropertyAccessors()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, """
using System;
using Microsoft.AspNetCore.Mvc;

[Route("api/plain")]
public class PlainController : ControllerBase
{
    public string Own() => "own";

    public int Prop { get; set; }
}

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public sealed class RouteAttribute : Attribute { public RouteAttribute(string template) { } }
}
""", assemblyName: "App");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), RoadmapTemporaryDirectory.JsonOptions)!;
        var endpoints = slice.ApiEndpoints!.Where(endpoint => endpoint.Framework == "assembly-il").ToList();

        var own = Assert.Single(endpoints, endpoint => endpoint.Path == "/api/plain");
        Assert.Equal("ANY", own.HttpMethod);
        Assert.Equal("Attribute", own.RoutingKind);

        // A property accessor is not an action, the same way reflection's GetMethods() never
        // returns it.
        Assert.DoesNotContain(endpoints, endpoint => endpoint.MethodName?.StartsWith("get_", StringComparison.Ordinal) == true || endpoint.MethodName?.StartsWith("set_", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void AssemblyOnlyInput_ConventionalDefaultsConstrainAndAreasPartition()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, """
using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;

public static class Program
{
    public static void Main()
    {
        var app = new WebApplication();
        app.MapControllerRoute("areas", "{area:exists}/{controller=Home}/{action=Index}/{id?}");
        app.MapControllerRoute("blog", "blog/{action=Index}/{id?}", defaults: new { controller = "Blog" });
    }
}

[Area("Admin")]
public class ReportsController : Controller
{
    public string Dashboard() => "dashboard";
}

public class BlogController : Controller
{
    public string Index() => "index";
}

public class LooseController : Controller
{
    public string Index() => "index";
}

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public abstract class Controller : ControllerBase { }
    public sealed class AreaAttribute : Attribute { public AreaAttribute(string name) { } }
}

namespace Microsoft.AspNetCore.Builder
{
    public interface IEndpointRouteBuilder { }
    public sealed class WebApplication : IEndpointRouteBuilder { }
    public static class ControllerEndpointRouteBuilderExtensions
    {
        public static object MapControllerRoute(this IEndpointRouteBuilder endpoints, string name, string pattern, object? defaults = null) => new();
    }
}
""", outputKind: OutputKind.ConsoleApplication, assemblyName: "App");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), RoadmapTemporaryDirectory.JsonOptions)!;
        var endpoints = slice.ApiEndpoints!.Where(endpoint => endpoint.Framework == "assembly-il").ToList();
        Assert.Equal(2, endpoints.Count);

        // The area controller reaches only the area pattern, and a controller without an area
        // satisfies no {area} parameter.
        Assert.Single(endpoints, endpoint => endpoint.Path == "/Admin/Reports/Dashboard/{id}");

        // The anonymous defaults object constrains the pattern to the named controller.
        Assert.Single(endpoints, endpoint => endpoint.Path == "/blog/Index/{id}" && endpoint.ClassName == "BlogController");
        Assert.DoesNotContain(endpoints, endpoint => endpoint.ClassName == "LooseController");
    }

    [Fact]
    public void AssemblyOnlyInput_ATemplatelessVerbConstrainsATemplatedRoute()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, """
using System;
using Microsoft.AspNetCore.Mvc;

[Route("api/c")]
public class CController : ControllerBase
{
    [HttpGet]
    [Route("x")]
    public string X() => "x";

    public string Plain() => "plain";
}

public class DController : Controller
{
    [HttpPost]
    [Route("d/y")]
    public string Y() => "y";
}

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public abstract class Controller : ControllerBase { }
    public sealed class RouteAttribute : Attribute { public RouteAttribute(string template) { } }
    public sealed class HttpGetAttribute : Attribute { }
    public sealed class HttpPostAttribute : Attribute { }
}
""", assemblyName: "App");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), RoadmapTemporaryDirectory.JsonOptions)!;
        var endpoints = slice.ApiEndpoints!.Where(endpoint => endpoint.Framework == "assembly-il").ToList();
        Assert.Equal(3, endpoints.Count);

        Assert.Equal("GET", Assert.Single(endpoints, endpoint => endpoint.Path == "/api/c/x").HttpMethod);
        Assert.Equal("ANY", Assert.Single(endpoints, endpoint => endpoint.Path == "/api/c").HttpMethod);
        var y = Assert.Single(endpoints, endpoint => endpoint.Path == "/d/y");
        Assert.Equal("POST", y.HttpMethod);
        Assert.Equal("Attribute", y.RoutingKind);
    }

    [Fact]
    public void AssemblyOnlyInput_AGenericBaseContributesItsActions()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, """
using System;
using Microsoft.AspNetCore.Mvc;

[Route("api/[controller]")]
public class CrudBase<T> : ControllerBase
{
    [HttpGet("{id}")] public string Get(T id) => "ok";

    [HttpPost] public void Create(T value) { }
}

[Route("api/items")]
public class ItemsController : CrudBase<int>
{
}

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase { }
    public sealed class RouteAttribute : Attribute { public RouteAttribute(string template) { } }
    public sealed class HttpGetAttribute : Attribute { public HttpGetAttribute(string template) { } }
    public sealed class HttpPostAttribute : Attribute { public HttpPostAttribute() { } }
}
""", assemblyName: "App");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), RoadmapTemporaryDirectory.JsonOptions)!;
        var endpoints = slice.ApiEndpoints!.Where(endpoint => endpoint.Framework == "assembly-il").ToList();
        Assert.Equal(2, endpoints.Count);

        var get = Assert.Single(endpoints, endpoint => endpoint.Path == "/api/items/{id}");
        Assert.Equal("CrudBase`1", get.DeclaringType);
        Assert.Equal("POST", Assert.Single(endpoints, endpoint => endpoint.Path == "/api/items").HttpMethod);
    }
}
