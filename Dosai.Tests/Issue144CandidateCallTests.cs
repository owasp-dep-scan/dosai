using Depscan;
using Depscan.Crypto;
using Depscan.DataFlow;
using Depscan.Model;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #144: a call whose target Roslyn knows but which does not bind cleanly (an argument
///     that does not bind, a late-bound <c>dynamic</c> call, an ambiguous or inaccessible
///     target) used to leave no row at all. The called method then showed up in
///     <c>DeadCode</c>, the package it lives in fell back to the dependency-only fallback,
///     <c>dataflows</c> lost the sink and <c>crypto</c> lost its argument checks. Such a call is
///     now kept as a <c>SourceCandidate</c> row built from Roslyn's candidate symbols, a call
///     whose member is missing on a resolved receiver is kept as <c>SourceUnresolved</c>, and
///     a candidate of any such call is never reported as dead code. The poisoned argument is
///     <c>AppJson.Default...</c>, a property the System.Text.Json source generator adds and
///     Dosai never sees, exactly as in the issue. Fixtures are temporary directories that need
///     no restore.
/// </summary>
public class Issue144CandidateCallTests
{
    private const string Poison = "AppJson.Default.Order.Type.Name";

    private const string NetProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>disable</Nullable>
  </PropertyGroup>
</Project>
""";

    private const string JsonContext = """
public record Order(int Id);

[System.Text.Json.Serialization.JsonSerializable(typeof(Order))]
public partial class AppJson : System.Text.Json.Serialization.JsonSerializerContext;
""";

    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue144-" + Guid.NewGuid().ToString("N"));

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

    private static void Write(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(System.IO.Path.Combine(directory, name), content);
    }

    /// <summary>The 1-based line of the first line of <paramref name="source" /> that contains <paramref name="marker" />.</summary>
    private static int LineOf(string source, string marker)
    {
        var lines = source.Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            if (lines[index].Contains(marker, StringComparison.Ordinal))
            {
                return index + 1;
            }
        }

        throw new InvalidOperationException($"marker '{marker}' not found");
    }

    private static bool IsCandidate(MethodCalls call) => call.EvidenceKind is AnalysisEvidenceKind.SourceCandidate or AnalysisEvidenceKind.SourceRoslynVirtualCandidate;

    private const string IssueProgram = """
using System;
using System.Diagnostics;
using System.Security.Cryptography;

public static class Program
{
    public static void Main()
    {
        Log(AppJson.Default.Order.Type.Name);
        Process.Start(AppJson.Default.Order.Type.Name, Console.ReadLine());
        Rfc2898DeriveBytes.Pbkdf2(AppJson.Default.Order.Type.Name, new byte[16], 1000, HashAlgorithmName.SHA1, 32);
    }

