using System.Text.Json;
using Depscan.DataFlow;
using Depscan.Reports;
using Xunit;

namespace Dosai.Tests;

// owasp-dep-scan/dep-scan#839: a tool that grades a vulnerable package reads PackageReachability to tell a
// package the application uses from one it only ships. A package reached through another package, or
// through a controller the application serves, was reported like an unused one, and an assembly that a
// project references by path was taken for the application's own code.
public sealed class PackageReachTests
{
    private const string VendorSource = """
        namespace Vendor;

        public class Runner
        {
            public static void Execute() => System.Diagnostics.Process.Start(System.Console.ReadLine()!);
        }
        """;

    // The flow passes through a call into the package itself, so that a node carries the package's name.
    private const string LayeredVendorSource = """
        namespace Vendor;

        public class Runner
        {
            public static void Execute() => Launch(System.Console.ReadLine()!);

            public static void Launch(string command) => System.Diagnostics.Process.Start(command);
        }
        """;

    private const string WrapSource = """
        namespace Wrap;

        public static class Tool
        {
            public static void Run() => Vendor.Runner.Execute();

            public static void Idle() { }
        }
        """;

    // The parts of ASP.NET Core MVC that the IL names, in an assembly of their own as in a real build.
    private const string MvcSource = """
        namespace Microsoft.AspNetCore.Mvc
        {
            public class ControllerBase { }
            public class ApiControllerAttribute : System.Attribute { }
            public class RouteAttribute(string template) : System.Attribute { public string Template => template; }
            public class HttpGetAttribute(string template) : System.Attribute { public string Template => template; }
            public class FromQueryAttribute : System.Attribute { }
        }

        namespace Microsoft.AspNetCore.Mvc.ApplicationParts
        {
            [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)]
            public class ApplicationPartAttribute(string name) : System.Attribute { public string Name => name; }
        }

        namespace Microsoft.AspNetCore.Builder
        {
            public static class ControllerEndpointRouteBuilderExtensions { public static void MapControllers(object app) { } }
        }
        """;

    private const string RoutesSource = """
        using Microsoft.AspNetCore.Mvc;

        namespace Routes;

        [ApiController, Route("pkg")]
        public class PkgController : ControllerBase
        {
            [HttpGet("run")]
            public string Run([FromQuery] string cmd) { System.Diagnostics.Process.Start(cmd); return "ok"; }
        }
        """;

    private const string Part = """[assembly: Microsoft.AspNetCore.Mvc.ApplicationParts.ApplicationPart("Routes")]""";

    private const string MapControllers = "Microsoft.AspNetCore.Builder.ControllerEndpointRouteBuilderExtensions.MapControllers(args);";

