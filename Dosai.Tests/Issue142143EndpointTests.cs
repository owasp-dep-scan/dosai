using System.Text.Json;
using System.Text.Json.Serialization;
using Depscan.Frameworks;
using Depscan.Model;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     The endpoint model of #142 and #143: actions inherited from base controllers (also from
///     generic bases), class routes read from the nearest base that declares them, partial
///     controllers read from the symbol, and the per-action conventional decision with its
///     area and defaults rules. Ground truth for every case is ASP.NET Core's own endpoint
///     mapping, recorded in the fixtures' README files.
/// </summary>
public sealed class Issue142143EndpointTests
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

    private static MethodsSlice Scan(string source)
    {
        using var tempDirectory = new TempDir();
        File.WriteAllText(Path.Combine(tempDirectory.Path, "Controllers.cs"), Stubs + source);
        // A dynamic receiver, as the existing endpoint tests use: a typed `object` receiver
        // leaves a declaration error in the compilation that unbinds every attribute's
        // constructor arguments, and the fixture would fall back to conventional routing.
        File.WriteAllText(Path.Combine(tempDirectory.Path, "Program.cs"), """
public static class Program
{
    public static void Map(dynamic app)
    {
        app.MapControllerRoute("areas", "{area:exists}/{controller=Home}/{action=Index}/{id?}");
        app.MapControllerRoute("blog", "blog/{action=Index}/{id?}", new { controller = "Blog" });
        app.MapDefaultControllerRoute();
    }
}
""");
        return JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tempDirectory.Path), new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() }
        })!;
    }

    private static List<string> Paths(MethodsSlice slice) => Endpoints(slice)
        .Select(endpoint => $"{endpoint.HttpMethod} {endpoint.Path} {endpoint.ClassName}.{endpoint.MethodName} [{endpoint.RoutingKind} decl={endpoint.DeclaringType}]")
        .Order(StringComparer.Ordinal)
        .ToList();

    private static List<ApiEndpoint> Endpoints(MethodsSlice slice) =>
        (slice.ApiEndpoints ?? []).Where(endpoint => endpoint.Framework == "aspnetcore-mvc").ToList();

    [Fact]
    public void InheritedActions_ClassRouteFromBase_GenericBase_AreMapped()
    {
        var slice = Scan("""
public abstract class ToolsBase : ControllerBase
{
    [HttpGet("run")]
    public string Run(string cmd) => "run";

    [HttpGet("virtual")]
    public virtual string Virtual() => "virtual";
}

[Route("api/tools")]
public class ToolsController : ToolsBase
{
    public override string Virtual() => "override";
}

public abstract class CrudController<T> : ControllerBase
{
    [HttpGet("{id}")]
    public string Get(int id) => "get";
}

[Route("api/items")]
public class ItemsController : CrudController<string>
{
}
""");

        var paths = Paths(slice);
        // The base's actions run on the derived controller under the base's route; the override
        // keeps its base template; the generic base contributes Get to the closed controller.
        Assert.Contains("GET /api/tools/run ToolsController.Run [Attribute decl=ToolsBase]", paths);
        Assert.Contains("GET /api/tools/virtual ToolsController.Virtual [Attribute decl=ToolsController]", paths);
        Assert.Contains("GET /api/items/{id} ItemsController.Get [Attribute decl=CrudController`1]", paths);
        Assert.DoesNotContain(paths, path => path.Contains("[Conventional"));
    }

    [Fact]
    public void NewHiding_KeepsBothActions()
    {
        var slice = Scan("""
public abstract class HideBase : ControllerBase
{
    [HttpGet("one")]
    public string One() => "one";
}

[Route("hide")]
public class HideController : HideBase
{
    [HttpGet("two")]
    public new string One() => "two";
}
""");

        var paths = Paths(slice);
        Assert.Contains("GET /hide/one HideController.One [Attribute decl=HideBase]", paths);
        Assert.Contains("GET /hide/two HideController.One [Attribute decl=HideController]", paths);
    }

    [Fact]
    public void NonControllerOnBase_ExcludesTheDerivedController()
    {
        var slice = Scan("""
[NonController]
public abstract class NotControllersBase : ControllerBase
{
}

[Route("noncontroller")]
public class UnderNonControllerBaseController : NotControllersBase
{
    [HttpGet("x")]
    public string X() => "x";
}
""");

        Assert.DoesNotContain(Paths(slice), path => path.Contains("UnderNonControllerBaseController"));
    }

    [Fact]
    public void PartialControllers_MergeTheirParts()
    {
        var slice = Scan("""
[Authorize]
public partial class AuthPartController : ControllerBase
{
}

[Route("api/authpart")]
public partial class AuthPartController
{
    [HttpGet("a")]
    public string A() => "a";
}

[NonController]
public partial class NonPartController : ControllerBase
{
}

public partial class NonPartController
{
    [HttpGet("/nonpart")]
    public string N() => "n";
}
""");

        var paths = Paths(slice);
        Assert.Contains("GET /api/authpart/a AuthPartController.A [Attribute decl=AuthPartController]", paths);
        Assert.DoesNotContain(Paths(slice), path => path.Contains("NonPartController"));
        // The [Authorize] of the other part applies: the endpoint requires authorization.
        var endpoint = Assert.Single(slice.ApiEndpoints ?? [], candidate => candidate.Path == "/api/authpart/a");
        Assert.True(endpoint.AuthorizationRequired);
    }

    [Fact]
    public void PerActionConventionalDecision_FollowsAspNetRules()
    {
        var slice = Scan("""
public class MixController : Controller
{
    public string Plain() => "plain";

    [Route("")]
    public string EmptyRoute() => "empty";

    [HttpGet(Name = "named")]
    public string Named() => "named";

    [AcceptVerbs("GET", Route = "acc")]
    public string Accept() => "accept";

    [AcceptVerbs("POST")]
    public string AcceptNoRoute() => "post";

    [ActionName("renamed")]
    public string OriginalName() => "original";

    public string ListAsync() => "list";

    public static string StaticHelper() => "static";

    public string Generic<T>() => "generic";

    public override string ToString() => "mix";
}
""");

        var paths = Paths(slice);
        Assert.Contains("ANY / MixController.EmptyRoute [Attribute decl=MixController]", paths);
        Assert.Contains("ANY /Mix/Plain/{id} MixController.Plain [Conventional decl=MixController]", paths);
        Assert.Contains("GET /Mix/Named/{id} MixController.Named [Conventional decl=MixController]", paths);
        Assert.Contains("GET /acc MixController.Accept [Attribute decl=MixController]", paths);
        Assert.Contains("POST /Mix/AcceptNoRoute/{id} MixController.AcceptNoRoute [Conventional decl=MixController]", paths);
        Assert.Contains("ANY /Mix/renamed/{id} MixController.OriginalName [Conventional decl=MixController]", paths);
        Assert.Contains("ANY /Mix/List/{id} MixController.ListAsync [Conventional decl=MixController]", paths);
        // Static, generic and object-override members are not actions.
        Assert.DoesNotContain(paths, path => path.Contains("StaticHelper"));
        Assert.DoesNotContain(paths, path => path.Contains("Generic"));
        Assert.DoesNotContain(paths, path => path.Contains(".ToString"));
    }

    [Fact]
    public void NewDispose_IsAnAction_IDisposableDisposeIsNot()
    {
        var slice = Scan("""
public class VerbsOnlyController : Controller
{
    public new void Dispose() { }

    [HttpGet("plain")]
    public string Plain() => "plain";
}
""");

        var paths = Paths(slice);
        Assert.Contains("ANY /VerbsOnly/Dispose/{id} VerbsOnlyController.Dispose [Conventional decl=VerbsOnlyController]", paths);
        Assert.Contains("GET /plain VerbsOnlyController.Plain [Attribute decl=VerbsOnlyController]", paths);
    }

    [Fact]
    public void ConventionalRoutes_HonourAreaDefaultsAndUnmatchedDefaults()
    {
        var slice = Scan("""
namespace ConvArea.Areas.Admin.Controllers
{
    [Area("Admin")]
    public abstract class AdminBase : Controller
    {
        public string Dashboard() => "dashboard";
    }

    public class ReportsController : AdminBase
    {
        public string Monthly() => "monthly";
    }
}

namespace ConvArea.Controllers
{
    public class BlogController : Controller
    {
        public string Post(int id) => "post";
    }

    // Namespace says Areas.Admin, but no [Area]: ASP.NET gives it no area.
    public class LooseController : Controller
    {
        public string Index() => "index";
    }
}
""");

        var paths = Paths(slice);
        Assert.Contains("ANY /Admin/Reports/Dashboard/{id} ReportsController.Dashboard [Conventional decl=AdminBase]", paths);
        Assert.Contains("ANY /Admin/Reports/Monthly/{id} ReportsController.Monthly [Conventional decl=ReportsController]", paths);
        Assert.Contains("ANY /blog/Post/{id} BlogController.Post [Conventional decl=BlogController]", paths);
        Assert.Contains("ANY /Loose/Index/{id} LooseController.Index [Conventional decl=LooseController]", paths);
        // A controller with an [Area] satisfies no pattern without an {area} parameter, and a
        // defaults entry with no parameter constrains the pattern to the named controller.
        Assert.DoesNotContain(paths, path => path.StartsWith("ANY /Reports/"));
        Assert.DoesNotContain(paths, path => path.StartsWith("ANY /blog/") && path.Contains("Reports"));
        Assert.DoesNotContain(paths, path => path.StartsWith("ANY /blog/") && path.Contains("Loose"));
    }

    [Fact]
    public void AnyActionUnderTwoClassRoutes_GivesTwoEndpointsWithDistinctIds()
    {
        var slice = Scan("""
[Route("v1/things")]
[Route("v2/things")]
public class ThingsController : ControllerBase
{
    public string Any() => "any";
}
""");

        var endpoints = (slice.ApiEndpoints ?? []).Where(endpoint => endpoint.Framework == "aspnetcore-mvc").ToList();
        Assert.Equal(["/v1/things", "/v2/things"], endpoints.Select(endpoint => endpoint.Path).Order(StringComparer.Ordinal).ToList());
        Assert.Equal(2, endpoints.Select(endpoint => endpoint.OperationId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(2, (slice.EntryPoints ?? []).Count(entryPoint => entryPoint.Kind == "HttpController"));
    }

    [Fact]
    public void ConventionalInheritedAction_SeedFollowsTheDeclaringMethod()
    {
        var slice = Scan("""
public abstract class PlainBase : Controller
{
    public string Inherited(int id) => "inherited";
}

public class PlainController : PlainBase
{
    public string Own() => "own";
}
""");

        var paths = Paths(slice);
        Assert.Contains("ANY /Plain/Inherited/{id} PlainController.Inherited [Conventional decl=PlainBase]", paths);
        Assert.Contains("ANY /Plain/Own/{id} PlainController.Own [Conventional decl=PlainController]", paths);
        // The inherited action's entry point names the derived controller beside the base's
        // member, so the flow finder links the code that runs to the route that reaches it.
        var entryPoint = Assert.Single(slice.EntryPoints ?? [], candidate => candidate.Route == "/Plain/Inherited/{id}");
        Assert.Equal("Inherited", entryPoint.MethodName);
        Assert.Equal("PlainController", entryPoint.ClassName);
    }
}
