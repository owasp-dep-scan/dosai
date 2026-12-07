using System.Text.Json;
using Depscan;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #173: with two ASP.NET Core MVC apps in one tree, every conventional controller
///     was expanded under the route patterns of both apps, and two same-named controllers in
///     different projects merged into one controller carrying both class routes. The expected
///     rows in every test are what ASP.NET Core itself maps, recorded by running each app of
///     each fixture (the apps print their own endpoint list): a conventional controller gets
///     only the patterns registered by the app that builds it or references its project, a
///     controller in a class library gets the patterns of each app that references the
///     library, and same-named controllers stay apart while the parts of one partial
///     controller in one project still merge.
/// </summary>
public sealed class Issue173ConventionalRouteScopingTests
{
    /// <summary>The endpoint-printing harness both apps share; %REGISTRATION% and the home controllers vary per case.</summary>
    private const string ProgramTemplate = """
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;

%HOME%

namespace %NAMESPACE%
{
    public static class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddControllersWithViews();
            var app = builder.Build();
            %REGISTRATION%
            var endpoints = ((IEndpointRouteBuilder)app).DataSources
                .SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>();
            var lines =
                from endpoint in endpoints
                let action = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()
                where action is not null
                let verbs = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? []
                let verb = verbs.Count == 0 ? "ANY" : string.Join(",", verbs)
                let name = $"{action.ControllerTypeInfo.Name}.{action.MethodInfo.Name}"
                select $"{verb} /{endpoint.RoutePattern.RawText} {name}";
            foreach (var line in lines.Order(StringComparer.Ordinal))
            {
                Console.WriteLine(line);
            }
        }
    }

    public class %CONTROLLER% : Controller
    {
        public IActionResult Index() => Ok();
    }
}
""";

    internal const string RoutedHome = """
[Route("%ROUTE%")]
public class HomeController : Controller
{
    [HttpGet]
    public IActionResult Index() => Ok();
}
""";

    private const string RoutedHomeInWebNamespace = """
namespace Web
{
    [Route("%ROUTE%")]
    public class HomeController : Controller
    {
        [HttpGet]
        public IActionResult Index() => Ok();
    }
}
""";

    private const string PlainHome = """
public class HomeController : Controller
{
    public IActionResult Index() => Ok();
}
""";

    private const string WebCsproj = """
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>%TFM%</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
""";

    private const string DefaultRegistration = "app.MapControllerRoute(name: \"default\", pattern: \"{controller=Home}/{action=Index}/{id?}\");";
    internal const string MapDefaultRegistration = "app.MapDefaultControllerRoute();";
    private const string MapDefaultTwice = "app.MapDefaultControllerRoute();\n            app.MapDefaultControllerRoute();";
    internal const string AdminRegistration = "app.MapControllerRoute(\"default\", \"admin/{controller=Users}/{action=Index}/{id?}\");";
    private const string MapControllersRegistration = "app.MapControllers();";

    internal sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue173-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    internal static void WriteApp(TempDir fixture, string app, string registration, string home, string controller, string tfm = "net11.0", string? projectReference = null)
    {
        var directory = System.IO.Path.Combine(fixture.Path, app);
        Directory.CreateDirectory(directory);
        var project = WebCsproj.Replace("%TFM%", tfm, StringComparison.Ordinal);
        if (projectReference is not null)
        {
            project = project.Replace("</Project>", $"""
  <ItemGroup>
    <ProjectReference Include="{projectReference}" />
  </ItemGroup>
</Project>
""", StringComparison.Ordinal);
        }

        File.WriteAllText(System.IO.Path.Combine(directory, $"{app}.csproj"), project);
        File.WriteAllText(System.IO.Path.Combine(directory, "Program.cs"), ProgramTemplate
            .Replace("%NAMESPACE%", app, StringComparison.Ordinal)
            .Replace("%CONTROLLER%", controller, StringComparison.Ordinal)
            .Replace("%REGISTRATION%", registration, StringComparison.Ordinal)
            .Replace("%HOME%", home, StringComparison.Ordinal));
    }

