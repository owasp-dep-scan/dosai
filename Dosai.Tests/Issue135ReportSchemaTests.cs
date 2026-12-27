using System.Text.Json.Nodes;
using Depscan.DataFlow;
using Depscan.Reports;
using Json.Schema;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #135: a JSON Schema for the 5.x methods and dataflows reports, checked in under
///     schema/ so a consumer such as dep-scan can validate the reports it reads and test its
///     adapter against the schema. One test regenerates both files from the result types (the
///     generator runs with the same serializer options the writers use) and fails when the
///     checked-in copy differs. The other validates the methods and dataflows output of every
///     Dosai.TestData fixture and of the issue-140 and issue-173 reproducers against the
///     schemas; DOSAI_SCHEMA_VALIDATE_METHODS and DOSAI_SCHEMA_VALIDATE_DATAFLOWS name report
///     files to validate as well, which is how CI checks the ./Dosai smoke outputs.
/// </summary>
public sealed class Issue135ReportSchemaTests
{
    private static readonly string[] Reports = ["methods", "dataflows"];

    private static string CheckedInSchemaPath(string report) =>
        Path.Combine(AppContext.BaseDirectory, $"dosai-{report}-5.2.0.schema.json");

    [Fact]
    public void CheckedInSchemas_MatchWhatTheGeneratorProduces()
    {
        var mismatches = new List<string>();
        foreach (var report in Reports)
        {
            // Line endings follow the platform's writer and the checkout's settings; the
            // content is what must match.
            var generated = ReportSchema.GenerateText(report).ReplaceLineEndings("\n");
            var checkedIn = File.ReadAllText(CheckedInSchemaPath(report)).ReplaceLineEndings("\n");
            if (!string.Equals(generated, checkedIn, StringComparison.Ordinal))
            {
                mismatches.Add(report);
            }
        }

        Assert.True(mismatches.Count == 0,
            "The checked-in schemas are out of date with the result types. Regenerate them with: " +
            string.Join(" ", mismatches.Select(report => $"dotnet run --project ./Dosai/Dosai.csproj -- schema --report {report} --o schema/dosai-{report}-5.2.0.schema.json")));
    }

    public static TheoryData<string> Fixtures()
    {
        var fixtures = new TheoryData<string>();
        foreach (var extension in new[] { "*.cs", "*.vb", "*.fs", "*.fsx", "*.r", "*.rmd" })
        {
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, extension, SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
            {
                fixtures.Add(Path.GetFileName(file));
            }
        }

        return fixtures;
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void TestDataFixture_ReportsValidateAgainstTheSchemas(string fixture)
    {
        var path = Path.Combine(AppContext.BaseDirectory, fixture);
        Assert.True(Validate(ReportSchemaKind.Methods, Depscan.Dosai.GetMethods(path)), $"{fixture} methods");
        Assert.True(Validate(ReportSchemaKind.DataFlows, DataFlowAnalyzer.GetDataFlows(path, patternPacks: "all")), $"{fixture} dataflows");
    }

    [Fact]
    public void MinimalApiReproducer_ReportsValidateAgainstTheSchemas()
    {
        using var fixture = new Issue140MinimalApiRouteAttributionTests.MinimalApiFixture(Issue140MinimalApiRouteAttributionTests.PlainProgram, emitBuild: true);
        Assert.True(Validate(ReportSchemaKind.Methods, Depscan.Dosai.GetMethods(fixture.Path)), "minimal-api methods");
        Assert.True(Validate(ReportSchemaKind.DataFlows, DataFlowAnalyzer.GetDataFlows(fixture.Path, patternPacks: "all")), "minimal-api dataflows");
    }

    [Fact]
    public void MvcTwoAppReproducer_ReportsValidateAgainstTheSchemas()
    {
        using var fixture = new Issue173ConventionalRouteScopingTests.TempDir();
        Issue173ConventionalRouteScopingTests.WriteApp(fixture, "Shop", Issue173ConventionalRouteScopingTests.MapDefaultRegistration,
            Issue173ConventionalRouteScopingTests.RoutedHome.Replace("%ROUTE%", "shop", StringComparison.Ordinal), "CatalogController");
        Issue173ConventionalRouteScopingTests.WriteApp(fixture, "Admin", Issue173ConventionalRouteScopingTests.AdminRegistration,
            Issue173ConventionalRouteScopingTests.RoutedHome.Replace("%ROUTE%", "panel", StringComparison.Ordinal), "UsersController");
        Assert.True(Validate(ReportSchemaKind.Methods, Depscan.Dosai.GetMethods(fixture.Path)), "two-app methods");
        Assert.True(Validate(ReportSchemaKind.DataFlows, DataFlowAnalyzer.GetDataFlows(fixture.Path, patternPacks: "all")), "two-app dataflows");
    }

    [Fact]
    public void EnvironmentNamedReports_ValidateAgainstTheSchemas()
    {
        foreach (var (variable, kind) in new[]
                 {
                     ("DOSAI_SCHEMA_VALIDATE_METHODS", ReportSchemaKind.Methods),
                     ("DOSAI_SCHEMA_VALIDATE_DATAFLOWS", ReportSchemaKind.DataFlows)
                 })
        {
            var files = (Environment.GetEnvironmentVariable(variable) ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var file in files)
            {
                // A corpus report can hold more characters than File.ReadAllText can return
                // (its StringBuilder overflows past int.MaxValue), so parse the stream.
                using var stream = File.OpenRead(file);
                Assert.True(Validate(kind, ParseReport(stream)), $"{variable}={file}");
            }
        }
    }

    [Fact]
    public void AReportOfAnotherSchemaMajor_IsRejected()
    {
        // The control the other validation tests hang on: the schema must be able to say no.
        var report = JsonNode.Parse(Depscan.Dosai.GetMethods(Path.Combine(AppContext.BaseDirectory, "HelloWorld.cs")))!;
        report["Metadata"]!["SchemaVersion"] = "6.0.0";
        var schema = JsonSchema.FromText(File.ReadAllText(CheckedInSchemaPath("methods")));
        var results = schema.Evaluate(report, new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.False(results.IsValid);
    }

    private static JsonNode ParseReport(string json) => JsonNode.Parse(json) ?? throw new Xunit.Sdk.XunitException("The report parsed to JSON null.");

    private static JsonNode ParseReport(Stream stream) => JsonNode.Parse(stream) ?? throw new Xunit.Sdk.XunitException("The report parsed to JSON null.");

    private static bool Validate(ReportSchemaKind kind, string reportJson) => Validate(kind, ParseReport(reportJson));

    private static bool Validate(ReportSchemaKind kind, JsonNode report)
    {
        var schema = JsonSchema.FromText(File.ReadAllText(CheckedInSchemaPath(kind == ReportSchemaKind.Methods ? "methods" : "dataflows")));
        var results = schema.Evaluate(report, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (results.IsValid)
        {
            return true;
        }

        Assert.Fail(string.Join(Environment.NewLine, results.Details
            .Where(detail => detail.HasErrors)
            .Select(detail => $"{string.Join("/", detail.InstanceLocation)}: {string.Join("; ", detail.Errors!.Select(error => $"{error.Key} {error.Value}"))}")));
        return false;
    }

    private enum ReportSchemaKind
    {
        Methods,
        DataFlows
    }
}
