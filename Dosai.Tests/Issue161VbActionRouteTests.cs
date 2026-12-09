using System.Text.Json;
using Depscan;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #161: a Visual Basic controller's endpoints were reported one row per routing
///     attribute of each action, without the class's route prefix or its Authorize, so paths
///     came out null or template-only and AuthorizationRequired was null, instead of the
///     combined authorized endpoints ASP.NET Core builds. The expected rows here are what
///     ASP.NET Core 11.0.0 itself maps for the same two controllers, checked by running them:
///     the reproducer's OrdersController gives GET /api/Orders, GET /api/Orders/{id} and one
///     POST /api/Orders/bulk (the verb grouped with its Route), all authorized by the class;
///     ReportsController gives a bare action under the class route (ANY /reports/Daily), one
///     GET and one POST /reports/Accepting/accept for
///     <c>AcceptVerbs("GET", "POST", Route:="accept")</c>, GET /reports/Named for
///     <c>HttpGet(Name:="GetNamed")</c> (the Name argument is no route template) and
///     ANY /reports/Bulk2/bulk2 for <c>RouteAttribute("bulk2")</c> (the Attribute suffix
///     spelled out), all authorized by the class. A third controller pins the case-insensitive
///     Visual Basic spellings (route:="audit" combines with the class route, roles:="Managers"
///     reaches the rows' Roles) and a Nothing named argument reading as no value, each checked
///     by running the same controller: ASP.NET maps GET and POST /api/Staff/audit with the
///     Managers role and one GET /api/Staff/special for the action whose
///     <c>HttpGet(Name:=Nothing)</c> names nothing. The fixture is the issue's reproducer
///     tree: bare .vb files with no project file, so the Visual Basic compilation binds no
///     ASP.NET reference and the MVC provider's answer for unbound attributes must still
///     carry every shape above.
/// </summary>
public sealed class Issue161VbActionRouteTests
{
    private const string OrdersController = """
Imports Microsoft.AspNetCore.Authorization
Imports Microsoft.AspNetCore.Mvc

<Route("api/[controller]")>
<Authorize>
Public Class OrdersController
    Inherits ControllerBase

    <HttpGet>
    Public Function List() As IActionResult
        Return Ok()
    End Function

    <HttpGet("{id}")>
    Public Function One(id As Integer) As IActionResult
        Return Ok()
    End Function

    <HttpPost>
    <Route("bulk")>
    Public Function Bulk() As IActionResult
        Return Ok()
    End Function
End Class
""";

    private const string ReportsController = """
Imports Microsoft.AspNetCore.Authorization
Imports Microsoft.AspNetCore.Mvc

<Route("reports/[action]")>
<Authorize>
Public Class ReportsController
    Inherits ControllerBase

    Public Function Daily() As IActionResult
        Return Ok()
    End Function

    <AcceptVerbs("GET", "POST", Route:="accept")>
    Public Function Accepting() As IActionResult
        Return Ok()
    End Function

    <HttpGet(Name:="GetNamed")>
    Public Function Named() As IActionResult
        Return Ok()
    End Function

    <RouteAttribute("bulk2")>
    Public Function Bulk2() As IActionResult
        Return Ok()
    End Function
End Class
""";

    private const string StaffController = """
Imports Microsoft.AspNetCore.Authorization
Imports Microsoft.AspNetCore.Mvc

<Route("api/[controller]")>
<Authorize(roles:="Managers")>
Public Class StaffController
    Inherits ControllerBase

    <AcceptVerbs("GET", "POST", route:="audit")>
    Public Function Audit() As IActionResult
        Return Ok()
    End Function

    <HttpGet(Name:=Nothing)>
    <Route("special")>
    Public Function Mixed() As IActionResult
        Return Ok()
    End Function
End Class
""";

    /// <summary>The endpoint rows of one controller, in the report's own "verb path class.method" form.</summary>
    private static List<string> ControllerRows(string path, string className)
    {
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(path), Roadmap.RoadmapTemporaryDirectory.JsonOptions)!;
        return (slice.ApiEndpoints ?? [])
            .Where(endpoint => endpoint.ClassName == className)
            .Select(endpoint => $"{endpoint.HttpMethod} {endpoint.Path} {endpoint.ClassName}.{endpoint.MethodName}")
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static void AssertRows(List<string> actual, params string[] expected) =>
        Assert.True(expected.Order(StringComparer.Ordinal).SequenceEqual(actual, StringComparer.Ordinal),
            $"expected [{string.Join(" | ", expected.Order(StringComparer.Ordinal))}] got [{string.Join(" | ", actual)}]");

    [Fact]
    public void ReproducerActions_MapOneRowPerVerbUnderTheClassRoute()
    {
        // ASP.NET maps GET /api/Orders, GET /api/Orders/{id} and one POST /api/Orders/bulk;
        // the verb attribute groups with the action's Route instead of yielding a second row,
        // and the class route prefixes every path.
        using var fixture = new BareVbTreeFixture();

        AssertRows(ControllerRows(fixture.Path, "OrdersController"),
            "GET /api/Orders OrdersController.List",
            "GET /api/Orders/{id} OrdersController.One",
            "POST /api/Orders/bulk OrdersController.Bulk");
    }