    private static void WriteSharedLibrary(TempDir fixture)
    {
        var directory = System.IO.Path.Combine(fixture.Path, "Shared");
        Directory.CreateDirectory(directory);
        File.WriteAllText(System.IO.Path.Combine(directory, "Shared.csproj"), """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
</Project>
""");
        File.WriteAllText(System.IO.Path.Combine(directory, "HealthController.cs"), """
using Microsoft.AspNetCore.Mvc;

namespace Shared;

public class HealthController : Controller
{
    public IActionResult Index() => Ok();
}
""");
    }

    private static List<string> Rows(string path, string framework = "aspnetcore-mvc") =>
        (JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(path), Roadmap.RoadmapTemporaryDirectory.JsonOptions)!.ApiEndpoints ?? [])
            .Where(endpoint => endpoint.Framework == framework)
            .Select(endpoint => $"{endpoint.HttpMethod} {endpoint.Path} {endpoint.ClassName}.{endpoint.MethodName} {endpoint.FilePath}")
            .Order(StringComparer.Ordinal)
            .ToList();

    private static void AssertRows(List<string> actual, params string[] expected) =>
        Assert.True(expected.Order(StringComparer.Ordinal).SequenceEqual(actual, StringComparer.Ordinal),
            $"expected [{string.Join(" | ", expected.Order(StringComparer.Ordinal))}] got [{string.Join(" | ", actual)}]");

    [Fact]
    public void TwoApps_EachControllerKeepsOnlyItsOwnAppsConventions()
    {
        // ASP.NET maps, Shop first:
        //   ANY /{controller=Home}/{action=Index}/{id?} CatalogController.Index
        //   GET /shop HomeController.Index
        //   ANY /admin/{controller=Users}/{action=Index}/{id?} UsersController.Index
        //   GET /panel HomeController.Index
        using var fixture = new TempDir();
        WriteApp(fixture, "Shop", MapDefaultRegistration, RoutedHome.Replace("%ROUTE%", "shop", StringComparison.Ordinal), "CatalogController");
        WriteApp(fixture, "Admin", AdminRegistration, RoutedHome.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController");

        AssertRows(Rows(fixture.Path),
            "ANY /Catalog/Index/{id} CatalogController.Index Shop/Program.cs",
            "GET /shop HomeController.Index Shop/Program.cs",
            "ANY /admin/Users/Index/{id} UsersController.Index Admin/Program.cs",
            "GET /panel HomeController.Index Admin/Program.cs");
    }

    [Fact]
    public void SameNamedControllersInOneNamespace_StayApart()
    {
        // ASP.NET maps the same four endpoints as the plain case: each app's own
        // Web.HomeController under its own class route.
        using var fixture = new TempDir();
        WriteApp(fixture, "Shop", MapDefaultRegistration, RoutedHomeInWebNamespace.Replace("%ROUTE%", "shop", StringComparison.Ordinal), "CatalogController");
        WriteApp(fixture, "Admin", AdminRegistration, RoutedHomeInWebNamespace.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController");

        AssertRows(Rows(fixture.Path),
            "ANY /Catalog/Index/{id} CatalogController.Index Shop/Program.cs",
            "GET /shop HomeController.Index Shop/Program.cs",
            "ANY /admin/Users/Index/{id} UsersController.Index Admin/Program.cs",
            "GET /panel HomeController.Index Admin/Program.cs");
    }

    [Fact]
    public void ShopHomeControllerWithoutAttributes_BecomesConventionalUnderShopsPattern()
    {
        // ASP.NET maps Shop's attribute-less HomeController under Shop's own pattern
        // (ANY /{controller=Home}/{action=Index}/{id?} HomeController.Index) and nothing of
        // Admin's; Admin is unchanged.
        using var fixture = new TempDir();
        WriteApp(fixture, "Shop", MapDefaultRegistration, PlainHome, "CatalogController");
        WriteApp(fixture, "Admin", AdminRegistration, RoutedHome.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController");

        AssertRows(Rows(fixture.Path),
            "ANY /Catalog/Index/{id} CatalogController.Index Shop/Program.cs",
            "ANY /Home/Index/{id} HomeController.Index Shop/Program.cs",
            "ANY /admin/Users/Index/{id} UsersController.Index Admin/Program.cs",
            "GET /panel HomeController.Index Admin/Program.cs");
    }

    [Fact]
    public void DefaultRouteInBothApps_EachActionIsListedOnce()
    {
        // The `dotnet new mvc` default route in both apps: ASP.NET maps each action once, under
        // its own app's registration.
        using var fixture = new TempDir();
        WriteApp(fixture, "Shop", DefaultRegistration, RoutedHome.Replace("%ROUTE%", "shop", StringComparison.Ordinal), "CatalogController");
        WriteApp(fixture, "Admin", DefaultRegistration, RoutedHome.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController");

        AssertRows(Rows(fixture.Path),
            "ANY /Catalog/Index/{id} CatalogController.Index Shop/Program.cs",
            "GET /shop HomeController.Index Shop/Program.cs",
            "ANY /Users/Index/{id} UsersController.Index Admin/Program.cs",
            "GET /panel HomeController.Index Admin/Program.cs");
    }

    [Fact]
    public void MapControllersOnly_GivesTheAppsControllersNoConventionalRoutes()
    {
        // ASP.NET maps no route at all for Admin's UsersController when Admin calls only
        // MapControllers(); the controller must not borrow Shop's pattern.
        using var fixture = new TempDir();
        WriteApp(fixture, "Shop", MapDefaultRegistration, RoutedHome.Replace("%ROUTE%", "shop", StringComparison.Ordinal), "CatalogController");
        WriteApp(fixture, "Admin", MapControllersRegistration, RoutedHome.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController");

        AssertRows(Rows(fixture.Path),
            "ANY /Catalog/Index/{id} CatalogController.Index Shop/Program.cs",
            "GET /shop HomeController.Index Shop/Program.cs",
            "GET /panel HomeController.Index Admin/Program.cs");
    }

    [Fact]
    public void SharedLibraryController_GetsThePatternsOfTheAppsThatReferenceIt()
    {
        // ASP.NET maps Shared's HealthController in Shop under Shop's pattern and not in
        // Admin, which does not reference the library.
        using var fixture = new TempDir();
        WriteSharedLibrary(fixture);
        WriteApp(fixture, "Shop", MapDefaultRegistration, RoutedHome.Replace("%ROUTE%", "shop", StringComparison.Ordinal), "CatalogController",
            projectReference: System.IO.Path.Combine("..", "Shared", "Shared.csproj"));
        WriteApp(fixture, "Admin", AdminRegistration, RoutedHome.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController");

        AssertRows(Rows(fixture.Path),
            "ANY /Catalog/Index/{id} CatalogController.Index Shop/Program.cs",
            "ANY /Health/Index/{id} HealthController.Index Shared/HealthController.cs",
            "GET /shop HomeController.Index Shop/Program.cs",
            "ANY /admin/Users/Index/{id} UsersController.Index Admin/Program.cs",
            "GET /panel HomeController.Index Admin/Program.cs");
    }

    [Fact]
    public void ShopAlone_WithItsDefaultRouteMappedTwice_ListsTheRouteTwice()
    {
        // Shop calls MapDefaultControllerRoute() twice: ASP.NET maps CatalogController.Index
        // twice, and a scan of Shop alone lists the route twice.
        using var fixture = new TempDir();
        WriteApp(fixture, "Shop", MapDefaultTwice, RoutedHome.Replace("%ROUTE%", "shop", StringComparison.Ordinal), "CatalogController");
        WriteApp(fixture, "Admin", AdminRegistration, RoutedHome.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController");

        AssertRows(Rows(System.IO.Path.Combine(fixture.Path, "Shop")),
            "ANY /Catalog/Index/{id} CatalogController.Index Program.cs",
            "ANY /Catalog/Index/{id} CatalogController.Index Program.cs",
            "GET /shop HomeController.Index Program.cs");
    }

    [Fact]
    public void Net10Targets_BehaveLikeNet11()
    {
        using var fixture = new TempDir();
        WriteApp(fixture, "Shop", MapDefaultRegistration, RoutedHome.Replace("%ROUTE%", "shop", StringComparison.Ordinal), "CatalogController", tfm: "net10.0");
        WriteApp(fixture, "Admin", AdminRegistration, RoutedHome.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController", tfm: "net10.0");

        AssertRows(Rows(fixture.Path),
            "ANY /Catalog/Index/{id} CatalogController.Index Shop/Program.cs",
            "GET /shop HomeController.Index Shop/Program.cs",
            "ANY /admin/Users/Index/{id} UsersController.Index Admin/Program.cs",
            "GET /panel HomeController.Index Admin/Program.cs");
    }

    [Fact]
    public void PartialControllerInOneProject_MergesIntoOneController()
    {
        // The parts of one partial controller in one project are one controller (issue #142):
        // the class route of the first part carries the action of the second.
        using var fixture = new TempDir();
        WriteApp(fixture, "Shop", MapDefaultRegistration, RoutedHome.Replace("%ROUTE%", "shop", StringComparison.Ordinal), "CatalogController");
        File.WriteAllText(System.IO.Path.Combine(fixture.Path, "Shop", "Program.Part2.cs"), """
using Microsoft.AspNetCore.Mvc;

public partial class HomeController
{
    [HttpGet("details")]
    public IActionResult Details() => Ok();
}
""");
        // The Program.cs home controller must become partial too.
        var program = File.ReadAllText(System.IO.Path.Combine(fixture.Path, "Shop", "Program.cs"));
        File.WriteAllText(System.IO.Path.Combine(fixture.Path, "Shop", "Program.cs"),
            program.Replace("public class HomeController", "public partial class HomeController", StringComparison.Ordinal));
        WriteApp(fixture, "Admin", AdminRegistration, RoutedHome.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController");

        AssertRows(Rows(fixture.Path),
            "ANY /Catalog/Index/{id} CatalogController.Index Shop/Program.cs",
            "GET /shop HomeController.Index Shop/Program.cs",
            "GET /shop/details HomeController.Details Shop/Program.Part2.cs",
            "ANY /admin/Users/Index/{id} UsersController.Index Admin/Program.cs",
            "GET /panel HomeController.Index Admin/Program.cs");
    }

    [Fact]
    public void AssemblyOnly_BinOutputsSideBySide_EachControllerGetsItsOwnAppsRoutes()
    {
        // Both apps' bin/Debug/net11.0 outputs copied side by side into one directory: the
        // assembly pass reads each controller's conventional templates from the assembly
        // reference graph, so Shop.dll's CatalogController keeps Shop's pattern and
        // Admin.dll's UsersController keeps Admin's.
        using var fixture = new TempDir();
        WriteApp(fixture, "Shop", MapDefaultRegistration, RoutedHome.Replace("%ROUTE%", "shop", StringComparison.Ordinal), "CatalogController");
        WriteApp(fixture, "Admin", AdminRegistration, RoutedHome.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController");
        var output = System.IO.Path.Combine(fixture.Path, "out");
        Directory.CreateDirectory(output);
        foreach (var app in new[] { "Shop", "Admin" })
        {
            var build = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{System.IO.Path.Combine(fixture.Path, app, $"{app}.csproj")}\" -v:quiet",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            Assert.NotNull(build);
            build.WaitForExit();
            Assert.True(build.ExitCode == 0, build.StandardOutput.ReadToEnd() + build.StandardError.ReadToEnd());
            foreach (var file in Directory.GetFiles(System.IO.Path.Combine(fixture.Path, app, "bin", "Debug", "net11.0")))
            {
                File.Copy(file, System.IO.Path.Combine(output, Path.GetFileName(file)));
            }
        }

        var rows = Rows(output, framework: "assembly-il")
            .Select(row => string.Join(" ", row.Split(' ').Take(3)))
            .ToList();
        AssertRows(rows,
            "ANY /Catalog/Index/{id} CatalogController.Index",
            "GET /shop HomeController.Index",
            "ANY /admin/Users/Index/{id} UsersController.Index",
            "GET /panel HomeController.Index");
    }
}
