using Depscan;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #183: <c>--dependency-flows reachable</c> seeded its walk only from application
///     assemblies, so an unbuilt program (source plus a <c>packages/</c> folder) silently got
///     the <c>all</c> report, and one stray dll the classifier counted as application code
///     made it prune every body of the package the program actually calls. The walk now also
///     seeds from the dependency types the source pass named, and when neither seed set
///     exists it keeps every body but says so in <c>Diagnostics</c>.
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

    private static void WriteTree(string root, string program)
    {
        var app = Path.Combine(root, "app");
        var lib = Path.Combine(root, "packages", "Fake.1.0", "lib", "net45");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(lib);
        File.WriteAllText(Path.Combine(app, "App.csproj"), LegacyProject);
        File.WriteAllText(Path.Combine(app, "packages.config"), PackagesConfig);
        File.WriteAllText(Path.Combine(app, "Program.cs"), program);
        EmitFixture.Emit(lib, "FakePkg", StubSource, Path.Combine(root, "FakePkg.cs"));
    }

    private static DataFlowResult AnalyzeReachable(string path)
    {
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            return DataFlowAnalyzer.Analyze(path);
        }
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
    public void Reachable_NoSeedAtAll_KeepsEveryBodyAndSaysSo()
    {
        using var fixture = new TempTree("issue183");
        WriteTree(fixture.Root, UnrelatedProgram);

        var reachable = AnalyzeReachable(fixture.Root);

        Assert.Contains(reachable.Slices, slice => slice.Scope == "dependency");
        Assert.Contains(reachable.Diagnostics, line => line.Contains("found no application code to start from", StringComparison.Ordinal));
    }
}