    [Fact]
    public void ReproducerActions_CarryTheClassAuthorization()
    {
        // All three endpoints have the authorization of the class (the issue's own check),
        // which reads the class-level <Authorize>, not only the method's own attributes.
        using var fixture = new BareVbTreeFixture();
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), Roadmap.RoadmapTemporaryDirectory.JsonOptions)!;
        var rows = (slice.ApiEndpoints ?? []).Where(endpoint => endpoint.ClassName == "OrdersController").ToList();

        Assert.Equal(3, rows.Count);
        Assert.All(rows, endpoint => Assert.True(endpoint.AuthorizationRequired, $"{endpoint.MethodName} lost the class Authorize"));
    }

    [Fact]
    public void AcceptVerbsRouteTemplate_CombinesWithTheClassRoute()
    {
        // ASP.NET maps GET and POST /reports/Accepting/accept for
        // <AcceptVerbs("GET", "POST", Route:="accept")> under <Route("reports/[action]")>:
        // one row per verb, the Route named argument combined with the class route, the class
        // Authorize applied. The row the issue lost entirely comes back with its template.
        using var fixture = new BareVbTreeFixture();

        var accepting = ControllerRows(fixture.Path, "ReportsController").Where(row => row.Contains("Accepting", StringComparison.Ordinal)).ToList();
        AssertRows(accepting,
            "GET /reports/Accepting/accept ReportsController.Accepting",
            "POST /reports/Accepting/accept ReportsController.Accepting");
    }

    [Fact]
    public void NameAndSuffixForms_MapLikeAspNet()
    {
        // HttpGet(Name:="GetNamed") is no route template (GET /reports/Named), the
        // RouteAttribute("bulk2") suffix spelling keeps its row and combines with the class
        // route (ANY /reports/Bulk2/bulk2), and a bare action under the class route maps at
        // the action (ANY /reports/Daily), which the issue reported as missing entirely.
        using var fixture = new BareVbTreeFixture();

        var others = ControllerRows(fixture.Path, "ReportsController").Where(row => !row.Contains("Accepting", StringComparison.Ordinal)).ToList();
        AssertRows(others,
            "ANY /reports/Daily ReportsController.Daily",
            "GET /reports/Named ReportsController.Named",
            "ANY /reports/Bulk2/bulk2 ReportsController.Bulk2");
    }

    [Fact]
    public void LowercaseSpellings_ResolveLikeTheCanonicalOnes()
    {
        // Visual Basic named-argument spellings are case-insensitive: route:="audit" combines
        // with the class route exactly as Route:= would, and roles:="Managers" reaches the
        // rows' Roles, both on the unbound tree where the names come from the attribute's own
        // syntax. ASP.NET maps GET and POST /api/Staff/audit, authorized with the Managers
        // role, checked by running the same controller.
        using var fixture = new BareVbTreeFixture();

        AssertRows(ControllerRows(fixture.Path, "StaffController").Where(row => row.Contains("Audit", StringComparison.Ordinal)).ToList(),
            "GET /api/Staff/audit StaffController.Audit",
            "POST /api/Staff/audit StaffController.Audit");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), Roadmap.RoadmapTemporaryDirectory.JsonOptions)!;
        var audit = Assert.Single((slice.ApiEndpoints ?? []).Where(endpoint => endpoint.MethodName == "Audit" && endpoint.HttpMethod == "GET"));
        Assert.Equal(["Managers"], audit.Roles);
        Assert.True(audit.AuthorizationRequired, "Audit lost the class Authorize");
    }

    [Fact]
    public void NothingArgument_IsNoName()
    {
        // <HttpGet(Name:=Nothing)> names nothing, the way ASP.NET reads it: the verb constrains
        // the action's Route and the two attributes map one endpoint, GET /api/Staff/special.
        using var fixture = new BareVbTreeFixture();

        AssertRows(ControllerRows(fixture.Path, "StaffController").Where(row => row.Contains("Mixed", StringComparison.Ordinal)).ToList(),
            "GET /api/Staff/special StaffController.Mixed");
    }

    /// <summary>The issue's reproducer tree: the controllers alone, no project file, nothing to build.</summary>
    private sealed class BareVbTreeFixture : IDisposable
    {
        public BareVbTreeFixture()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue161-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(System.IO.Path.Combine(Path, "Controllers"));
            File.WriteAllText(System.IO.Path.Combine(Path, "Controllers", "OrdersController.vb"), OrdersController);
            File.WriteAllText(System.IO.Path.Combine(Path, "Controllers", "ReportsController.vb"), ReportsController);
            File.WriteAllText(System.IO.Path.Combine(Path, "Controllers", "StaffController.vb"), StaffController);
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
