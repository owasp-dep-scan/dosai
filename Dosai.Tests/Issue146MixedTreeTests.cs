using Depscan;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #146: a tree that mixes a net4x project with a netstandard or modern one used to
///     bind every file against the root-wide base, so the net4x project's framework calls came
///     back unresolved or bound an overload its build does not call. Source analysis now
///     partitions the tree's files by reference-pack family and compiles one compilation per
///     family, each against its own base (net4x the .NET Framework reference assemblies, modern
///     .NET its packs); netstandard files analyze with the most modern family present and also
///     compile into every other family so calls into them bind. The whole-tree scan therefore
///     binds what previously needed scanning the net4x project alone. The net4x reference
///     assemblies and the NETStandard.Library package must be in the NuGet cache for the
///     binding assertions.
/// </summary>
public class Issue146MixedTreeTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue146-" + Guid.NewGuid().ToString("N"));

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static string Write(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string NuGetCache() =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    private const string HandlerSource = """
using System.Configuration;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Web;

namespace WebApp
{
    public class Handler : IHttpHandler
    {
        public bool IsReusable => true;

        public void ProcessRequest(HttpContext context)
        {
            var name = context.Request.QueryString["name"];
            var cs = ConfigurationManager.ConnectionStrings["db"].ConnectionString;
            using (var connection = new SqlConnection(cs))
            {
                var command = new SqlCommand("select * from users where name = '" + name + "'", connection);
                command.ExecuteReader();
            }

            Process.Start("cmd.exe", "/c " + HttpContext.Current.Request.Form["cmd"]);
            context.Response.Write(name);
        }
    }
}
""";

    private const string SplitterSource = """
namespace WebApp
{
    public class Splitter
    {
        public string[] Run(string input)
        {
            return input.Split(';');
        }
    }
}
""";

    private const string BridgeSource = """
namespace Bridge
{
    public class Validator
    {
        public bool IsValid(string value) => value.Length > 0;
    }
}
""";

    private const string Net4xCallsBridgeSource = """
namespace WebApp
{
    public class EntryCheck
    {
        public bool Check(string value) => new Bridge.Validator().IsValid(value);
    }
}
""";

    private const string ModernCallsBridgeSource = """
namespace Modern;

public class Screening
{
    public bool Check(string value) => new Bridge.Validator().IsValid(value);
}
""";

    private static string BuildFixture(TempDir fixture)
    {
        Write(System.IO.Path.Combine(fixture.Path, "WebApp"), "WebApp.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net48</TargetFramework>
    <OutputType>Library</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="System.Web" />
    <Reference Include="System.Configuration" />
    <Reference Include="System.Data" />
  </ItemGroup>
</Project>
""");
        Write(System.IO.Path.Combine(fixture.Path, "WebApp"), "Handler.cs", HandlerSource);
        Write(System.IO.Path.Combine(fixture.Path, "WebApp"), "Splitter.cs", SplitterSource);
        Write(System.IO.Path.Combine(fixture.Path, "WebApp"), "EntryCheck.cs", Net4xCallsBridgeSource);
        Write(System.IO.Path.Combine(fixture.Path, "Bridge"), "Bridge.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Bridge"), "Validator.cs", BridgeSource);
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "Modern.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "Screening.cs", ModernCallsBridgeSource);
        return fixture.Path;
    }

    private static void SkipUnlessReferenceAssembliesAreAvailable()
    {
        var net48Pack = FrameworkReferences.ResolveNetFrameworkReferenceAssemblies(
            "microsoft.netframework.referenceassemblies.net48", new FrameworkPreprocessorDefines.FrameworkVersion(4, 8, 0), [NuGetCache()]);
        Skip.If(net48Pack is null, "microsoft.netframework.referenceassemblies.net48 is not in the NuGet cache");
        Skip.If(FrameworkReferences.ResolveNetStandardReferenceAssemblies([NuGetCache()]) is null, "netstandard.library is not in the NuGet cache");
    }

    [SkippableFact]
    public void Methods_MixedTree_BindsTheNet4xProjectAgainstItsOwnBase()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        var root = BuildFixture(fixture);

        var result = Depscan.Dosai.GetMethodsSlice(root);

        // The per-family note names the families and where the netstandard files compile.
        Assert.Contains(result.Diagnostics ?? [], diagnostic =>
            diagnostic.Contains("source analysis compiles each against its own base", StringComparison.Ordinal)
            && diagnostic.Contains("'net8.0'", StringComparison.Ordinal)
            && diagnostic.Contains("'net48'", StringComparison.Ordinal)
            && diagnostic.Contains("compile into 'net48'", StringComparison.Ordinal)
            && diagnostic.Contains("Metadata.ProjectGuardTargetFrameworks lists every project's target", StringComparison.Ordinal));

        // Every handler call the old root-wide base left unresolved now binds: HttpContext,
        // ConfigurationManager, SqlClient and Process all live in the net4x reference assemblies.
        var handlerRows = (result.MethodCalls ?? []).Where(call => (call.Path ?? string.Empty).Replace('\\', '/').EndsWith("Handler.cs", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(handlerRows);
        Assert.DoesNotContain(handlerRows, call => call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved);

        // The net4x project's own overload: its build declares Split(char[]), and the whole-tree
        // scan binds exactly that, not whatever a modern base would pick.
        var split = Assert.Single((result.MethodCalls ?? []).Where(call => call.TargetId!.Contains(".Split(", StringComparison.Ordinal)));
        Assert.Contains("char[]", split.TargetId, StringComparison.Ordinal);
    }

    [SkippableFact]
    public void Methods_MixedTree_BindsLikeTheNet4xProjectScannedAlone()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        var root = BuildFixture(fixture);

        var whole = Depscan.Dosai.GetMethodsSlice(root);
        var alone = Depscan.Dosai.GetMethodsSlice(System.IO.Path.Combine(root, "WebApp"));

        static List<string> HandlerTargets(MethodsSlice slice) =>
            (slice.MethodCalls ?? [])
                .Where(call => (call.Path ?? string.Empty).Replace('\\', '/').EndsWith("Handler.cs", StringComparison.Ordinal))
                .Select(call => call.TargetId ?? string.Empty)
                .Order(StringComparer.Ordinal)
                .ToList();

        // The whole-tree scan and the project's own scan bind the same handler calls: the
        // net4x family compiles against the same base either way, which is the fix (the
        // whole-tree scan used to leave four of these unresolved).
        var wholeTargets = HandlerTargets(whole);
        var aloneTargets = HandlerTargets(alone);
        Assert.NotEmpty(aloneTargets);
        Assert.Equal(aloneTargets, wholeTargets);
    }

    [SkippableFact]
    public void Methods_MixedTree_BindsCallsIntoTheNetStandardBridgeFromBothFamilies()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        var root = BuildFixture(fixture);

        var result = Depscan.Dosai.GetMethodsSlice(root);

        // The bridge library's source compiles into both families, so the net48 project's call
        // and the net8.0 project's call both bind its source symbol; neither is unresolved, and
        // the bridge file's own inventory declares the target they name.
        var bridgeCalls = (result.MethodCalls ?? []).Where(call => call.TargetId!.Contains("Bridge.Validator.IsValid", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, bridgeCalls.Count);
        Assert.DoesNotContain(bridgeCalls, call => call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved);
        Assert.Contains((result.Methods ?? []), method => method.Name == "IsValid" && (method.FileName ?? string.Empty).EndsWith("Validator.cs", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void DataFlows_MixedTree_BindsTheNet4xSink()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        var root = BuildFixture(fixture);

        var result = DataFlowAnalyzer.Analyze(root);

        // The SQL sinks under the SqlClient calls the net4x build makes bind through the net4x
        // family (the SqlCommand constructor argument and ExecuteReader), so the flows appear
        // in the whole-tree scan instead of vanishing as unresolved calls.
        var sqlSlices = (result.Slices ?? []).Where(slice => slice.SinkCategory == "sql").ToList();
        Assert.NotEmpty(sqlSlices);
        Assert.Contains(sqlSlices, slice => (slice.Summary ?? string.Empty).Contains("ExecuteReader", StringComparison.Ordinal));
    }
}
