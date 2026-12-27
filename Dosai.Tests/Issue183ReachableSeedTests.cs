using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #183: <c>--dependency-flows reachable</c> seeded its walk only from application
///     assemblies, so an unbuilt program (source plus a <c>packages/</c> folder) silently got
///     the <c>all</c> report, and one stray dll the classifier counted as application code
///     made it prune every body of the package the program actually calls. The walk now also
///     starts from the members the source calls and the dependency types the source pass
///     named, and when it finds nothing to start from it keeps every body but says so in
///     <c>Diagnostics</c>.
/// </summary>
public sealed class Issue183ReachableSeedTests
{
    private const string StubSource = """
        using System.Diagnostics;

        namespace FakePkg;

        public sealed class DbString
        {
            public DbString() { }
            public string Value { get; set; } = "";
        }

        public static class Orphan
        {
            public static void Run()
            {
                Process.Start(System.Console.ReadLine());
            }
        }
        """;

    private const string LegacyProject = """
        <?xml version="1.0" encoding="utf-8"?>
        <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <RootNamespace>App</RootNamespace>
            <AssemblyName>App</AssemblyName>
            <TargetFrameworkVersion>v4.8</TargetFrameworkVersion>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="FakePkg">
              <HintPath>..\packages\Fake.1.0\lib\net45\FakePkg.dll</HintPath>
            </Reference>
            <Reference Include="System" />
          </ItemGroup>
          <ItemGroup>
            <Compile Include="Program.cs" />
            <None Include="packages.config" />
          </ItemGroup>
          <Import Project="$(MSBuildToolsPath)\Microsoft.CSharp.targets" />
        </Project>
        """;

    private const string LegacyCSharp8Project = """
        <?xml version="1.0" encoding="utf-8"?>
        <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <RootNamespace>App</RootNamespace>
            <AssemblyName>App</AssemblyName>
            <TargetFrameworkVersion>v4.8</TargetFrameworkVersion>
            <LangVersion>8.0</LangVersion>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="FakePkg">
              <HintPath>..\packages\Fake.1.0\lib\net45\FakePkg.dll</HintPath>
            </Reference>
            <Reference Include="System" />
          </ItemGroup>
          <ItemGroup>
            <Compile Include="Program.cs" />
            <None Include="packages.config" />
          </ItemGroup>
          <Import Project="$(MSBuildToolsPath)\Microsoft.CSharp.targets" />
        </Project>
        """;

    private const string PackagesConfig = """
        <?xml version="1.0" encoding="utf-8"?>
        <packages>
          <package id="Fake" version="1.0" targetFramework="net48" />
        </packages>
        """;

    private const string UsingProgram = """
        using System.Diagnostics;
        using FakePkg;

        namespace App
        {
            public static class Program
            {
                public static void Main(string[] args)
                {
                    var text = new DbString { Value = args[0] };
                    Process.Start(text.Value);
                }
            }
        }
        """;

    private const string UnrelatedProgram = """
        namespace App
        {
            public static class Program
            {
                public static void Main()
                {
                    System.Console.WriteLine("x");
                }
            }
        }
        """;

