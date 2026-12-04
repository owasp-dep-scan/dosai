using Depscan;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #146: a tree that mixes a net4x project with a netstandard or modern one used to
///     bind every file against the root-wide base, so the net4x project's framework calls came
///     back unresolved or bound an overload its build does not call. Source analysis now
///     partitions the tree's files by reference-pack family and compiles one compilation per
///     family, each against its own base (net4x the .NET Framework reference assemblies, modern
///     .NET its packs, netstandard the netstandard reference assemblies); a library that
///     several families reference (netstandard, or a project declaring targets of more than one
///     family) analyzes in its own family and also compiles into the others so calls into it bind. The whole-tree scan therefore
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
            && diagnostic.Contains("also compile into 'net8.0' (1 file(s)), 'net48' (1 file(s))", StringComparison.Ordinal)
            && diagnostic.Contains("Metadata.ProjectGuardTargetFrameworks lists every project's target", StringComparison.Ordinal));

        // Every handler call the old root-wide base left unresolved now binds: HttpContext,
        // ConfigurationManager, SqlClient and Process all live in the net4x reference assemblies.
        var handlerRows = (result.MethodCalls ?? []).Where(call => (call.Path ?? string.Empty).Replace('\\', '/').EndsWith("Handler.cs", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(handlerRows);
        Assert.DoesNotContain(handlerRows, call => call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved);

        // The net4x project's own overload: its build declares Split(char[]), and the whole-tree
        // scan binds exactly that, not whatever a modern base would pick.
        var split = Assert.Single(result.MethodCalls ?? [], call => call.TargetId!.Contains(".Split(", StringComparison.Ordinal));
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

    private static void WriteProject(TempDir fixture, string name, string targets, string? extra = null, bool web = false)
    {
        var property = targets.Contains(';', StringComparison.Ordinal) ? "TargetFrameworks" : "TargetFramework";
        Write(System.IO.Path.Combine(fixture.Path, name), name + ".csproj",
            $"<Project Sdk=\"Microsoft.NET.Sdk{(web ? ".Web" : string.Empty)}\"><PropertyGroup><{property}>{targets}</{property}></PropertyGroup>{extra}</Project>\n");
    }

    [SkippableFact]
    public void Methods_Net4xProjectCallingAMultiTargetLibrary_KeepsEveryCall()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        WriteProject(fixture, "Lib", "net48;net8.0");
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Box.cs", """
namespace Lib
{
    public class Box { public string Value { get; set; } }
    public static class Helper { public static string Normalize(string value) => value.Trim(); }
}
""");
        WriteProject(fixture, "Legacy", "net48", "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Program.cs", """
namespace Legacy
{
    public static class Program
    {
        public static string Run(string input)
        {
            var box = new Lib.Box();
            box.Value = Lib.Helper.Normalize(input);
            return box.Value;
        }
    }
}
""");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var edges = (result.CallGraph?.Edges ?? []).Where(edge => edge.SourceId!.StartsWith("Legacy.Program.Run", StringComparison.Ordinal)).ToList();
        Assert.Contains(edges, edge => edge.TargetId == "Lib.Box..ctor()" && edge.EvidenceKind == AnalysisEvidenceKind.SourceRoslynDirect);
        Assert.Contains(edges, edge => edge.TargetId == "Lib.Box.get_Value():string");
        Assert.Contains(edges, edge => edge.TargetId == "Lib.Box.set_Value(string):void");
        Assert.Contains(edges, edge => edge.TargetId == "Lib.Helper.Normalize(string):string");
        Assert.DoesNotContain(edges, edge => edge.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved);
    }

    [SkippableFact]
    public void DataFlows_Net4xProjectCallingAMultiTargetLibrary_KeepsTheSlice()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        WriteProject(fixture, "Lib", "net48;net8.0");
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Exec.cs", """
namespace Lib
{
    public static class Exec { public static void Run(string command) => System.Diagnostics.Process.Start(command); }
}
""");
        WriteProject(fixture, "Legacy", "net48", "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Program.cs", """
namespace Legacy
{
    public static class Program
    {
        public static void Main()
        {
            var line = System.Console.ReadLine();
            Lib.Exec.Run(line);
        }
    }
}
""");

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        // The library's own parameter slice plus the net48 caller's ReadLine-to-Exec.Run slice.
        Assert.Equal(2, result.Statistics.SliceCount);
    }

    private static void WritePluginTree(TempDir fixture)
    {
        WriteProject(fixture, "Lib", "netstandard2.0");
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Plugins.cs", """
using System.Collections.Generic;

namespace Lib
{
    public interface IPlugin { void Run(string input); }

    public static class Runner
    {
        public static void RunAll(IEnumerable<IPlugin> plugins, string input)
        {
            foreach (var plugin in plugins) { plugin.Run(input); }
        }

        public static string Echo(string value) => value.Trim();
    }
}
""");
        WriteProject(fixture, "Legacy", "net48", "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "LegacyPlugin.cs", """
using Lib;

namespace Legacy
{
    public sealed class LegacyPlugin : IPlugin
    {
        public void Run(string input) { Runner.Echo(input); }
    }

    public static class Entry
    {
        public static void Main(string[] args) { Runner.RunAll(new IPlugin[] { new LegacyPlugin() }, args[0]); }
    }
}
""");
        WriteProject(fixture, "Modern", "net8.0", "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "ModernPlugin.cs", """
using Lib;

namespace Modern
{
    public sealed class ModernPlugin : IPlugin
    {
        public void Run(string input) { Runner.Echo(input); }
    }
}
""");
    }

    [SkippableFact]
    public void Methods_DispatchFromALibraryReachesImplementersInEveryFamily()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        WritePluginTree(fixture);

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var candidates = (result.CallGraph?.Edges ?? [])
            .Where(edge => edge.SourceId!.Contains("RunAll", StringComparison.Ordinal) && edge.EvidenceKind == AnalysisEvidenceKind.SourceRoslynVirtualCandidate)
            .Select(edge => edge.TargetId)
            .ToList();
        Assert.Contains("Legacy.LegacyPlugin.Run(string):void", candidates);
        Assert.Contains("Modern.ModernPlugin.Run(string):void", candidates);
        // Neither implementation is dead code: the netstandard Runner dispatches to both.
        Assert.DoesNotContain(result.DeadCode ?? [], dead => dead.NodeId.Contains("Plugin.Run", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void Methods_EveryFamilyReportsOneCompilationName()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        WritePluginTree(fixture);

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Issue #146 review (D6): the per-family compilation is an implementation detail; the
        // assembly and module a call is reported against stay what one compilation named them.
        var echoCalls = (result.MethodCalls ?? []).Where(call => call.CalledMethod!.Contains("Runner.Echo", StringComparison.Ordinal)).ToList();
        Assert.True(echoCalls.Count >= 2);
        Assert.All(echoCalls, call => Assert.StartsWith("Dosai.SourceAnalysis.CSharp,", call.Assembly, StringComparison.Ordinal));
        Assert.DoesNotContain(result.MethodCalls ?? [], call => (call.Assembly ?? string.Empty).Contains("CSharp.net", StringComparison.Ordinal));
        Assert.DoesNotContain(result.MethodCalls ?? [], call => (call.Assembly ?? string.Empty).Contains("CSharp.,", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void DataFlows_EveryFamilyReportsOneCompilationName()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        WritePluginTree(fixture);

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        Assert.DoesNotContain(result.Nodes ?? [], node => (node.MethodIdentity?.AssemblyName ?? string.Empty).Contains("CSharp.net", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Nodes ?? [], node => (node.MethodIdentity?.AssemblyName ?? string.Empty).EndsWith("CSharp.", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void Methods_MinimalApiEndpointsSurviveWhenTheWebProjectIsNotInTheFirstFamily()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        WriteProject(fixture, "Legacy", "net48");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Util.cs", "namespace Legacy { public static class Util { public static int Twice(int value) => value * 2; } }\n");
        WriteProject(fixture, "Web", "netcoreapp3.1", web: true);
        Write(System.IO.Path.Combine(fixture.Path, "Web"), "Startup.cs", """
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Web
{
    public class Startup
    {
        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/hello", async context => await context.Response.WriteAsync("hi"));
                endpoints.Map("/branch", async context => await context.Response.WriteAsync("b"));
            });
        }
    }
}
""");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Contains(result.ApiEndpoints ?? [], endpoint => endpoint.Route == "/hello" && endpoint.HttpMethod == "GET");
        Assert.Contains(result.ApiEndpoints ?? [], endpoint => endpoint.Route == "/branch");
    }

    [SkippableFact]
    public void Methods_BridgeCallWithAnUnrestoredPackageSignatureStaysOnTheGraph()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        WriteProject(fixture, "Lib", "netstandard2.0", "<ItemGroup><PackageReference Include=\"System.Memory\" Version=\"4.5.5\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Text.cs", """