    [Theory]
    [InlineData(DependencyFlowMode.All, "Wrap.Tool.Run();", "Medium")]
    [InlineData(DependencyFlowMode.Reachable, "Wrap.Tool.Run();", "Medium")]
    [InlineData(DependencyFlowMode.All, "Wrap.Tool.Idle();", "Low")]
    [InlineData(DependencyFlowMode.All, "Vendor.Runner? named = null; System.Console.WriteLine(named);", "Low")]
    public void APackageReachedThroughAnotherPackage_IsToldFromAnUnusedOne(DependencyFlowMode mode, string body, string confidence)
    {
        using var tree = new TempTree("package-reach");
        WriteApplication(tree.Root, Program(body), ("Vendor", LayeredVendorSource), ("Wrap", WrapSource));

        var result = Analyze(tree.Root, mode);

        Assert.NotEmpty(result.Slices);
        Assert.All(result.Slices, slice => Assert.True(TransparencyBuilder.IsDependencySlice(slice)));
        Assert.All(result.Slices, slice => Assert.Equal("low", slice.Severity));
        Assert.Equal(confidence, Package(result, "Vendor").Confidence);
        Assert.Equal(confidence == "Medium", Package(result, "Vendor").ConfidenceReasons.Any(reason => reason.Contains("Application code reaches", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(DependencyFlowMode.All)]
    [InlineData(DependencyFlowMode.Reachable)]
    public void AControllerOfAPackageThatTheApplicationServes_IsAnEntryPoint(DependencyFlowMode mode)
    {
        using var tree = new TempTree("package-reach");
        WriteApplication(tree.Root, Part + Program(MapControllers), ("Microsoft.AspNetCore.Mvc.Core", MvcSource), ("Routes", RoutesSource));

        var result = Analyze(tree.Root, mode);

        var slice = Assert.Single(result.Slices);
        Assert.False(TransparencyBuilder.IsDependencySlice(slice));
        Assert.Equal("high", slice.Severity);
        Assert.Equal("High", Package(result, "Routes").Confidence);
        var entryPoint = Assert.Single(result.EntryPoints, entryPoint => entryPoint.Route == "/pkg/run");
        Assert.Contains(result.ExploitChains, chain => chain.EntryPointId == entryPoint.Id);
    }

    // The SDK writes the attribute for every reference that uses MVC, and a call alone does not name a package.
    [Theory]
    [InlineData(Part, "")]
    [InlineData("", MapControllers)]
    public void AControllerOfAPackageThatIsNotServed_StaysThePackagesOwn(string attribute, string body)
    {
        using var tree = new TempTree("package-reach");
        WriteApplication(tree.Root, attribute + Program(body), ("Microsoft.AspNetCore.Mvc.Core", MvcSource), ("Routes", RoutesSource));

        var result = Analyze(tree.Root, DependencyFlowMode.All);

        Assert.True(TransparencyBuilder.IsDependencySlice(Assert.Single(result.Slices)));
        Assert.Equal("Low", Package(result, "Routes").Confidence);
        Assert.DoesNotContain(result.EntryPoints, entryPoint => entryPoint.Route == "/pkg/run");
    }

    [Theory]
    [InlineData("System.Console.WriteLine();", "Low")]
    [InlineData("Vendor.Runner.Execute();", "Medium")]
    public void AnAssemblyReferencedByPath_IsADependency(string body, string confidence)
    {
        using var tree = new TempTree("package-reach");
        WriteLibraryTree(tree.Root, Program(body), referenced: true);

        var result = Analyze(tree.Root, DependencyFlowMode.All);

        Assert.True(TransparencyBuilder.IsDependencySlice(Assert.Single(result.Slices)));
        Assert.Equal(confidence, Assert.Single(result.PackageReachability, package => package.Purl.Contains("Process", StringComparison.Ordinal)).Confidence);
        Assert.DoesNotContain(Depscan.Dosai.GetMethodsSlice(tree.Root).Methods!, method => method.FileName == "Vendor.dll");
    }

    [Fact]
    public void AnAssemblyThatNothingNames_StaysTheApplications()
    {
        using var tree = new TempTree("package-reach");
        WriteLibraryTree(tree.Root, Program(string.Empty), referenced: false);

        Assert.False(TransparencyBuilder.IsDependencySlice(Assert.Single(Analyze(tree.Root, DependencyFlowMode.All).Slices)));
        Assert.Contains(Depscan.Dosai.GetMethodsSlice(tree.Root).Methods!, method => method.FileName == "Vendor.dll");
    }

    [Fact]
    public void AnAssemblyReferencedByPath_ThatTheTreeBuilds_StaysTheApplications()
    {
        using var tree = new TempTree("package-reach");
        WriteLibraryTree(tree.Root, Program(string.Empty), referenced: true);
        WriteProject(Path.Combine(tree.Root, "Vendor"), "Vendor", string.Empty);
        File.WriteAllText(Path.Combine(tree.Root, "Vendor", "Other.cs"), "namespace Vendor; public class Other { }");

        Assert.DoesNotContain(Analyze(tree.Root, DependencyFlowMode.All).Slices, TransparencyBuilder.IsDependencySlice);
    }

    // A .NET Framework build writes no deps.json beside the copy it makes.
    [Fact]
    public void TheBuildsCopyOfAnAssemblyReferencedByPath_IsADependency()
    {
        using var tree = new TempTree("package-reach");
        WriteLibraryTree(tree.Root, Program(string.Empty), referenced: true);
        var output = Directory.CreateDirectory(Path.Combine(tree.Root, "App", "bin", "Debug")).FullName;
        EmitFixture.Emit(output, "Vendor", VendorSource + "\n// another build", "/_/Vendor/Rebuilt.cs");

        var slices = Analyze(tree.Root, DependencyFlowMode.All).Slices;

        Assert.Equal(2, slices.Count);
        Assert.All(slices, slice => Assert.True(TransparencyBuilder.IsDependencySlice(slice)));
    }

    private static string Program(string body) => $$"""

        public static class Program
        {
            public static void Main(string[] args) { {{body}} }
        }
        """;

    private static DataFlowResult Analyze(string root, DependencyFlowMode mode)
    {
        using var scope = DependencyFlowScope.Apply(mode);
        return DataFlowAnalyzer.Analyze(root);
    }

    private static PackageReachability Package(DataFlowResult result, string name) =>
        Assert.Single(result.PackageReachability, package => package.Purl.StartsWith($"pkg:nuget/{name}@", StringComparison.Ordinal));

    /// <summary>A project with its build output, where each package may use the ones before it.</summary>
    private static void WriteApplication(string root, string source, params (string Name, string Source)[] packages)
    {
        WriteProject(root, "App", string.Concat(packages.Select(package => $"""<PackageReference Include="{package.Name}" Version="1.0.0" />""")));
        File.WriteAllText(Path.Combine(root, "Program.cs"), source);
        var output = Directory.CreateDirectory(Path.Combine(root, "bin", "Debug", "net8.0")).FullName;
        var built = new List<string>();
        foreach (var (name, text) in packages)
        {
            built.Add(EmitFixture.Emit(output, name, text, $"/_/{name}.cs", [.. built]));
        }

        EmitFixture.EmitHost(output, "App", source, "/_/Program.cs", [.. built]);
        File.WriteAllText(Path.Combine(output, "App.deps.json"), Deps(packages.Select(package => package.Name)));
    }

    private static string Deps(IEnumerable<string> packages)
    {
        var target = new Dictionary<string, object> { ["App/1.0.0"] = Runtime("App.dll") };
        var libraries = new Dictionary<string, object> { ["App/1.0.0"] = new { type = "project" } };
        foreach (var package in packages)
        {
            target[$"{package}/1.0.0"] = Runtime($"lib/net8.0/{package}.dll");
            libraries[$"{package}/1.0.0"] = new { type = "package" };
        }

        var targets = new Dictionary<string, object> { [".NETCoreApp,Version=v8.0"] = target };
        return JsonSerializer.Serialize(new { targets, libraries });
    }

    private static object Runtime(string file) => new { runtime = new Dictionary<string, object> { [file] = new { } } };

    /// <summary>A project that is not built, beside a folder that holds an assembly.</summary>
    private static void WriteLibraryTree(string root, string source, bool referenced)
    {
        var app = Path.Combine(root, "App");
        WriteProject(app, "App", referenced ? """<Reference Include="Vendor"><HintPath>..\lib\Vendor.dll</HintPath></Reference>""" : string.Empty);
        File.WriteAllText(Path.Combine(app, "Program.cs"), source);
        EmitFixture.Emit(Directory.CreateDirectory(Path.Combine(root, "lib")).FullName, "Vendor", VendorSource, "/_/Vendor/Runner.cs");
    }

    private static void WriteProject(string directory, string name, string items)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, $"{name}.csproj"),
            $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>""");
    }
}
