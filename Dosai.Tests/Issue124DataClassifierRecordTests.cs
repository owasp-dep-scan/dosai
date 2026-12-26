using System.Text.Json;
using System.Text.Json.Serialization;
using Depscan.Model;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #124: a request type declared as a C# record was classified pii through the
///     compiler-generated EqualityContract property, whose System.Type the walk followed into
///     Type.FullName. Implicitly declared members are not request data, and framework types
///     carry no request data either: the record and the class form of the issue's
///     PaymentRequest must give only the financial entry for CardNumber, while a nested user
///     record is still walked.
/// </summary>
public sealed class Issue124DataClassifierRecordTests
{
    private static readonly string Stubs = """
using Microsoft.AspNetCore.Mvc;

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase
    {
        public virtual IActionResult Accepted() => null;
    }
    public class ControllerAttribute : System.Attribute { }
    public class ApiControllerAttribute : System.Attribute { }
    public class RouteAttribute : System.Attribute { public RouteAttribute(string template) { } }
    public class HttpPostAttribute : System.Attribute { }
    public interface IActionResult { }
}
""";

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue124-" + Guid.NewGuid().ToString("N"));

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

    private static List<string> Classifications(string requestTypes)
    {
        using var fixture = new TempDir();
        File.WriteAllText(Path.Combine(fixture.Path, "PaymentsController.cs"), $$"""
{{Stubs}}

[ApiController]
[Route("api/payments")]
public class PaymentsController : ControllerBase
{
    [HttpPost]
    public IActionResult Pay(PaymentRequest request) => Accepted();
}

{{requestTypes}}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), Roadmap.RoadmapTemporaryDirectory.JsonOptions)!;
        var service = Assert.Single(slice.Services!, existing => existing.Id == "svc:aspnetcore-mvc:<global namespace>/Payments");
        // The request type's classification is the inbound entries; the action's IActionResult
        // answer contributes its own outbound "unknown" entry beside them.
        return service.Data!
            .Where(entry => entry.Flow == "inbound")
            .Select(entry => entry.Classification)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    [Fact]
    public void RecordForm_GivesOnlyTheFinancialEntry()
    {
        var classifications = Classifications("public record PaymentRequest(string CardNumber, decimal Amount);");
        Assert.Equal(["financial"], classifications);
    }

    [Fact]
    public void ClassForm_GivesOnlyTheFinancialEntry()
    {
        var classifications = Classifications("""
public class PaymentRequest
{
    public string CardNumber { get; set; }
    public decimal Amount { get; set; }
}
""");
        Assert.Equal(["financial"], classifications);
    }

    [Fact]
    public void NestedRecordMembers_AreStillWalked()
    {
        // The nested record's health member must still be reached; a pii entry here could only
        // come from the outer record's EqualityContract, which is what the fix removes.
        var classifications = Classifications("""
public record PaymentRequest(string CardNumber, MedicalInfo Medical);
public record MedicalInfo(string Diagnosis);
""");
        Assert.Equal(["financial", "health"], classifications);
    }

    [Fact]
    public void SourceTypesUnderFrameworkNamedNamespaces_AreStillWalked()
    {
        // Application code may live under a Microsoft.* or System.* namespace (eShopOnWeb's
        // Microsoft.eShopWeb.PublicApi.AuthenticateRequest); only metadata types of the
        // runtime are skipped.
        var classifications = Classifications("""
public record PaymentRequest(string CardNumber, Microsoft.Shop.Api.Login Login, System.Shop.Contact Contact);
namespace Microsoft.Shop.Api { public class Login { public string Password { get; set; } } }
namespace System.Shop { public class Contact { public string Email { get; set; } } }
""");
        Assert.Equal(["credential", "financial", "pii"], classifications);
    }

    [Fact]
    public void FrameworkGenerics_AreWalkedThroughTheirTypeArguments()
    {
        // Task<T> and List<T> are framework types whose own members are skipped, but the data
        // they carry is the type argument: an async action's answer and a collection body keep
        // their classification.
        using var fixture = new TempDir();
        File.WriteAllText(Path.Combine(fixture.Path, "UsersController.cs"), $$"""
{{Stubs}}

[ApiController]
[Route("api/users")]
public class UsersController : ControllerBase
{
    [HttpPost]
    public System.Threading.Tasks.Task<UserDto> Bulk(System.Collections.Generic.List<UserDto> users) => null;
}

public class UserDto
{
    public string Email { get; set; }
    public string CardNumber { get; set; }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), Roadmap.RoadmapTemporaryDirectory.JsonOptions)!;
        var service = Assert.Single(slice.Services!, existing => existing.Id == "svc:aspnetcore-mvc:<global namespace>/Users");
        foreach (var flow in new[] { "inbound", "outbound" })
        {
            var classifications = service.Data!.Where(entry => entry.Flow == flow).Select(entry => entry.Classification).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(["financial", "pii"], classifications);
        }
    }
}
