using System.Text.Json;
using Depscan;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #170: a source scan of a Visual Basic ASP.NET Core web project reported MVC
///     endpoints without the controller's class-level [Route] prefix and attributed an action
///     inherited from an abstract base controller to the base class. The MVC provider gated on
///     the C# compilation and walked only C# trees, so VB controllers fell back to the
///     syntax-only pass in ApiEndpoint.cs, which reads no class route and applies no ASP.NET
///     inheritance rules. The expected rows in every test are what ASP.NET Core itself maps for
///     the same controllers: GET /api/vbtools/own VbToolsController.Own and
///     GET /api/vbtools/run VbToolsController.Run, with the inherited action's declaring type
///     ToolsBase. The fixture is the issue's reproducer (a Microsoft.NET.Sdk.Web project and
///     its Controllers.vb, no build output, so the source pass alone answers).
/// </summary>
public sealed class Issue170VbMvcRouteTests
{
    private const string VbProject = """
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <RootNamespace>VbWeb</RootNamespace>
  </PropertyGroup>
</Project>
""";

    private const string Controllers = """
Imports Microsoft.AspNetCore.Mvc

Namespace VbWeb
    Public MustInherit Class ToolsBase
        Inherits ControllerBase

        <HttpGet("run")>
        Public Function Run(cmd As String) As IActionResult
            Return Ok()
        End Function
    End Class

    <Route("api/vbtools")>
    Public Class VbToolsController
        Inherits ToolsBase

        <HttpGet("own")>
        Public Function Own() As IActionResult
            Return Ok()
        End Function
    End Class
End Namespace
""";

    /// <summary>The endpoint rows of the two actions, in the report's own "verb path class.method" form.</summary>
    private static List<string> ActionRows(string path)
    {
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(path), Roadmap.RoadmapTemporaryDirectory.JsonOptions)!;
        return (slice.ApiEndpoints ?? [])
            .Where(endpoint => endpoint.MethodName is "Own" or "Run")
            .Select(endpoint => $"{endpoint.HttpMethod} {endpoint.Path} {endpoint.ClassName}.{endpoint.MethodName}")
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static void AssertRows(List<string> actual, params string[] expected) =>
        Assert.True(expected.Order(StringComparer.Ordinal).SequenceEqual(actual, StringComparer.Ordinal),
            $"expected [{string.Join(" | ", expected.Order(StringComparer.Ordinal))}] got [{string.Join(" | ", actual)}]");

    [Fact]
    public void ClassRoute_PrefixesTheActionTemplates()
    {
        // ASP.NET maps GET /api/vbtools/own for Own and GET /api/vbtools/run for the inherited
        // Run; the class-level <Route("api/vbtools")> prefixes both templates.
        using var fixture = new VbWebFixture();

        AssertRows(ActionRows(fixture.Path),
            "GET /api/vbtools/own VbToolsController.Own",
            "GET /api/vbtools/run VbToolsController.Run");
    }

    [Fact]
    public void InheritedAction_IsAttributedToTheDerivingController()
    {
        // Run is declared on ToolsBase but exposed by VbToolsController: the row names the
        // controller that exposes it and carries the declaring type, like ASP.NET's
        // ControllerActionDescriptor and like the C# provider's rows.
        using var fixture = new VbWebFixture();
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), Roadmap.RoadmapTemporaryDirectory.JsonOptions)!;
        var run = Assert.Single(slice.ApiEndpoints ?? [], endpoint => endpoint.MethodName == "Run");

        Assert.Equal("VbToolsController", run.ClassName);
        Assert.Equal("ToolsBase", run.DeclaringType);
        Assert.Equal("/api/vbtools/run", run.Path);
    }

    [Fact]
    public void NonControllerMethod_WithAnActionsName_KeepsItsRow()
    {
        // HelperService is no controller, so the provider emits no row for its <HttpGet>
        // method, and the syntax-only analyzer's row for it must survive beside the controller
        // action of the same name in the same file. Coverage keyed on file and method name
        // alone dropped it.
        using var fixture = new VbWebFixture("""

    Public Class HelperService

        <HttpGet("own")>
        Public Function Own() As String
            Return "x"
        End Function
    End Class
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), Roadmap.RoadmapTemporaryDirectory.JsonOptions)!;
        var endpoints = slice.ApiEndpoints ?? [];
        var helper = Assert.Single(endpoints, endpoint => endpoint.ClassName == "HelperService" && endpoint.MethodName == "Own");
        Assert.Equal("/own", helper.Path);
        var action = Assert.Single(endpoints, endpoint => endpoint.ClassName == "VbToolsController" && endpoint.MethodName == "Own");
        Assert.Equal("/api/vbtools/own", action.Path);
    }

    /// <summary>The reproducer tree: the web project and its controllers, with extra types appended inside the namespace when a case needs them.</summary>
    private sealed class VbWebFixture : IDisposable
    {
        public VbWebFixture(string extraTypes = "")
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue170-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "VbWeb.vbproj"), VbProject);
            File.WriteAllText(System.IO.Path.Combine(Path, "Controllers.vb"),
                extraTypes.Length == 0 ? Controllers : Controllers.Replace("End Namespace", extraTypes + "End Namespace", StringComparison.Ordinal));
        }

        public string Path { get; }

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
}