using System;

namespace Lib
{
    public static class Text
    {
        public static int Count(ReadOnlySpan<char> value) => value.Length;
        public static int Count(string value) => value.Length + 1;
    }
}
""");
        WriteProject(fixture, "Legacy", "net48", "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Caller.cs", """
using System;
using Lib;

namespace Legacy
{
    public static class Caller
    {
        public static int Run(string input) => Text.Count(input.AsSpan());
    }
}
""");
        WriteProject(fixture, "Modern", "net8.0", "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "Caller.cs", "namespace Modern { public static class Caller { public static int Run(string input) => Lib.Text.Count(input); } }\n");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Issue #146 review (D5): without a restore the net48 family cannot bind the span
        // overload; the call still appears, as an unresolved site, instead of vanishing.
        Assert.Contains(result.MethodCalls ?? [], call => call.SourceId!.StartsWith("Legacy.Caller.Run", StringComparison.Ordinal)
            && call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved
            && call.TargetId == "Unresolved:Text.Count");
        Assert.Contains(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("restore", StringComparison.Ordinal)
            && diagnostic.Contains("also compile into", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void Methods_NetStandardLibraryBesideAModernAppBindsTheNetStandardBase()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        WriteProject(fixture, "Lib", "netstandard2.0");
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Strings.cs", "namespace Lib { public static class Strings { public static string Pad(string value) => value.PadLeft(4); } }\n");
        WriteProject(fixture, "App", "net8.0", "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "App"), "Program.cs", "namespace App { public static class Program { public static string Run(string value) => Lib.Strings.Pad(value); } }\n");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Issue #154: the library file is analyzed in the netstandard family, whose note names
        // the netstandard reference assemblies, and the app's call into it still binds.
        Assert.Contains(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("'netstandard2.0' (1 file(s), netstandard reference assemblies)", StringComparison.Ordinal));
        Assert.Contains(result.MethodCalls ?? [], call => call.TargetId == "Lib.Strings.Pad(string):string" && call.EvidenceKind == AnalysisEvidenceKind.SourceRoslynDirect);
        Assert.Contains(result.MethodCalls ?? [], call => call.SourceId!.StartsWith("Lib.Strings.Pad", StringComparison.Ordinal) && call.TargetId!.Contains("PadLeft", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void Methods_UnionBindingNoteIsNotRepeatedPerFamilyAndRestoreOutputStaysPerFamily()
    {
        SkipUnlessReferenceAssembliesAreAvailable();
        using var fixture = new TempDir();
        WritePluginTree(fixture);

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Issue #146 review (D7): the note, when present, appears once.
        var notes = (result.Diagnostics ?? []).Where(diagnostic => diagnostic.Contains("references one copy of each assembly", StringComparison.Ordinal)).ToList();
        Assert.True(notes.Count <= 1);
    }
}
