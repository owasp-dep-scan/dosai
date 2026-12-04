using Depscan;
using Xunit;
using Xunit.Sdk;

namespace Depscan.Tests;

/// <summary>
///     Issue #146: a tree that mixes a net4x project with a netstandard or modern one binds the
///     net4x project against the root-wide base. One compilation cannot hold two framework
///     bases, so the analysis names what the reader is looking at instead of pretending: the
///     mixed-tree note says which projects bind against which base and what that costs (calls
///     the net4x build makes come back unresolved or bind an overload it does not call), and
///     the unresolved-call message names the one remedy that works there - scanning the net4x
///     project on its own, which binds its .NET Framework reference assemblies - instead of
///     advising a restore that cannot help. Scanning the project alone resolves every handler
///     call the whole-tree scan left unresolved. The net4x reference assemblies and the
///     NETStandard.Library package must be in the NuGet cache for the binding assertions.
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
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "Modern.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "C.cs", "namespace Modern { public class C { public int M() => 1; } }\n");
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
    public void Methods_MixedTree_NamesThePerProjectRemedyInTheUnresolvedCallDiagnostic()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        var root = BuildFixture(fixture);

        var result = Depscan.Dosai.GetMethodsSlice(root);

        // The net4x note names the projects, the consequence and the remedy; the unresolved-call
        // message picks the branch that names the remedy that works here, not a restore.
        Assert.Contains(result.Diagnostics ?? [], diagnostic =>
            diagnostic.Contains("1 net4x project targeting net48", StringComparison.Ordinal)
            && diagnostic.Contains("bind an overload the net4x build does not call", StringComparison.Ordinal)
            && diagnostic.Contains("scanning the project on its own", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics ?? [], diagnostic =>
            diagnostic.Contains("Semantic binding failed for", StringComparison.Ordinal)
            && diagnostic.Contains("scanning a net4x project on its own (--path the project directory)", StringComparison.Ordinal));
        var handlerRows = (result.MethodCalls ?? []).Where(call => (call.Path ?? string.Empty).Replace('\\', '/').EndsWith("Handler.cs", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(handlerRows);
        Assert.Contains(handlerRows, call => call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved);
    }

    [SkippableFact]
    public void Methods_Net4xProjectAlone_BindsWhatTheWholeTreeLeftUnresolved()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        var root = BuildFixture(fixture);

        var whole = Depscan.Dosai.GetMethodsSlice(root);
        var alone = Depscan.Dosai.GetMethodsSlice(System.IO.Path.Combine(root, "WebApp"));

        var wholeHandler = (whole.MethodCalls ?? []).Where(call => (call.Path ?? string.Empty).Replace('\\', '/').EndsWith("Handler.cs", StringComparison.Ordinal)).ToList();
        var aloneHandler = (alone.MethodCalls ?? []).Where(call => (call.Path ?? string.Empty).Replace('\\', '/').EndsWith("Handler.cs", StringComparison.Ordinal)).ToList();

        // The project's own scan binds every handler call the whole-tree scan left unresolved:
        // its .NET Framework reference assemblies are the base there.
        Assert.NotEmpty(wholeHandler.Where(call => call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved));
        Assert.DoesNotContain(aloneHandler, call => call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved);
        Assert.True(aloneHandler.Count > wholeHandler.Count);

        // The net4x project's own scan binds the params char[] overload its build declares;
        // the whole-tree scan binds whatever the root-wide base declares, which the note names
        // as the cost of the shared base.
        var aloneSplit = Assert.Single((alone.MethodCalls ?? []).Where(call => call.TargetId!.Contains(".Split(", StringComparison.Ordinal)));
        Assert.Contains("char[]", aloneSplit.TargetId, StringComparison.Ordinal);
    }
}
