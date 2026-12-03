using System.Text.Json;
using Depscan;
using Xunit;

namespace Dosai.Tests;

// December 2026 security report, finding 1: the scanned tree's own code is credited with a
// referenced package's PURL. PackageUrlResolver matches a record's qualified name against the
// package tables by name alone, so an application type declared in a namespace that equals or
// continues a package's name takes that package's purl, and PackageReachability keeps the
// ReachabilityKind of the first node seen for a purl, so the application's own node sorts the
// row to InternalCallGraphNode and dep-scan stops counting the package as reached. The tests
// generate unrestored trees (PackageReference tables only, as the report's fixtures do).
public class PurlAttributionTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    [Fact]
    public void Methods_DeclaredInAPackageNamedNamespace_TakeNoPackagePurl()
    {
        // The common pattern the report names: application extension methods declared in the
        // Microsoft.Extensions.DependencyInjection namespace, with the package referenced.
        using var tree = new TemporaryDirectory();
        WriteProject(tree.Path, ("Microsoft.Extensions.DependencyInjection", "8.0.0"));
        File.WriteAllText(Path.Combine(tree.Path, "App.cs"), """
namespace Microsoft.Extensions.DependencyInjection
{
    public static class MyAppExtensions
    {
        public static void UseMyApp(this object services) { }
    }

    public class Startup
    {
        public void Run()
        {
            Microsoft.Extensions.DependencyInjection.MyAppExtensions.UseMyApp();
        }
    }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;

        var extension = Assert.Single(slice.Methods!, method => method.Name == "UseMyApp");
        Assert.Null(extension.Purl);
        var run = Assert.Single(slice.Methods!, method => method.Name == "Run");
        Assert.Null(run.Purl);
    }

    [Fact]
    public void UnresolvedCalls_IntoADeclaredPackageNamedNamespace_TakeNoPackagePurl()
    {
        using var tree = new TemporaryDirectory();
        WriteProject(tree.Path, ("Microsoft.Extensions.DependencyInjection", "8.0.0"));
        File.WriteAllText(Path.Combine(tree.Path, "App.cs"), """
namespace Microsoft.Extensions.DependencyInjection
{
    public static class MyAppExtensions
    {
        public static void UseMyApp(this object services) { }
    }

    public class Startup
    {
        public void Run()
        {
            Microsoft.Extensions.DependencyInjection.MyAppExtensions.UseMyApp();
        }
    }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;

        // The qualified call binds nowhere (the tree is not restored), but its application
        // namespace is the tree's own declaration: it must not credit the package.
        var call = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("UseMyApp", StringComparison.Ordinal));
        Assert.Null(call.Purl);
        Assert.DoesNotContain(slice.PackageReachability ?? [], reachability => reachability.Purl == "pkg:nuget/Microsoft.Extensions.DependencyInjection@8.0.0");
    }

    [Fact]
    public void Calls_ToRealPackages_StillResolve()
    {
        using var tree = new TemporaryDirectory();
        WriteProject(tree.Path, ("Newtonsoft.Json", "13.0.3"));
        File.WriteAllText(Path.Combine(tree.Path, "App.cs"), """
public class App
{
    public string RoundTrip(string text)
    {
        return Newtonsoft.Json.JsonConvert.SerializeObject(text);
    }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;

        // Control for the gates: an application call into a package the tree references, in a
        // namespace the tree does not declare, keeps its package attribution.
        var call = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("SerializeObject", StringComparison.Ordinal));
        Assert.Equal("pkg:nuget/Newtonsoft.Json@13.0.3", call.Purl);
    }

    [Fact]
    public void UnresolvedCalls_IntoAPackageTypeBesideADeclaredNamespaceMember_KeepTheirPackagePurl()
    {
        // Declaring one method in a package's namespace must not hide a call into the package:
        // the gate is the declared type, not the namespace.
        using var tree = new TemporaryDirectory();
        WriteProject(tree.Path, ("Newtonsoft.Json", "13.0.3"));
        File.WriteAllText(Path.Combine(tree.Path, "P.cs"), "namespace App { class P { static void Main(string t) { Newtonsoft.Json.JsonConvert.SerializeObject(t); } } }");
        File.WriteAllText(Path.Combine(tree.Path, "Pad.cs"), "namespace Newtonsoft.Json { class Pad { void M() { } } }");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;

        var call = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("SerializeObject", StringComparison.Ordinal));
        Assert.Equal("pkg:nuget/Newtonsoft.Json@13.0.3", call.Purl);
        Assert.Contains(slice.PackageReachability ?? [], reachability => reachability.Purl == "pkg:nuget/Newtonsoft.Json@13.0.3");
    }

    [Fact]
    public void UnresolvedCalls_IntoATypeTheTreeDeclaresItself_TakeNoPackagePurl()
    {
        // Control: the tree really declares Newtonsoft.Json.JsonConvert (in Visual Basic, which
        // the C# compilation does not see, so the call stays unresolved), and the call is the
        // application's own. Roslyn binds a call into a C# type of the tree, so only another
        // language's declaration leaves an unresolved call naming a declared type.
        using var tree = new TemporaryDirectory();
        WriteProject(tree.Path, ("Newtonsoft.Json", "13.0.3"));
        File.WriteAllText(Path.Combine(tree.Path, "P.cs"), "namespace App { class P { static void Main(string t) { Newtonsoft.Json.JsonConvert.SerializeObject(t); } } }");
        File.WriteAllText(Path.Combine(tree.Path, "Mine.vb"), """
Namespace Newtonsoft.Json
    Public Class JsonConvert
        Public Shared Sub SerializeObject(text As String)
        End Sub
    End Class
End Namespace
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;

        var call = Assert.Single(slice.MethodCalls!, call => call.CalledMethod!.Contains("SerializeObject", StringComparison.Ordinal));
        Assert.Null(call.Purl);
        Assert.DoesNotContain(slice.PackageReachability ?? [], reachability => reachability.Purl == "pkg:nuget/Newtonsoft.Json@13.0.3");
    }

    [Fact]
    public void ApplicationAssemblyNames_IgnoreADepsFileThePlantedTreeSupplies()
    {
        using var tree = new TemporaryDirectory();
        WriteProject(tree.Path, ("Newtonsoft.Json", "13.0.3"));
        File.WriteAllText(Path.Combine(tree.Path, "Fake.deps.json"), """{"libraries":{"Newtonsoft.Json/13.0.3":{"type":"project"}}}""");
        // A deps file in a build output names the sibling project whose assembly sits beside it.
        var output = Path.Combine(tree.Path, "bin", "Debug", "net8.0");
        Directory.CreateDirectory(output);
        File.WriteAllBytes(Path.Combine(output, "App.dll"), []);
        File.WriteAllBytes(Path.Combine(output, "Sibling.dll"), []);
        File.WriteAllText(Path.Combine(output, "App.deps.json"), """{"libraries":{"Sibling/1.0.0":{"type":"project"},"Newtonsoft.Json/13.0.3":{"type":"package"}}}""");
        // A build-output deps file that names a project with no assembly beside it names nothing.
        File.WriteAllText(Path.Combine(output, "Other.deps.json"), """{"libraries":{"Ghost/1.0.0":{"type":"project"}}}""");

        TreeFrameworks.ResetCache();
        var names = TreeFrameworks.ApplicationAssemblyNames(tree.Path);

        Assert.DoesNotContain("Newtonsoft.Json", names);
        Assert.DoesNotContain("Ghost", names);
        Assert.Contains("Sibling", names);
    }

    [Fact]
    public void Calls_IntoAPackageNamedByAPlantedDepsFile_KeepTheirPackagePurl()
    {
        using var tree = new TemporaryDirectory();
        WriteProject(tree.Path, ("Newtonsoft.Json", "13.0.3"));
        File.WriteAllText(Path.Combine(tree.Path, "Fake.deps.json"), """{"libraries":{"Newtonsoft.Json/13.0.3":{"type":"project"}}}""");
        File.WriteAllText(Path.Combine(tree.Path, "P.cs"), "class P { static void Main(string t) { Newtonsoft.Json.JsonConvert.SerializeObject(t); } }");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;

        Assert.Contains(slice.PackageReachability ?? [], reachability => reachability.Purl == "pkg:nuget/Newtonsoft.Json@13.0.3");
    }

    [Fact]
    public void Methods_InAGlobalNamespaceTypeNamedLikeAPackage_TakeNoPackagePurl()
    {
        using var tree = new TemporaryDirectory();
        WriteProject(tree.Path, ("Serilog", "4.0.0"));
        File.WriteAllText(Path.Combine(tree.Path, "App.cs"), """
public class Serilog
{
    public void Write(string message) { }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;

        var method = Assert.Single(slice.Methods!, method => method.Name == "Write");
        Assert.Null(method.Purl);
    }

    [Fact]
    public void UnresolvedCalls_IntoADeclaredSystemNamespace_TakeNoSystemPurl()
    {
        // The namespace a tree declares under System.* took a versionless System purl through
        // the resolver's fallback, and the fallback's row kept whatever ReachabilityKind the
        // first node gave it.
        using var tree = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(tree.Path, "App.cs"), """
public class App
{
    public void Run()
    {
        System.MyThreading.Gate.Open();
    }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;

        Assert.DoesNotContain(slice.PackageReachability ?? [], reachability => reachability.Purl.StartsWith("pkg:nuget/System", StringComparison.Ordinal));
        var node = Assert.Single(slice.CallGraph!.Nodes, node => node.Id.Contains("Open", StringComparison.Ordinal));
        Assert.Null(node.Purl);
    }

    [SkippableFact]
    public void Corpus_EShopOnWeb_GuardClausesExtensions_TakeNoPackagePurl()
    {
        var path = CorpusPathOrSkip("eShopOnWeb/src/Web");
        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(path), JsonOptions)!;

        // src/ApplicationCode/Extensions/GuardExtensions.cs declares the Ardalis.GuardClauses
        // namespace in application code; its methods are the application's own, not the
        // package's.
        var guard = Assert.Single(slice.Methods!, method => method.Name == "EmptyBasketOnCheckout");
        Assert.Null(guard.Purl);
    }

    private static void WriteProject(string directory, params (string Id, string Version)[] packages)
    {
        var references = string.Join(string.Empty, packages.Select(package => $"<PackageReference Include=\"{package.Id}\" Version=\"{package.Version}\" />"));
        File.WriteAllText(Path.Combine(directory, "App.csproj"),
            $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup><ItemGroup>{references}</ItemGroup></Project>");
    }

    private static string CorpusPathOrSkip(string relative)
    {
        var path = Path.Combine(CorpusLocation.Root, relative);
        Skip.If(!Directory.Exists(path), $"Corpus app '{relative}' is not present. Run Dosai.Tests/Corpus/setup.sh to clone and build the pinned corpus (see Dosai.Tests/Corpus/README.md).");
        return path;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-purl-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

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
        }
    }
}
