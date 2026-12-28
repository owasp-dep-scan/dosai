using Depscan;
using Depscan.Tests;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #166: `methods` on an assembly takes its CLI entry points from the public-member
///     inventory. `AssemblyMemberReader` inventories only public members (the parameterless
///     type.GetMethods()/GetConstructors()/GetProperties()/GetFields()/GetEvents() calls), and
///     `BuildEntryPoints` turns every inventory row named Main or &lt;Main&gt;$ into a Cli entry point
///     with no check that the row is a method, static, or the assembly's real entry point. A
///     private Main never enters the inventory and so is missed, while an enum's literal field
///     named Main is reported with no method id, and the merged source+assembly list reports a
///     public Main twice in two id spellings. For assembly rows the entry point must come from
///     the assembly itself, so the report names the real entry point and reachability runs
///     from it; the fixtures are compiled by Roslyn with a PDB and no source beside the build
///     output, exactly the input the report scans.
/// </summary>
public sealed class Issue166CliEntryPointTests
{
    // The report's reproducer: an enum member named Main beside a private Main. On the old
    // name match the enum's literal field is the only reported entry point and it carries no
    // method id, so nothing in the call graph is reachable.
    private const string PrivateMainSource = """
        namespace App;

        public enum Screen { Main, Settings }

        internal class Program
        {
            private static void Main(string[] args)
            {
                System.Diagnostics.Process.Start(args[0]);
            }
        }
        """;

    private const string PublicMainSource = """
        namespace App;

        internal class Program
        {
            public static void Main(string[] args)
            {
                System.Diagnostics.Process.Start(args[0]);
            }
        }
        """;

    // The shape `dotnet new console` writes: top-level statements compile to a private <Main>$
    // in an internal Program class, which the public-member inventory never holds.
    private const string TopLevelSource = """
        System.Diagnostics.Process.Start(System.Console.ReadLine()!);
        """;

