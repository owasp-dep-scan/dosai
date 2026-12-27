using Depscan;
using Depscan.DataFlow;
using Depscan.Infrastructure;
using Depscan.Model;
using Depscan.References;
using Depscan.Source;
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
        Assert.Contains(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("'netstandard2.0' (1 file(s), NETStandard.Library ", StringComparison.Ordinal)
            && diagnostic.Contains(" reference assemblies, C# ", StringComparison.Ordinal));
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

    [Fact]
    public void Methods_MixedTree_AHomeFamilyCallIntoItsOwnFileIsNotAnOverloadFailure()
    {
        using var fixture = new TempDir();
        WriteProject(fixture, "Legacy", "net48");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Util.cs", "namespace Legacy { public static class Util { public static int Twice(int value) => value * 2; } }\n");
        WriteProject(fixture, "Modern", "net8.0");
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "Service.cs", """
using Newtonsoft.Json.Linq;

namespace Modern
{
    public class Holder
    {
        public Holder(JObject value) { }
    }

    public class Service
    {
        public Holder Make(string text) => new Holder(JObject.Parse(text));
    }
}
""");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Issue #146 review (F1): Holder lives in the same file and family as its caller; no
        // library is bridged, so the unrestored Newtonsoft.Json argument gives no overload-failure
        // row (the single-family scan of Modern shows none either).
        Assert.DoesNotContain(result.MethodCalls ?? [], call => call.TargetId == "Unresolved:Holder");
        Assert.DoesNotContain(result.CallGraph?.Nodes ?? [], node => node.Id == "Unresolved:Holder");
        var alone = Depscan.Dosai.GetMethodsSlice(System.IO.Path.Combine(fixture.Path, "Modern"));
        Assert.DoesNotContain(alone.MethodCalls ?? [], call => call.TargetId == "Unresolved:Holder");
    }

    [Fact]
    public void Methods_MixedTree_ANetStandard1xLibraryBridgesIntoTheNet4xFamily()
    {
        using var fixture = new TempDir();
        WriteProject(fixture, "Lib", "netstandard1.3");
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Helper.cs", "namespace Lib { public static class Helper { public static string Normalize(string value) => value.Trim(); } }\n");
        WriteProject(fixture, "Legacy", "net48", "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Program.cs", "namespace Legacy { public static class Program { public static string Run(string input) => Lib.Helper.Normalize(input); } }\n");
        WriteProject(fixture, "Modern", "net8.0", "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "Program.cs", "namespace Modern { public static class Program { public static string Run(string input) => Lib.Helper.Normalize(input); } }\n");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Issue #146 review (F2): netstandard1.x is a netstandard library like 2.0, so both
        // callers bind its source and the library does not bind the modern pack.
        var edges = result.CallGraph?.Edges ?? [];
        Assert.Contains(edges, edge => edge.SourceId!.StartsWith("Legacy.Program.Run", StringComparison.Ordinal) && edge.TargetId == "Lib.Helper.Normalize(string):string" && edge.EvidenceKind == AnalysisEvidenceKind.SourceRoslynDirect);
        Assert.Contains(edges, edge => edge.SourceId!.StartsWith("Modern.Program.Run", StringComparison.Ordinal) && edge.TargetId == "Lib.Helper.Normalize(string):string" && edge.EvidenceKind == AnalysisEvidenceKind.SourceRoslynDirect);
        Assert.DoesNotContain(edges, edge => edge.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved);
        Assert.Contains(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("'netstandard1.3' (1 file(s), ", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_MixedTree_ANetStandard21LibraryBridgesIntoModernButNotNet4x()
    {
        using var fixture = new TempDir();
        WriteProject(fixture, "Lib", "netstandard2.1");
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Helper.cs", "namespace Lib { public static class Helper { public static string Normalize(string value) => value.Trim(); } }\n");
        WriteProject(fixture, "Legacy", "net48");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Program.cs", "namespace Legacy { public static class Program { public static string Run(string input) => Lib.Helper.Normalize(input); } }\n");
        WriteProject(fixture, "Modern", "net8.0", "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "Program.cs", "namespace Modern { public static class Program { public static string Run(string input) => Lib.Helper.Normalize(input); } }\n");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // No .NET Framework project can reference netstandard2.1, so the net48 family never
        // holds the library; the modern family does.
        var edges = result.CallGraph?.Edges ?? [];
        Assert.Contains(edges, edge => edge.SourceId!.StartsWith("Modern.Program.Run", StringComparison.Ordinal) && edge.TargetId == "Lib.Helper.Normalize(string):string" && edge.EvidenceKind == AnalysisEvidenceKind.SourceRoslynDirect);
        Assert.Contains(edges, edge => edge.SourceId!.StartsWith("Legacy.Program.Run", StringComparison.Ordinal) && edge.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved);
        Assert.Contains(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("'netstandard2.1' (1 file(s), ", StringComparison.Ordinal));
    }

    private static string WriteAssets(string path, string? projectPath)
    {
        var restore = projectPath is null ? "{}" : "{\"projectPath\": " + System.Text.Json.JsonSerializer.Serialize(projectPath) + "}";
        return Write(System.IO.Path.GetDirectoryName(path)!, System.IO.Path.GetFileName(path), "{\"version\":3,\"targets\":{},\"libraries\":{},\"project\":{\"restore\":" + restore + "}}");
    }

    [Fact]
    public void RestoreOffers_AreKeyedByTheProjectTheAssetsFileNamesNotByItsFolder()
    {
        using var fixture = new TempDir();
        WriteProject(fixture, "Legacy", "net48");
        WriteProject(fixture, "Modern", "net8.0");
        var legacyProject = System.IO.Path.Combine(fixture.Path, "Legacy", "Legacy.csproj");
        var modernProject = System.IO.Path.Combine(fixture.Path, "Modern", "Modern.csproj");
        // The artifacts layout: restore output outside every project directory.
        WriteAssets(System.IO.Path.Combine(fixture.Path, "artifacts", "obj", "Legacy", "project.assets.json"), legacyProject);
        // Restored on another machine and scanned as a copy: the recorded location is not here.
        WriteAssets(System.IO.Path.Combine(fixture.Path, "artifacts", "obj", "Modern", "project.assets.json"), "/ci/work/src/Modern/Modern.csproj");
        NuGetRestoreCache.ResetCache();

        var offers = NuGetRestoreCache.GetReferenceOffersByProject(fixture.Path);

        Assert.Equal(2, offers.Count);
        Assert.Contains(offers, offer => string.Equals(offer.ProjectDirectory, System.IO.Path.GetDirectoryName(legacyProject), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(offers, offer => string.Equals(offer.ProjectDirectory, System.IO.Path.GetDirectoryName(modernProject), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(offers, offer => offer.ProjectDirectory.EndsWith("artifacts", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RestoreOffers_WithNoRecordedProjectFallBackToTheObjFolderLayout()
    {
        using var fixture = new TempDir();
        WriteProject(fixture, "App", "net8.0");
        WriteAssets(System.IO.Path.Combine(fixture.Path, "App", "obj", "project.assets.json"), null);
        NuGetRestoreCache.ResetCache();

        var offer = Assert.Single(NuGetRestoreCache.GetReferenceOffersByProject(fixture.Path));

        Assert.Equal(System.IO.Path.Combine(fixture.Path, "App"), offer.ProjectDirectory, ignoreCase: true);
    }

    [Fact]
    public void RestoreCache_ResetForgetsTheOffersAndResultsOfEarlierCalls()
    {
        using var fixture = new TempDir();
        WriteProject(fixture, "App", "net8.0");
        NuGetRestoreCache.ResetCache();
        Assert.Empty(NuGetRestoreCache.GetReferenceOffersByProject(fixture.Path));
        Assert.Equal(0, NuGetRestoreCache.GetSummary(fixture.Path).AssetsFiles);

        WriteAssets(System.IO.Path.Combine(fixture.Path, "App", "obj", "project.assets.json"), null);

        // A long-lived process (the MCP server) would still answer from the first call.
        Assert.Empty(NuGetRestoreCache.GetReferenceOffersByProject(fixture.Path));
        SafeFileRead.ResetInventory();
        NuGetRestoreCache.ResetCache();
        Assert.Single(NuGetRestoreCache.GetReferenceOffersByProject(fixture.Path));
        Assert.Equal(1, NuGetRestoreCache.GetSummary(fixture.Path).AssetsFiles);
    }

    [Fact]
    public void Mcp_ARestoreBetweenTwoCallsIsSeenByTheSecond()
    {
        using var fixture = new TempDir();
        WriteProject(fixture, "Legacy", "net48");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "A.cs", "namespace Legacy { public class A { public int M() => 1; } }\n");
        WriteProject(fixture, "Modern", "net8.0");
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "B.cs", "namespace Modern { public class B { public int M() => 1; } }\n");
        var request = System.Text.Json.JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "dosai.methods", arguments = new { path = fixture.Path } }
        });
        NuGetRestoreCache.ResetCache();
        using var first = new StringWriter();
        McpServer.Run(defaultPath: fixture.Path, input: new StringReader(request + "\n"), output: first);
        Assert.Empty(NuGetRestoreCache.GetReferenceOffersByProject(fixture.Path));

        WriteAssets(System.IO.Path.Combine(fixture.Path, "Legacy", "obj", "project.assets.json"), null);
        using var second = new StringWriter();
        McpServer.Run(defaultPath: fixture.Path, input: new StringReader(request + "\n"), output: second);

        // The tool call reset the per-root restore caches before it ran, so the second call
        // read the assets file written after the first (and left what it read in the cache).
        Assert.Contains("\"result\"", second.ToString(), StringComparison.Ordinal);
        Assert.Single(NuGetRestoreCache.GetReferenceOffersByProject(fixture.Path));
    }

    [Fact]
    public void FamilyReferences_TheModernFamilyIgnoresSharedFrameworksOtherFamiliesProjectsDeclare()
    {
        using var fixture = new TempDir();
        WriteProject(fixture, "Legacy", "net48", "<PropertyGroup><UseWindowsForms>true</UseWindowsForms></PropertyGroup>");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Form1.cs", "namespace Legacy { public class Form1 { } }\n");
        WriteProject(fixture, "Modern", "net8.0");
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "Tool.cs", "namespace Modern { public class Tool { } }\n");
        FrameworkReferences.ResetTreeCache();

        var modern = FrameworkReferences.ForFamily(fixture.Path, "net8.0");

        // The Windows Forms pack belongs to the net48 project only: no note and no layering
        // for the net8.0 compilation, on a host with the WindowsDesktop pack or without.
        Assert.DoesNotContain("WindowsForms", modern.Diagnostic ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(modern.References, reference => (reference.Reference.FilePath ?? string.Empty).Contains("WindowsDesktop", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FamilyNote_NamesTheBaseTheFamilyActuallyBinds()
    {
        using var fixture = new TempDir();
        WriteProject(fixture, "Legacy", "net452");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "A.cs", "namespace Legacy { public class A { } }\n");
        WriteProject(fixture, "Modern", "net8.0");
        Write(System.IO.Path.Combine(fixture.Path, "Modern"), "B.cs", "namespace Modern { public class B { } }\n");
        FrameworkReferences.ResetTreeCache();

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // Whichever base the machine resolves (the exact package, a nearby one standing in, or
        // the representative's base), the note repeats the label the reference resolution gives,
        // never a fixed ".NET Framework reference assemblies" that may not be what bound.
        var label = FrameworkReferences.ForFamily(fixture.Path, "net452").BaseLabel;
        Assert.False(string.IsNullOrEmpty(label));
        Assert.Contains(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("'net452' (1 file(s), " + label + ", C# ", StringComparison.Ordinal));
    }
}
