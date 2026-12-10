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

    [Fact]
    public void ClassRoute_PrefixesTheActionTemplates()
    {
        // ASP.NET maps GET /api/vbtools/own for Own and GET /api/vbtools/run for the inherited
        // Run; the class-level <Route("api/vbtools")> prefixes both templates.
        using var fixture = new VbWebFixture();

        ApiEndpointRows.AssertRows(ApiEndpointRows.Of(fixture.Root, endpoint => endpoint.MethodName is "Own" or "Run"),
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
        var slice = ApiEndpointRows.Scan(fixture.Root);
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

        var slice = ApiEndpointRows.Scan(fixture.Root);
        var endpoints = slice.ApiEndpoints ?? [];
        var helper = Assert.Single(endpoints, endpoint => endpoint.ClassName == "HelperService" && endpoint.MethodName == "Own");
        Assert.Equal("/own", helper.Path);
        var action = Assert.Single(endpoints, endpoint => endpoint.ClassName == "VbToolsController" && endpoint.MethodName == "Own");
        Assert.Equal("/api/vbtools/own", action.Path);
    }

    // The syntax-only row of an inherited action is dropped because the provider's row names
    // the base that declares the action. That name is the base's metadata name, which is the
    // base's own name alone: a generic base carries its arity marker there, a nested base
    // carries no declaring chain, and a base whose name merely ends in digits keeps its
    // digits. Each shape must leave the provider's row as the only one.
    [Theory]
    [InlineData("""
    Public MustInherit Class CrudController(Of T)
        Inherits ControllerBase

        <HttpGet("own")>
        Public Function Own() As IActionResult
            Return Ok()
        End Function
    End Class
    """, "Inherits CrudController(Of String)", "CrudController`1")]
    [InlineData("""
    Public Class Outer
        Public MustInherit Class CrudController(Of T)
            Inherits ControllerBase

            <HttpGet("own")>
            Public Function Own() As IActionResult
                Return Ok()
            End Function
        End Class
    End Class
    """, "Inherits Outer.CrudController(Of String)", "CrudController`1")]
    [InlineData("""
    Public MustInherit Class ToolsBase2
        Inherits ControllerBase

        <HttpGet("own")>
        Public Function Own() As IActionResult
            Return Ok()
        End Function
    End Class
    """, "Inherits ToolsBase2", "ToolsBase2")]
    public void InheritedAction_DeclaredOnAGenericOrNestedBase_LeavesOnlyTheProvidersRow(string baseBlock, string derives, string declaringType)
    {
        using var fixture = new VbWebFixture(controllers: ControllersWith(baseBlock, derives));

        ApiEndpointRows.AssertRows(ApiEndpointRows.Of(fixture.Root, endpoint => endpoint.MethodName == "Own"),
            "GET /api/vbtools/own VbToolsController.Own");
        var own = Assert.Single(ApiEndpointRows.Scan(fixture.Root).ApiEndpoints ?? [], endpoint => endpoint.MethodName == "Own");
        Assert.Equal(declaringType, own.DeclaringType);
    }

    // A Visual Basic parameter's binding attributes read like a C# parameter's: an attribute
    // names where the value is bound from where the template alone would make it a route value,
    // and a parameter without one stays bound to the route.
    [Fact]
    public void ParameterBindingAttributes_AreReadFromVisualBasicParameters()
    {
        using var fixture = new VbWebFixture(controllers: """
Imports Microsoft.AspNetCore.Mvc

Namespace VbWeb
    <Route("api/search/{page}/{name}/{id}")>
    Public Class SearchController
        Inherits ControllerBase

        <HttpGet>
        Public Function Find(<FromQuery> page As Integer, <FromHeader> name As String, id As Integer) As IActionResult
            Return Ok()
        End Function
    End Class
End Namespace
""");

        var find = Assert.Single(ApiEndpointRows.Scan(fixture.Root).ApiEndpoints ?? [], endpoint => endpoint.MethodName == "Find");
        Assert.Equal("/api/search/{page}/{name}/{id}", find.Path);
        Assert.Equal(
            new Dictionary<string, string?> { ["page"] = "Query", ["name"] = "Header", ["id"] = "Route" },
            (find.RouteParameters ?? []).ToDictionary(parameter => parameter.Name, parameter => parameter.BindingSource, StringComparer.Ordinal));
    }

    /// <summary>The reproducer's controller deriving from another base: the base's declaration inside the namespace, and the line the controller derives from it with.</summary>
    private static string ControllersWith(string baseBlock, string derives) => $$"""
        Imports Microsoft.AspNetCore.Mvc

        Namespace VbWeb
        {{baseBlock}}

            <Route("api/vbtools")>
            Public Class VbToolsController
                {{derives}}
            End Class
        End Namespace
        """;

    /// <summary>
    ///     The reproducer tree: the web project and its controllers. A case appends types inside
    ///     the namespace with <paramref name="extraTypes" />, or brings its own controllers with
    ///     <paramref name="controllers" />.
    /// </summary>
    private sealed class VbWebFixture : TempTree
    {
        public VbWebFixture(string extraTypes = "", string? controllers = null) : base("issue170")
        {
            File.WriteAllText(Path.Combine(Root, "VbWeb.vbproj"), VbProject);
            File.WriteAllText(Path.Combine(Root, "Controllers.vb"), controllers ?? (extraTypes.Length == 0
                ? Controllers
                : Controllers.Replace("End Namespace", extraTypes + "End Namespace", StringComparison.Ordinal)));
        }
    }
}