    // Every member holds a flow of its own, so a slice in it says that its body was analyzed.
    private const string CalledStubSource = """
        using System;
        using System.Collections;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.Threading;
        using System.Threading.Tasks;

        namespace FakePkg;

        public sealed class DbString
        {
            public string Value { get; set; } = "";
        }

        public static class StaticCall { public static void Run() => Process.Start(Console.ReadLine()); }

        public static class Uncalled { public static void Run() => Process.Start(Console.ReadLine()); }

        public static class UnboundArgument { public static void Run(object value) => Process.Start(Console.ReadLine()); }

        public static class MethodGroup { public static void Run() => Process.Start(Console.ReadLine()); }

        public static class Extension { public static void Launch(this string text) => Process.Start(Console.ReadLine()); }

        public static class StaticField { public static readonly Process Value = Process.Start(Console.ReadLine()); }

        public static class StoredField
        {
            public static Process Value;
            public static void Store() => Value = Process.Start(Console.ReadLine());
        }

        public static class Accessors
        {
            public static Process Current { get => Process.Start(Console.ReadLine()); set => Process.Start(Console.ReadLine()); }
            public static Process Assigned { get => Process.Start(Console.ReadLine()); set => Process.Start(Console.ReadLine()); }
            public static event Action Changed { add => Process.Start(Console.ReadLine()); remove => Process.Start(Console.ReadLine()); }
        }

        public interface IRunner { void Run(); }

        public static class Runners
        {
            public static IRunner Create() => new FromFactory();
            public static void Make<T>() where T : IRunner, new() => new T().Run();
            public static void Make(Type type) => ((IRunner)Activator.CreateInstance(type)).Run();
        }

        internal sealed class FromFactory : IRunner { public void Run() => Process.Start(Console.ReadLine()); }

        public sealed class TypeArgument : IRunner { public void Run() => Process.Start(Console.ReadLine()); }

        public sealed class TypeOf : IRunner { public void Run() => Process.Start(Console.ReadLine()); }

        public class Constructed { public Constructed() => Process.Start(Console.ReadLine()); }

        public abstract class Base { protected Base(int size = 0) => Process.Start(Console.ReadLine()); }

        public class Outer<T> { public sealed class Nested { public void Run() => Process.Start(Console.ReadLine()); } }

        public class Amount
        {
            public static Amount operator +(Amount left, Amount right)
            {
                Process.Start(Console.ReadLine());
                return left;
            }
        }

        public sealed class Disposed : IDisposable { public void Dispose() => Process.Start(Console.ReadLine()); }

        public sealed class Enumerated : IEnumerable<string>
        {
            public IEnumerator<string> GetEnumerator()
            {
                Process.Start(Console.ReadLine());
                return new List<string>().GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public sealed class AsyncDisposed : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                Process.Start(Console.ReadLine());
                return default;
            }
        }

        public sealed class AsyncEnumerated : IAsyncEnumerable<string>
        {
            public IAsyncEnumerator<string> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            {
                Process.Start(Console.ReadLine());
                return null;
            }
        }
        """;

    private const string CallingProgram = """
        using System;
        using System.Diagnostics;
        using FakePkg;

        namespace App
        {
            public class CreatedByAFramework : Base { }

            public static class Program
            {
                public static void Main(string[] args)
                {
                    Process.Start(new DbString { Value = args[0] }.Value);
                    StaticCall.Run();
                    UnboundArgument.Run(Missing.Value);
                    Action job = MethodGroup.Run;
                    "x".Launch();
                    Console.WriteLine(StaticField.Value);
                    Console.WriteLine(StoredField.Value);
                    Console.WriteLine(Accessors.Current);
                    Accessors.Assigned = null;
                    Accessors.Changed += job;
                    IRunner runner = Runners.Create();
                    runner.Run();
                    Runners.Make<TypeArgument>();
                    Runners.Make(typeof(TypeOf));
                    new Constructed();
                    new Outer<int>.Nested().Run();
                    Console.WriteLine(new Amount() + new Amount());
                    using (new Disposed()) { }
                    foreach (var item in new Enumerated()) { }
                }
            }
        }
        """;

    private static string StatementProgram(string statement) => $$"""
        using System.Threading.Tasks;
        using FakePkg;

        namespace App
        {
            public static class Program
            {
                public static async Task Main()
                {
                    {{statement}}
                }
            }
        }
        """;

    private static void WriteTree(string root, string program, string package = StubSource, string project = LegacyProject)
    {
        var app = Path.Combine(root, "app");
        var lib = Path.Combine(root, "packages", "Fake.1.0", "lib", "net45");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(lib);
        File.WriteAllText(Path.Combine(app, "App.csproj"), project);
        File.WriteAllText(Path.Combine(app, "packages.config"), PackagesConfig);
        File.WriteAllText(Path.Combine(app, "Program.cs"), program);
        EmitFixture.Emit(lib, "FakePkg", package, Path.Combine(root, "FakePkg.cs"));
    }