    private static void Log(string text) => Console.WriteLine(text);
}
""";

    private static void WriteIssueTree(string root)
    {
        Write(root, "Repro.csproj", NetProject);
        Write(root, "Json.cs", JsonContext);
        Write(root, "Program.cs", IssueProgram);
    }

    [Fact]
    public void Methods_CallWithAnArgumentThatDoesNotBind_IsKeptAsSourceCandidate()
    {
        using var fixture = new TempDir();
        WriteIssueTree(fixture.Path);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var calls = slice.MethodCalls!.Where(call => call.FileName == "Program.cs").ToList();

        var log = Assert.Single(calls, call => call.LineNumber == LineOf(IssueProgram, "Log(AppJson"));
        Assert.True(IsCandidate(log));
        Assert.Equal("Program.Log(string):void", log.TargetId);
        Assert.Equal("Program.Main():void", log.SourceId);

        // Of the seven Process.Start overloads, only Start(string, string) takes two arguments
        // whose second is a string: the bound arguments narrow the candidates.
        var start = Assert.Single(calls, call => IsCandidate(call) && call.LineNumber == LineOf(IssueProgram, "Process.Start("));
        Assert.Equal("System.Diagnostics.Process.Start(string,string):System.Diagnostics.Process", start.TargetId);

        var pbkdf2 = Assert.Single(calls, call => IsCandidate(call) && call.LineNumber == LineOf(IssueProgram, "Pbkdf2("));
        Assert.StartsWith("System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(", pbkdf2.TargetId, StringComparison.Ordinal);

        Assert.DoesNotContain(slice.DeadCode!, entry => entry.NodeId == "Program.Log(string):void");
        Assert.Contains(slice.Diagnostics!, diagnostic => diagnostic.Contains("SourceCandidate", StringComparison.Ordinal) && diagnostic.Contains("OverloadResolutionFailure 3", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_CandidateRowIntoAPackage_CreditsThePackageWithHighConfidence()
    {
        using var fixture = new TempDir();
        var root = fixture.Path;
        var assetDirectory = System.IO.Path.Combine(root, "pkgs", "fake.json", "1.0.0", "lib", "net11.0");
        Directory.CreateDirectory(assetDirectory);
        global::Dosai.Tests.EmitFixture.Emit(assetDirectory, "Fake.Json", """
namespace Fake.Json
{
    public static class JsonConvert
    {
        public static string SerializeObject(object value) => string.Empty;
        public static string SerializeObject(object value, int formatting) => string.Empty;
    }
}
""", "Fake.Json.cs");
        var project = System.IO.Path.Combine(root, "App");
        Write(project, "App.csproj", NetProject.Replace("</Project>", "  <ItemGroup><PackageReference Include=\"Fake.Json\" Version=\"1.0.0\" /></ItemGroup>\n</Project>", StringComparison.Ordinal));
        Write(project, "Json.cs", JsonContext);
        const string program = """
public static class Program
{
    public static void Main()
    {
        Fake.Json.JsonConvert.SerializeObject(AppJson.Default.Order.Type.Name);
    }
}
""";
        Write(project, "Program.cs", program);
        var packages = (System.IO.Path.Combine(root, "pkgs") + System.IO.Path.DirectorySeparatorChar).Replace("\\", "\\\\", StringComparison.Ordinal);
        Write(System.IO.Path.Combine(project, "obj"), "project.assets.json", $$"""
{
  "version": 3,
  "targets": { "net11.0": { "Fake.Json/1.0.0": { "type": "package", "compile": { "lib/net11.0/Fake.Json.dll": {} } } } },
  "libraries": { "Fake.Json/1.0.0": { "type": "package", "path": "fake.json/1.0.0" } },
  "packageFolders": { "{{packages}}": {} },
  "project": { "restore": { "projectPath": "{{System.IO.Path.Combine(project, "App.csproj").Replace("\\", "\\\\", StringComparison.Ordinal)}}" }, "frameworks": { "net11.0": {} } }
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(root);

        var call = Assert.Single(slice.MethodCalls!, call => call.FileName == "Program.cs" && call.LineNumber == LineOf(program, "SerializeObject"));
        Assert.True(IsCandidate(call));
        Assert.Equal("Fake.Json.JsonConvert.SerializeObject(object):string", call.TargetId);
        Assert.Equal("pkg:nuget/Fake.Json@1.0.0", call.Purl);
        var reachability = Assert.Single(slice.PackageReachability!, package => package.Purl == "pkg:nuget/Fake.Json@1.0.0");
        Assert.Equal("ExternalCallGraphNode", reachability.ReachabilityKind);
        Assert.Equal("High", reachability.Confidence);
    }