    [Fact]
    public void Methods_AssemblyOnlyScan_ReportsTheRealEntryPointInsteadOfPublicMembersNamedMain()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, PrivateMainSource, outputKind: OutputKind.ConsoleApplication, assemblyName: "App");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var cli = (slice.EntryPoints ?? []).Where(entryPoint => entryPoint.Kind == "Cli").ToList();

        // A Cli row must sit behind a method: the enum's literal field Screen.Main is not one,
        // and on the old name match it was reported with no method id.
        Assert.DoesNotContain(cli, entryPoint => entryPoint.MethodId is null);
        Assert.DoesNotContain(cli, entryPoint => entryPoint.ClassName == "Screen");
        var entryPoint = Assert.Single(cli, row => row.ClassName == "Program" && row.MethodName == "Main");
        Assert.Equal("App", entryPoint.Namespace);
        Assert.NotNull(entryPoint.MethodId);
        // The real entry point drives reachability; on the old name match nothing was
        // reachable because the reported entry point named no call-graph node. The report's
        // own reachability evidence is the Process.Start call at depth 1 from Main.
        Assert.Contains(slice.Reachability ?? [], facts => facts.Reachable && facts.DepthFromEntryPoint == 0 && facts.NodeId.Contains("Program.Main", StringComparison.Ordinal));
        Assert.Contains(slice.Reachability ?? [], facts => facts.Reachable && facts.DepthFromEntryPoint == 1 && facts.NodeId.Contains("Process.Start", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_AssemblyOnlyScan_TopLevelStatementsEntryPointIsReported()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, TopLevelSource, outputKind: OutputKind.ConsoleApplication, assemblyName: "App");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var cli = (slice.EntryPoints ?? []).Where(entryPoint => entryPoint.Kind == "Cli").ToList();

        // The compiler-synthesized <Main>$ is private, so the entry point must come from the
        // assembly itself; the public-member inventory never holds it and the name match
        // reported nothing.
        var entryPoint = Assert.Single(cli);
        Assert.Equal("<Main>$", entryPoint.MethodName);
        Assert.Equal("Program", entryPoint.ClassName);
        Assert.NotNull(entryPoint.MethodId);
        Assert.Contains(slice.Reachability ?? [], facts => facts.Reachable);
    }

    [Fact]
    public void Methods_MergedSourceAndAssemblyRows_NameOneEntryPointPerMain()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        var bin = System.IO.Path.Combine(fixture.Path, "bin", "Debug", "net8.0");
        Directory.CreateDirectory(bin);
        IlDataFlowParityTests.EmitAssembly(bin, PublicMainSource, outputKind: OutputKind.ConsoleApplication, assemblyName: "App");
        File.WriteAllText(System.IO.Path.Combine(fixture.Path, "App.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(System.IO.Path.Combine(fixture.Path, "Program.cs"), PublicMainSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var cli = (slice.EntryPoints ?? []).Where(entryPoint => entryPoint.Kind == "Cli").ToList();

        // A build left inside the tree joins the assembly's rows to the source rows in one
        // list; the one Main is then reported twice, once with each id spelling, unless the
        // merged rows are deduplicated.
        Assert.Single(cli, entryPoint => entryPoint.ClassName == "Program" && entryPoint.MethodName == "Main");
    }

    [Fact]
    public void Methods_AssemblyScan_LibraryMembersNamedMainAreNotEntryPoints()
    {
        // The report's class-library variant: a public static field named Main is a member of
        // the public-member inventory, but a library declares no entry point, so it must give
        // the report no Cli row at all.
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, """
            public static class Menu
            {
                public static string Main = "start";
            }
            """, assemblyName: "Menu");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var cli = (slice.EntryPoints ?? []).Where(entryPoint => entryPoint.Kind == "Cli").ToList();

        Assert.Empty(cli);
    }

    [Fact]
    public void Methods_AssemblyScan_InstanceMethodNamedMainIsNotAnEntryPoint()
    {
        // The report's Menu.Main variant beside the real entry point: the public instance
        // method named Main is a member of the inventory, but only the method the assembly
        // itself names is the entry point (issue #166).
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, """
            namespace App;

            internal class Program
            {
                private static void Main(string[] args)
                {
                    System.Diagnostics.Process.Start(args[0]);
                }
            }

            public class Menu
            {
                public void Main() { }
            }
            """, outputKind: OutputKind.ConsoleApplication, assemblyName: "App");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var cli = (slice.EntryPoints ?? []).Where(entryPoint => entryPoint.Kind == "Cli").ToList();

        var entryPoint = Assert.Single(cli, row => row.ClassName == "Program" && row.MethodName == "Main");
        Assert.Equal("App", entryPoint.Namespace);
        Assert.NotNull(entryPoint.MethodId);
        Assert.DoesNotContain(cli, row => row.ClassName == "Menu");
        Assert.DoesNotContain(cli, row => row.MethodId is null);
    }

    [Fact]
    public void Methods_AssemblyScan_PropertyAndEventNamedMainAreNotEntryPoints()
    {
        // The report: a property or an event named Main gives the same line as the field; only
        // the assembly's own entry point is one (issue #166).
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, """
            namespace App;

            internal class Program
            {
                private static void Main(string[] args)
                {
                    System.Diagnostics.Process.Start(args[0]);
                }
            }

            public class Menu
            {
                public string Main { get; set; } = "";
            }

            public class Bell
            {
                public event System.EventHandler Main;
            }
            """, outputKind: OutputKind.ConsoleApplication, assemblyName: "App");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var cli = (slice.EntryPoints ?? []).Where(entryPoint => entryPoint.Kind == "Cli").ToList();

        var entryPoint = Assert.Single(cli, row => row.ClassName == "Program" && row.MethodName == "Main");
        Assert.NotNull(entryPoint.MethodId);
        Assert.DoesNotContain(cli, row => row.ClassName is "Menu" or "Bell");
        Assert.DoesNotContain(cli, row => row.MethodId is null);
    }

    [Fact]
    public void Methods_TwoApplicationsInOneScanRoot_KeepEachEntryPoint()
    {
        // Two executables in one scan root share the dotnet new console entry-point name
        // (global-namespace Program.<Main>$); each keeps the entry point the assembly it was
        // built from names, so neither application loses its reachability start (issue #166).
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, "System.Console.WriteLine(\"first\");", outputKind: OutputKind.ConsoleApplication, assemblyName: "First");
        IlDataFlowParityTests.EmitAssembly(fixture.Path, "System.Console.WriteLine(\"second\");", outputKind: OutputKind.ConsoleApplication, assemblyName: "Second");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var cli = (slice.EntryPoints ?? []).Where(entryPoint => entryPoint.Kind == "Cli").ToList();

        Assert.Equal(2, cli.Count);
        Assert.Single(cli, row => row.MethodName == "<Main>$" && row.Path?.EndsWith("First.dll", StringComparison.Ordinal) == true);
        Assert.Single(cli, row => row.MethodName == "<Main>$" && row.Path?.EndsWith("Second.dll", StringComparison.Ordinal) == true);
        Assert.All(cli, row => Assert.NotNull(row.MethodId));
    }

    [Fact]
    public void Methods_MergedSourceAndAssemblyRows_ReportTheRealEntryPointNotTheEnumMember()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        var bin = System.IO.Path.Combine(fixture.Path, "bin", "Debug", "net8.0");
        Directory.CreateDirectory(bin);
        IlDataFlowParityTests.EmitAssembly(bin, PrivateMainSource, outputKind: OutputKind.ConsoleApplication, assemblyName: "App");
        File.WriteAllText(System.IO.Path.Combine(fixture.Path, "App.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(System.IO.Path.Combine(fixture.Path, "Program.cs"), PrivateMainSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
        var cli = (slice.EntryPoints ?? []).Where(entryPoint => entryPoint.Kind == "Cli").ToList();

        // The enum member rides beside the real entry point in the merged list on the old
        // name match; the report must hold only the real entry point, behind its method.
        Assert.DoesNotContain(cli, entryPoint => entryPoint.MethodId is null);
        var entryPoint = Assert.Single(cli, row => row.ClassName == "Program" && row.MethodName == "Main");
        Assert.Equal("App", entryPoint.Namespace);
        Assert.NotNull(entryPoint.MethodId);
    }
}