    private static DataFlowResult AnalyzeReachable(string path)
    {
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            return DataFlowAnalyzer.Analyze(path);
        }
    }

    private static List<string> DependencyBodies(DataFlowResult result)
    {
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return result.Slices
            .Where(slice => slice.Scope == "dependency")
            .Select(slice => $"{nodes[slice.SinkId].ClassName}.{nodes[slice.SinkId].MethodName}")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    [Fact]
    public void Reachable_UnbuiltProgram_SeedsFromThePackageTypeTheSourceCalls()
    {
        using var fixture = new TempTree("issue183");
        WriteTree(fixture.Root, UsingProgram);

        var all = DataFlowAnalyzer.Analyze(fixture.Root);
        var reachable = AnalyzeReachable(fixture.Root);

        // `all` analyses the stub's uncalled Orphan body and reports its internal flow as a
        // dependency slice; `reachable` prunes that body (the program calls only DbString)
        // while the application's own flow stays.
        Assert.Contains(all.Slices, slice => slice.Scope == "dependency");
        Assert.DoesNotContain(reachable.Slices, slice => slice.Scope == "dependency");
        Assert.Contains(reachable.Slices, slice => slice.SinkCategory == "command" && slice.Scope != "dependency");
        Assert.Contains(reachable.Diagnostics, line => line.Contains("not analyzed because no application code reaches them", StringComparison.Ordinal));
        Assert.DoesNotContain(reachable.Diagnostics, line => line.Contains("found no application code to start from", StringComparison.Ordinal));
    }

    [Fact]
    public void Reachable_UnbuiltProgram_KeepsThePackageBodiesItsCallsReach()
    {
        using var fixture = new TempTree("issue183");
        WriteTree(fixture.Root, CallingProgram, CalledStubSource);

        var reachable = AnalyzeReachable(fixture.Root);

        Assert.Equal(
            [
                "Accessors.add_Changed", "Accessors.get_Current", "Accessors.set_Assigned", "Amount.op_Addition", "Base..ctor",
                "Constructed..ctor", "Disposed.Dispose", "Enumerated.GetEnumerator", "Extension.Launch", "FromFactory.Run",
                "MethodGroup.Run", "Nested.Run", "StaticCall.Run", "StaticField..cctor", "StoredField.Store", "TypeArgument.Run",
                "TypeOf.Run", "UnboundArgument.Run"
            ],
            DependencyBodies(reachable));
    }

    [Theory]
    [InlineData("using (new Disposed()) { }", "Disposed.Dispose")]
    [InlineData("using var resource = new Disposed();", "Disposed.Dispose")]
    [InlineData("await using (new AsyncDisposed()) { }", "AsyncDisposed.DisposeAsync")]
    [InlineData("await using var resource = new AsyncDisposed();", "AsyncDisposed.DisposeAsync")]
    [InlineData("await foreach (var item in new AsyncEnumerated()) { }", "AsyncEnumerated.GetAsyncEnumerator")]
    public void Reachable_UnbuiltProgram_KeepsTheBodyAUsingOrForeachStatementCalls(string statement, string body)
    {
        using var fixture = new TempTree("issue183");
        WriteTree(fixture.Root, StatementProgram(statement), CalledStubSource, LegacyCSharp8Project);

        var reachable = AnalyzeReachable(fixture.Root);

        Assert.Equal([body], DependencyBodies(reachable));
    }

    [Fact]
    public void Reachable_NoSeedAtAll_KeepsEveryBodyAndSaysSo()
    {
        using var fixture = new TempTree("issue183");
        WriteTree(fixture.Root, UnrelatedProgram);

        var reachable = AnalyzeReachable(fixture.Root);

        Assert.Contains(reachable.Slices, slice => slice.Scope == "dependency");
        Assert.Contains(reachable.Diagnostics, line => line.Contains("found no application code to start from", StringComparison.Ordinal));
    }
}