    [Fact]
    public void Methods_CandidatesFromTwoAssemblies_RecordNoMemberTargetAndNoPurl()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        const string program = """
using System;
using System.Linq;

public static class Program
{
    public static void Main()
    {
        _ = new[] { "a" }.Contains(AppJson.Default.Order.Type.Name);
    }
}
""";
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // MemoryExtensions.Contains (the span overloads) and Enumerable.Contains live in two
        // assemblies, and the build binds the span one: neither may be picked.
        var call = Assert.Single(slice.MethodCalls!, call => call.FileName == "Program.cs" && call.LineNumber == LineOf(program, "Contains("));
        Assert.True(IsCandidate(call));
        Assert.Equal("Candidates:Contains", call.TargetId);
        Assert.Null(call.Purl);
        Assert.True(string.IsNullOrEmpty(call.Assembly));
        Assert.Contains(slice.CallGraph!.Nodes, node => node.Id == "Candidates:Contains");
    }

    private const string ShapesProgram = """
using System;
using System.Linq;

public class Base { public Base(string s) { } }
public class ViaBase : Base { public ViaBase() : base(AppJson.Default.Order.Type.Name) { } }
public class ViaThis { public ViaThis() : this(AppJson.Default.Order.Type.Name) { } public ViaThis(string s) { } }
public class Primary() : Base(AppJson.Default.Order.Type.Name);

public static class Program
{
    public static void Main(string[] args)
    {
        Base targetTyped = new(AppJson.Default.Order.Type.Name);
        _ = new ViaBase();
        _ = new ViaThis();
        _ = new Primary();
        string s = args[0];
        _ = s?.Insert(0, AppJson.Default.Order.Type.Name);
        _ = new[] { 1 }.Select(x => AppJson.Default.Order.Type.Name).ToList();
        Action<string> act = OnlyViaDelegate;
        act(AppJson.Default.Order.Type.Name);
    }

    private static void OnlyViaDelegate(string text) => Console.WriteLine(text);
}
""";

    [Fact]
    public void Methods_ConstructorInitializersTargetTypedNewConditionalAccessAndDelegateCalls_KeepTheirRows()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", ShapesProgram);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var candidates = slice.MethodCalls!.Where(call => call.FileName == "Program.cs" && IsCandidate(call)).ToList();

        Assert.Contains(candidates, call => call.LineNumber == LineOf(ShapesProgram, ": base(") && call.TargetId == "Base..ctor(string)" && call.SourceId == "ViaBase..ctor()");
        Assert.Contains(candidates, call => call.LineNumber == LineOf(ShapesProgram, ": this(") && call.TargetId == "ViaThis..ctor(string)" && call.SourceId == "ViaThis..ctor()");
        Assert.Contains(candidates, call => call.LineNumber == LineOf(ShapesProgram, "class Primary") && call.TargetId == "Base..ctor(string)" && call.SourceId == "Primary..ctor()");
        Assert.Contains(candidates, call => call.LineNumber == LineOf(ShapesProgram, "targetTyped") && call.TargetId == "Base..ctor(string)" && call.CallType == CallType.ConstructorCall);
        Assert.Contains(candidates, call => call.LineNumber == LineOf(ShapesProgram, "s?.Insert") && call.TargetId == "string.Insert(int,string):string");
        Assert.Contains(candidates, call => call.LineNumber == LineOf(ShapesProgram, "act(") && call.TargetId!.StartsWith("System.Action<T>.Invoke(", StringComparison.Ordinal));

        // The call that fails is Select; the ToList on its failed result is a consequence and
        // gets no row of its own. A generic method's id carries its arity marker (issue #164).
        var selectLine = LineOf(ShapesProgram, ".Select(");
        Assert.Contains(candidates, call => call.LineNumber == selectLine && call.TargetId!.StartsWith("System.Linq.Enumerable.Select`2(", StringComparison.Ordinal));
        Assert.DoesNotContain(slice.MethodCalls!, call => call.LineNumber == selectLine && call.TargetId!.StartsWith("Unresolved:", StringComparison.Ordinal));

        Assert.DoesNotContain(slice.DeadCode!, entry => entry.NodeId is "Base..ctor(string)" or "ViaThis..ctor(string)");
    }

    [Fact]
    public void Methods_MemberMissingOnAResolvedReceiver_IsKeptAsSourceUnresolved()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "App.csproj", NetProject);
        const string program = """
using System.Data;
using Dapper;

public static class Program
{
    public static void Main()
    {
        Report(null!);
    }

    private static void Report(IDbConnection connection)
    {
        connection.Query<int>("select Id from Orders");
    }
}
""";
        Write(fixture.Path, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var call = Assert.Single(slice.MethodCalls!, call => call.LineNumber == LineOf(program, "connection.Query"));
        Assert.Equal(AnalysisEvidenceKind.SourceUnresolved, call.EvidenceKind);
        Assert.Equal("Unresolved:connection.Query", call.TargetId);
        // Dosai does not guess a package from the file's using directives.
        Assert.Null(call.Namespace);
        Assert.Null(call.Purl);
        Assert.DoesNotContain(call.Evidence, evidence => evidence.Description!.Contains("target assembly was not available", StringComparison.Ordinal));
    }

    private const string DynamicProgram = """
using System;
using System.Diagnostics;

public static class Program
{
    public static void Main()
    {
        dynamic d = Console.ReadLine();
        OnlyCalledDynamically(d);
        Process.Start(d);
        d.Frobnicate();
    }

    private static void OnlyCalledDynamically(string text) => Console.WriteLine(text);
}
""";

    [Fact]
    public void Methods_DynamicCalls_KeepTheirCandidatesAndNameTheMemberOnADynamicReceiver()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "App.csproj", NetProject);
        Write(fixture.Path, "Program.cs", DynamicProgram);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var calls = slice.MethodCalls!.Where(call => call.FileName == "Program.cs").ToList();

        Assert.Contains(calls, call => IsCandidate(call) && call.LineNumber == LineOf(DynamicProgram, "OnlyCalledDynamically(d)") && call.TargetId == "Program.OnlyCalledDynamically(string):void");
        // Only Start(string) and Start(ProcessStartInfo) take one argument; the runtime picks
        // between them, so both are kept.
        var startLine = LineOf(DynamicProgram, "Process.Start(d)");
        Assert.Contains(calls, call => IsCandidate(call) && call.LineNumber == startLine && call.TargetId == "System.Diagnostics.Process.Start(string):System.Diagnostics.Process");
        Assert.Contains(calls, call => IsCandidate(call) && call.LineNumber == startLine && call.TargetId == "System.Diagnostics.Process.Start(System.Diagnostics.ProcessStartInfo):System.Diagnostics.Process");
        Assert.Contains(calls, call => IsCandidate(call) && call.LineNumber == LineOf(DynamicProgram, "d.Frobnicate") && call.TargetId == "Dynamic:Frobnicate" && call.Purl is null);
        Assert.DoesNotContain(slice.DeadCode!, entry => entry.NodeId == "Program.OnlyCalledDynamically(string):void");
    }

    [Fact]
    public void Methods_ProjectorDispatchingThroughDynamic_ReachesEveryWhenOverload()
    {
        // The projector shape of modular-monolith-with-ddd: Project hands the event to the
        // When overload that matches its runtime type.
        using var fixture = new TempDir();
        Write(fixture.Path, "App.csproj", NetProject);
        Write(fixture.Path, "Program.cs", """
using System.Threading.Tasks;

public interface IDomainEvent { }
public sealed class OrderCreated : IDomainEvent { }
public sealed class OrderPaid : IDomainEvent { }
public sealed class OrderCancelled : IDomainEvent { }

public sealed class OrderProjector
{
    public async Task Project(IDomainEvent @event)
    {
        await When((dynamic)@event);
    }

    private Task When(OrderCreated created) => Task.CompletedTask;
    private Task When(OrderPaid paid) => Task.CompletedTask;
    private Task When(OrderCancelled cancelled) => Task.CompletedTask;
}

public static class Program
{
    public static async Task Main()
    {
        await new OrderProjector().Project(new OrderPaid());
    }
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        string[] overloads =
        [
            "OrderProjector.When(OrderCreated):System.Threading.Tasks.Task",
            "OrderProjector.When(OrderPaid):System.Threading.Tasks.Task",
            "OrderProjector.When(OrderCancelled):System.Threading.Tasks.Task"
        ];
        foreach (var overload in overloads)
        {
            Assert.Contains(slice.MethodCalls!, call => IsCandidate(call) && call.SourceId!.StartsWith("OrderProjector.Project(", StringComparison.Ordinal) && call.TargetId == overload);
            Assert.True(Assert.Single(slice.Reachability!, facts => facts.NodeId == overload).Reachable, overload);
            Assert.DoesNotContain(slice.DeadCode!, entry => entry.NodeId == overload);
        }
    }

    [Fact]
    public void Methods_SameTypeDeclaredInTwoProjects_KeepsEachMainsCallsAndReportsNeitherHelperDead()
    {
        using var fixture = new TempDir();
        foreach (var project in new[] { "A", "B" })
        {
            var directory = System.IO.Path.Combine(fixture.Path, project);
            Write(directory, project + ".csproj", NetProject);
            Write(directory, "Helpers.cs", $$"""
namespace Tools;
public static class Helpers
{
    public static void Log(string text) => System.Console.WriteLine("{{project}} " + text);
    public static void Run(string command) => System.Diagnostics.Process.Start(command);
}
""");
            Write(directory, "Program.cs", """
namespace Tools;
public static class Program
{
    public static void Main()
    {
        Helpers.Log("start");
        Helpers.Run(System.Console.ReadLine());
    }
}
""");
        }

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        foreach (var project in new[] { "A", "B" })
        {
            Assert.Contains(slice.MethodCalls!, call => IsCandidate(call) && call.Path!.StartsWith(project, StringComparison.Ordinal) && call.LineNumber == 6 && call.TargetId == "Tools.Helpers.Log(string):void");
            Assert.Contains(slice.MethodCalls!, call => IsCandidate(call) && call.Path!.StartsWith(project, StringComparison.Ordinal) && call.LineNumber == 7 && call.TargetId == "Tools.Helpers.Run(string):void");
        }

        Assert.DoesNotContain(slice.DeadCode!, entry => entry.NodeId is "Tools.Helpers.Log(string):void" or "Tools.Helpers.Run(string):void");
    }

    [Fact]
    public void Methods_InternalTypeGrantedThroughInternalsVisibleTo_IsACandidateAndNotBlamedOnAMissingAssembly()
    {
        using var fixture = new TempDir();
        var app = System.IO.Path.Combine(fixture.Path, "App");
        var lib = System.IO.Path.Combine(app, "lib");
        Directory.CreateDirectory(lib);
        global::Dosai.Tests.EmitFixture.Emit(lib, "Lib", """
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("App")]
namespace Vendor
{
    internal static class Secret { public static void Run(string command) => System.Diagnostics.Process.Start(command); }
    internal static class Sealed { internal static void Run(string command) => System.Diagnostics.Process.Start(command); }
    public static class Open
    {
        public static void Run(string command) => System.Diagnostics.Process.Start(command);
        internal static void Hidden(string command) => System.Diagnostics.Process.Start(command);
    }
}
""", "Lib.cs");
        Write(app, "App.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Lib"><HintPath>lib/Lib.dll</HintPath></Reference>
  </ItemGroup>
</Project>
""");
        const string program = """
public static class Program
{
    public static void Main()
    {
        Vendor.Secret.Run(System.Console.ReadLine());
        Vendor.Open.Run(System.Console.ReadLine());
        Vendor.Open.Hidden(System.Console.ReadLine());
        Vendor.Sealed.Run(System.Console.ReadLine());
    }
}
""";
        Write(app, "Program.cs", program);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var calls = slice.MethodCalls!.Where(call => call.FileName == "Program.cs").ToList();

        Assert.Contains(calls, call => IsCandidate(call) && call.LineNumber == LineOf(program, "Secret.Run") && call.TargetId == "Vendor.Secret.Run(string):void");
        Assert.Contains(calls, call => call.LineNumber == LineOf(program, "Open.Run") && call.TargetId == "Vendor.Open.Run(string):void");
        // An internal member of a public metadata type is not imported at all, so Roslyn names
        // no candidate: the call is kept as unresolved, without blaming a missing assembly.
        var hidden = Assert.Single(calls, call => call.LineNumber == LineOf(program, "Open.Hidden") && call.TargetId!.Contains("Hidden", StringComparison.Ordinal));
        Assert.DoesNotContain(hidden.Evidence, evidence => evidence.Description!.Contains("target assembly was not available", StringComparison.Ordinal));
        // The issue's own shape: an internal member of an internal type. The type is found but
        // inaccessible, and its internal member is not imported.
        Assert.Single(calls, call => call.LineNumber == LineOf(program, "Sealed.Run") && call.TargetId == "Unresolved:Vendor.Sealed.Run");
        Assert.DoesNotContain(calls.SelectMany(call => call.Evidence), evidence => evidence.Description!.Contains("target assembly was not available", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_CandidateRows_AreIdenticalForEveryWorkerCount()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", ShapesProgram);
        Write(fixture.Path, "Issue.cs", IssueProgram.Replace("class Program", "class IssueProgram", StringComparison.Ordinal).Replace("void Main()", "void Run()", StringComparison.Ordinal));
        Write(fixture.Path, "Dynamic.cs", DynamicProgram.Replace("class Program", "class DynamicProgram", StringComparison.Ordinal).Replace("void Main()", "void Run()", StringComparison.Ordinal));
        var previous = Depscan.Dosai.MaxSymbolAnalysisWorkers;
        try
        {
            var outputs = new List<string>();
            foreach (var workers in new[] { 1, 8 })
            {
                Depscan.Dosai.MaxSymbolAnalysisWorkers = workers;
                var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
                outputs.Add(string.Join('\n', slice.MethodCalls!.Select(call => $"{call.FileName}:{call.LineNumber}:{call.ColumnNumber} {call.EvidenceKind} {call.SourceId} -> {call.TargetId}"))
                    + "\n" + string.Join('\n', slice.DeadCode!.Select(entry => entry.NodeId))
                    + "\n" + string.Join('\n', slice.Diagnostics!));
            }

            Assert.Contains("SourceCandidate", outputs[0], StringComparison.Ordinal);
            Assert.Equal(outputs[0], outputs[1]);
        }
        finally
        {
            Depscan.Dosai.MaxSymbolAnalysisWorkers = previous;
        }
    }

    [Fact]
    public void DataFlows_SinkCallThatDoesNotBind_KeepsItsSlice()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Repro.csproj", NetProject);
        Write(fixture.Path, "Json.cs", JsonContext);
        Write(fixture.Path, "Program.cs", """
using System;
using System.Diagnostics;

public static class Program
{
    public static void Main()
    {
        Process.Start(AppJson.Default.Order.Type.Name, Console.ReadLine());
    }
}
""");

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        Assert.Contains(result.Slices, slice => slice.SinkCategory == "command");
    }

    [Fact]
    public void DataFlows_LateBoundSinkCall_KeepsItsSlice()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "App.csproj", NetProject);
        Write(fixture.Path, "Program.cs", """
using System;
using System.Diagnostics;

public static class Program
{
    public static void Main()
    {
        dynamic d = Console.ReadLine();
        Process.Start(d);
    }
}
""");

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        Assert.Contains(result.Slices, slice => slice.SinkCategory == "command");
    }

    [Fact]
    public void Crypto_Pbkdf2CallThatDoesNotBind_KeepsItsArgumentFindings()
    {
        using var fixture = new TempDir();
        WriteIssueTree(fixture.Path);

        var result = CryptoAnalyzer.Analyze(fixture.Path);

        Assert.Contains(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-LOW-PBKDF2-ITERATIONS");
        Assert.Contains(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-WEAK-KDF-PRF");
    }

    [Fact]
    public void Crypto_LateBoundPbkdf2Call_KeepsItsArgumentFindings()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "App.csproj", NetProject);
        Write(fixture.Path, "Program.cs", """
using System;
using System.Security.Cryptography;

public static class Program
{
    public static void Main()
    {
        dynamic d = Console.ReadLine();
        Rfc2898DeriveBytes.Pbkdf2(d, new byte[16], 1000, HashAlgorithmName.SHA1, 32);
    }
}
""");

        var result = CryptoAnalyzer.Analyze(fixture.Path);

        Assert.Contains(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-LOW-PBKDF2-ITERATIONS");
        Assert.Contains(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-WEAK-KDF-PRF");
    }

    [Fact]
    public void Crypto_SelectsTheSameSourceFilesAsMethodsAndDataFlows()
    {
        // Committed generator output (`*.g.cs`) is skipped by methods and dataflows; crypto
        // compiled it, so the three commands analyzed different file sets of one tree.
        using var fixture = new TempDir();
        Write(fixture.Path, "App.csproj", NetProject);
        Write(fixture.Path, "Program.cs", """
public static class Program
{
    public static void Main() { }
}
""");
        Write(System.IO.Path.Combine(fixture.Path, "Generated"), "Hashing.g.cs", """
public static class GeneratedHashing
{
    public static byte[] Digest(byte[] data) => System.Security.Cryptography.MD5.HashData(data);
}
""");

        var crypto = CryptoAnalyzer.Analyze(fixture.Path);
        var methods = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.DoesNotContain(methods.Methods!, method => method.ClassName == "GeneratedHashing");
        Assert.DoesNotContain(crypto.Findings, finding => (finding.Location.FileName ?? string.Empty).EndsWith(".g.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(crypto.Assets, asset => (asset.Location.FileName ?? string.Empty).EndsWith(".g.cs", StringComparison.Ordinal));
    }
}
