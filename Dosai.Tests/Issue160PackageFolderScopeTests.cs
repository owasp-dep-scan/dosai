using Depscan.Model;
using Xunit;

namespace Dosai.Tests;

// Issue #160: `methods` reads the package's own tool assemblies under an in-tree packages.config
// repository folder (packages/<id>.<version>/tools/) as the application's own code. Nothing in
// the tree names them - there is no *.deps.json, and packages.config and the project's hint
// paths name only the lib assemblies - so DependencyAssemblies.Classify answers Unknown and the
// name heuristic of AssemblyScope.Scope keeps them. Their methods enter the inventory, their call
// graph nodes and edges make the package reachable with confidence High for an app whose source
// never calls it. A fix must decide from the path - a file under a packages/<id>.<version>/
// folder is that package's dependency, its tools included - not from the name prefixes (the
// tools' names are arbitrary) and not by excluding packages/ wholesale: the second test keeps
// the lib assembly a real call binds against (the reporter's counter-case, where
// --exclude 'packages/**' turned a bound call into SourceUnresolved with no purl).
public sealed class Issue160PackageFolderScopeTests
{
    private const string PackagePurl = "pkg:nuget/EntityFramework@6.2.0";

    private const string LibSource = """
        namespace Shop.Data;

        public static class Greeter
        {
            public static string Greet(string name) => "hello " + name;
        }
        """;

    // The package's own tools, the way a packages.config restore lays them out under tools/.
    // The PowerShell tool calls into the package's lib; the second tool (migrate.exe's stand-in)
    // calls only the framework. Neither is referenced by the project.
    private const string PowerShellToolSource = """
        namespace Shop.Data.PowerShell;

        public static class Operations
        {
            public static string Describe(string name) => Shop.Data.Greeter.Greet(name) + " (powershell)";
        }
        """;

    private const string MigrateToolSource = """
        namespace Shop.Data.Migrations;

        public static class Migrator
        {
            public static int Run(string[] args) => args.Length;
        }
        """;

    // The issue's app: it compiles against the package's lib assembly but never calls it.
    internal const string AppSource = """
        namespace Shop
        {
            internal static class Program
            {
                private static void Main()
                {
                    System.Console.WriteLine("shop");
                }
            }
        }
        """;

    // The reporter's counter-case: the same tree with a real call into the package, which the
    // exclude-packages workaround loses.
    internal const string AppUsingPackageSource = """
        namespace Shop
        {
            internal static class Program
            {
                private static void Main()
                {
                    System.Console.WriteLine(Shop.Data.Greeter.Greet("shop"));
                }
            }
        }
        """;

    private const string ProjectFile = """
        <?xml version="1.0" encoding="utf-8"?>
        <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFrameworkVersion>v4.8</TargetFrameworkVersion>
            <AssemblyName>Shop</AssemblyName>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="EntityFramework">
              <HintPath>..\packages\EntityFramework.6.2.0\lib\net45\EntityFramework.dll</HintPath>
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
          <package id="EntityFramework" version="6.2.0" targetFramework="net48" />
        </packages>
        """;

    [Fact]
    public void Methods_PackageToolAssembliesUnderAPackagesFolder_AreNotTheApplicationsOwn()
    {
        using var fixture = new TempTree("issue160");
        WriteTree(fixture.Root, AppSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        Assert.Contains(slice.Methods ?? [], method => method.FileName == "Program.cs" && method.Name == "Main");
        Assert.DoesNotContain(slice.Methods ?? [], method => IsUnderPackages(method.Path));
        AssertPackageFilesStayOutOfTheCallGraph(fixture.Root, slice);
        Assert.DoesNotContain(slice.AssemblyInformation ?? [], assembly => ToolAssemblyNames.Contains(assembly.Name, StringComparer.Ordinal));
        // The app's source never calls the package, so its reachability entry must not claim it
        // is - that claim is the report's High-confidence row with no source location behind it.
        Assert.DoesNotContain(slice.PackageReachability ?? [], package => package.Purl == PackagePurl && package.Reachable);
    }

    [Fact]
    public void Methods_ARealCallIntoThePackagesLib_StillBindsWhileTheToolsDropOut()
    {
        using var fixture = new TempTree("issue160");
        WriteTree(fixture.Root, AppUsingPackageSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        // The tools drop out exactly as in the no-use tree.
        Assert.DoesNotContain(slice.Methods ?? [], method => IsUnderPackages(method.Path));
        AssertPackageFilesStayOutOfTheCallGraph(fixture.Root, slice);
        // The application's own call binds to the package's lib and carries its purl: the
        // decision must come from the path, never from leaving the package folder out.
        var call = Assert.Single(slice.MethodCalls ?? [], row =>
            row.FileName == "Program.cs" && (row.CalledMethod ?? "").StartsWith("Shop.Data.Greeter.Greet", StringComparison.Ordinal));
        Assert.Equal(PackagePurl, call.Purl);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, call.EvidenceKind);
        var package = Assert.Single(slice.PackageReachability ?? [], entry => entry.Purl == PackagePurl);
        Assert.True(package.Reachable);
        Assert.Contains(package.SourceLocations ?? [], location => location.Path == "Shop/Program.cs");
    }

    private static readonly string[] ToolAssemblyNames = ["EntityFramework.PowerShell", "EntityFramework.PowerShell.Utility", "EntityFramework.Tools"];

    // The reporter's SDK-style case: `dotnet restore App --packages <root>/restore-store`
    // restores an analyzer package into a folder of the tree's own naming. The assets file
    // names the folder under packageFolders the way NuGet writes the key, with a trailing
    // separator, and lists the package's lib assembly under targets; the analyzer's own DLLs
    // appear nowhere in targets, so only the folder can name them.
    private const string SdkProjectFile = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <OutputType>Exe</OutputType>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Contoso.Analyzers" Version="1.0.0" />
          </ItemGroup>
        </Project>
        """;

    private const string AnalyzerLibSource = """
        namespace Contoso.Analyzers;

        public static class Rules
        {
            public static bool Check(string value) => !string.IsNullOrEmpty(value);
        }
        """;

    private const string AnalyzerToolSource = """
        namespace Contoso.Analyzers.CodeFixes;

        public static class CodeFix
        {
            public static string Title => "Fix";
        }
        """;

    private const string RestoreAppSource = """
        namespace App
        {
            internal static class Program
            {
                private static void Main()
                {
                    System.Console.WriteLine(Contoso.Analyzers.Rules.Check("shop"));
                }
            }
        }
        """;

    [Fact]
    public void Methods_ARestoreDeclaredInTreeFolder_DropsItsPackageToolsWhileARealCallBinds()
    {
        using var fixture = new TempTree("issue160");
        WriteRestoredTree(fixture.Root);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        Assert.Contains(slice.Methods ?? [], method => method.FileName == "Program.cs" && method.Name == "Main");
        Assert.DoesNotContain(slice.Methods ?? [], method => IsUnderStore(method.Path));
        AssertPackageFilesStayOutOfTheCallGraph(fixture.Root, slice, "restore-store");
        Assert.DoesNotContain(slice.AssemblyInformation ?? [], assembly => assembly.Name == "Contoso.Analyzers.CodeFixes");
        // The application's own call into the package's lib binds and carries the purl: the
        // declared folder scopes the package's own files without leaving the package out.
        var call = Assert.Single(slice.MethodCalls ?? [], row =>
            row.FileName == "Program.cs" && (row.CalledMethod ?? "").StartsWith("Contoso.Analyzers.Rules.Check", StringComparison.Ordinal));
        Assert.Equal("pkg:nuget/Contoso.Analyzers@1.0.0", call.Purl);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, call.EvidenceKind);
        var package = Assert.Single(slice.PackageReachability ?? [], entry => entry.Purl == "pkg:nuget/Contoso.Analyzers@1.0.0");
        Assert.True(package.Reachable);
    }

    /// <summary>Whether a record's path sits under the test's in-tree restore folder.</summary>
    private static bool IsUnderStore(string? path) =>
        path is not null && path.Replace('\\', '/').StartsWith("restore-store/", StringComparison.Ordinal);

    /// <summary>
    ///     An SDK-style console project, restored into <c>restore-store/</c>, a folder of the
    ///     tree's own naming: the assets file declares it under packageFolders with the
    ///     trailing separator NuGet writes, the v3 layout holds the package's files, and the
    ///     lib the app calls is the only asset targets names.
    /// </summary>
    internal static void WriteRestoredTree(string root)
    {
        var app = Path.Combine(root, "App");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "App.csproj"), SdkProjectFile);
        File.WriteAllText(Path.Combine(app, "Program.cs"), RestoreAppSource);

        var packageRoot = Path.Combine(root, "restore-store", "contoso.analyzers", "1.0.0");
        var lib = Path.Combine(packageRoot, "lib", "net8.0");
        var tools = Path.Combine(packageRoot, "tools");
        Directory.CreateDirectory(lib);
        Directory.CreateDirectory(tools);
        EmitFixture.Emit(lib, "Contoso.Analyzers", AnalyzerLibSource, Path.Combine(root, "Contoso.Analyzers.cs"));
        EmitFixture.Emit(tools, "Contoso.Analyzers.CodeFixes", AnalyzerToolSource, Path.Combine(root, "Contoso.Analyzers.CodeFixes.cs"));

        Directory.CreateDirectory(Path.Combine(app, "obj"));
        File.WriteAllText(Path.Combine(app, "obj", "project.assets.json"), AssetsFile(Path.Combine(app, "App.csproj"), Path.Combine(root, "restore-store")));
    }

    /// <summary>The restore output of the fixture's project, shaped like NuGet's: the packageFolders key carries the trailing separator NuGet writes.</summary>
    private static string AssetsFile(string projectPath, string storePath) => $$"""
        {
          "version": 3,
          "targets": {
            ".NETCoreApp,Version=v11.0": {
              "Contoso.Analyzers/1.0.0": {
                "type": "package",
                "compile": { "lib/net8.0/Contoso.Analyzers.dll": {} },
                "runtime": { "lib/net8.0/Contoso.Analyzers.dll": {} }
              }
            }
          },
          "libraries": {
            "Contoso.Analyzers/1.0.0": { "type": "package", "path": "contoso.analyzers/1.0.0" }
          },
          "project": { "restore": { "projectPath": "{{Json(projectPath)}}" } },
          "packageFolders": { "{{Json(storePath)}}/": {} }
        }
        """;

    private static string Json(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    [Fact]
    public void Methods_APackageCopyOfAProjectBuiltFromSource_IsStillThePackages()
    {
        // The reporter's public tree holds a committed package of the application's own library
        // (packages/Repository.1.0.3.8/lib of a project named Repository): the folder decides
        // over the name match, so the restored copy stays the package's even though the tree
        // builds a project of the same name.
        using var fixture = new TempTree("issue160");
        WriteTree(fixture.Root, AppSource);
        var copy = Path.Combine(fixture.Root, "packages", "Shop.1.0.0", "lib", "net45");
        Directory.CreateDirectory(copy);
        EmitFixture.Emit(copy, "Shop", LibSource, Path.Combine(copy, "Shop.cs"));

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        Assert.Contains(slice.Methods ?? [], method => method.FileName == "Program.cs" && method.Name == "Main");
        Assert.DoesNotContain(slice.Methods ?? [], method => IsUnderPackages(method.Path));
        AssertPackageFilesStayOutOfTheCallGraph(fixture.Root, slice);
        Assert.DoesNotContain(slice.AssemblyInformation ?? [], assembly => assembly.Name == "Shop");
    }

    // The review's path shape: an application checked out under a packages-shaped path
    // (`packages/team/1.0/app`) took the folder's purl on its source rows — `using System;`
    // read pkg:nuget/team@1.0 and PackageReachability gained the row — because the folder
    // rule answered for a record whose file is a source file above the scan root's own
    // segments. The folder rule now answers only for assemblies at or below the root (or
    // ending at it, as the two tests below pin), so the app keeps its framework purls.
    [Fact]
    public void Methods_AppUnderAPackagesShapedPath_KeepsItsOwnPurls()
    {
        using var fixture = new TempTree("issue160");
        var app = Path.Combine(fixture.Root, "packages", "team", "1.0", "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "PathProbe.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(app, "Program.cs"), """
            using System;

            namespace PathProbe;

            public static class Program
            {
                public static void Main(string[] args)
                {
                    Console.WriteLine(args.Length);
                }
            }
            """);

        var slice = Depscan.Dosai.GetMethodsSlice(app);

        Assert.Contains(slice.Dependencies ?? [], dependency => dependency.Purl == "pkg:nuget/System.Runtime");
        Assert.DoesNotContain(slice.Dependencies ?? [], dependency => (dependency.Purl ?? "").Contains("team@", StringComparison.Ordinal));
        Assert.DoesNotContain(slice.PackageReachability ?? [], reachability => (reachability.Purl ?? "").Contains("team@", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_TheDotLayoutFolderItselfAsTheScanRoot_AnswersThatPackage()
    {
        // The reporter pointed `methods` at one package of the tree's packages folder and got an
        // empty answer: every file under that root sits in a package repository folder, so the
        // rule of issue #160 classified the package the caller asked about as a dependency and
        // scoped it out of its own scan. The folder that is the scan root is the package the
        // caller asked about, so its lib and its tools are analyzed as the application.
        using var fixture = new TempTree("issue160");
        WriteTree(fixture.Root, AppSource);

        var slice = Depscan.Dosai.GetMethodsSlice(Path.Combine(fixture.Root, "packages", "EntityFramework.6.2.0"));

        Assert.Contains(slice.Methods ?? [], method => method.FileName == "EntityFramework.dll" && method.Name == "Greet");
        Assert.Contains(slice.Methods ?? [], method => method.FileName == "EntityFramework.PowerShell.dll" && method.Name == "Describe");
        Assert.Contains(slice.AssemblyInformation ?? [], assembly => ToolAssemblyNames.Contains(assembly.Name, StringComparer.Ordinal));
        // The PowerShell tool calls the package's lib; the call keeps its rows and its nodes.
        Assert.Contains(slice.MethodCalls ?? [], row => (row.CalledMethod ?? "").Contains("Greet", StringComparison.Ordinal));
        Assert.Contains(slice.CallGraph?.Nodes ?? [], node => node is { IsExternal: false } && node.FileName is "EntityFramework.dll" or "EntityFramework.PowerShell.dll");
    }

    [Fact]
    public void Methods_TheV3LayoutFolderItselfAsTheScanRoot_AnswersThatPackage()
    {
        // The global-packages layout (~/.nuget/packages/<lowercased id>/<version>) is matched by
        // the packages segment of the path alone, no restore output declaring it, and a scan
        // root there must answer that package's own content too, not come out empty.
        using var fixture = new TempTree("issue160");
        var package = Path.Combine(fixture.Root, "packages", "contoso.analyzers", "1.0.0");
        var lib = Path.Combine(package, "lib", "net8.0");
        var tools = Path.Combine(package, "tools", "net472");
        Directory.CreateDirectory(lib);
        Directory.CreateDirectory(tools);
        var libAssembly = EmitFixture.Emit(lib, "Contoso.Analyzers", AnalyzerLibSource, Path.Combine(fixture.Root, "Contoso.Analyzers.cs"));
        EmitFixture.Emit(tools, "Contoso.Analyzers.CodeFixes", AnalyzerToolSource, Path.Combine(fixture.Root, "Contoso.Analyzers.CodeFixes.cs"), libAssembly);

        var slice = Depscan.Dosai.GetMethodsSlice(package);

        Assert.Contains(slice.Methods ?? [], method => method.FileName == "Contoso.Analyzers.dll" && method.Name == "Check");
        Assert.Contains(slice.Methods ?? [], method => method.FileName == "Contoso.Analyzers.CodeFixes.dll");
        Assert.Contains(slice.CallGraph?.Nodes ?? [], node => node is { IsExternal: false } && node.FileName is "Contoso.Analyzers.dll" or "Contoso.Analyzers.CodeFixes.dll");
    }

    [Fact]
    public void Methods_TheRepositoryFolderItselfAsTheScanRoot_AnswersItsPackages()
    {
        // A scan root at the repository folder, above every package's own folder: nothing
        // under it is application code, so the packages are what the caller asked about, the
        // rule scopes nothing out, and the name heuristic decides again with its diagnostic,
        // as it did before issue #160's rule existed.
        using var fixture = new TempTree("issue160");
        WriteTree(fixture.Root, AppSource);

        var slice = Depscan.Dosai.GetMethodsSlice(Path.Combine(fixture.Root, "packages"));

        Assert.Contains(slice.Methods ?? [], method => method.FileName == "EntityFramework.dll" && method.Name == "Greet");
        Assert.Contains(slice.Methods ?? [], method => method.FileName == "EntityFramework.PowerShell.dll" && method.Name == "Describe");
        Assert.Contains(slice.CallGraph?.Nodes ?? [], node => node is { IsExternal: false } && node.FileName is "EntityFramework.dll" or "EntityFramework.PowerShell.dll");
        Assert.Contains(slice.MethodCalls ?? [], row => (row.CalledMethod ?? "").Contains("Greet", StringComparison.Ordinal));
        Assert.Contains(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("Assembly scoping used the name heuristic", StringComparison.Ordinal));
    }

    // The review's stray-project shape: a repository root holding only a project file
    // beside the packages answered no methods and wrote no diagnostic, because the bare
    // project file counted as application code and every package scoped out as its
    // dependency. A project file with no source under the root is not application code:
    // the packages are what the caller asked about.
    [Fact]
    public void Methods_RepositoryRootWithOnlyAProjectFileBesideThePackages_AnswersItsPackages()
    {
        using var fixture = new TempTree("issue160");
        WriteTree(fixture.Root, AppSource);
        var repository = Path.Combine(fixture.Root, "packages");
        File.WriteAllText(Path.Combine(repository, "Stray.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var slice = Depscan.Dosai.GetMethodsSlice(repository);

        Assert.Contains(slice.Methods ?? [], method => method.FileName == "EntityFramework.dll" && method.Name == "Greet");
    }

    [Fact]
    public void Methods_TheV3LayoutIdFolderOfAllVersionsAsTheScanRoot_AnswersThem()
    {
        // A scan root at one package's id folder, above its version folders: both versions are
        // the caller's subject, and neither is scoped out as a dependency of an application
        // that does not exist under the root.
        using var fixture = new TempTree("issue160");
        var id = Path.Combine(fixture.Root, "packages", "contoso.analyzers");
        // Each version carries its own assembly version, as a real package's builds do: the
        // inventory reads one assembly of one identity, so two builds of the same name and
        // version would be one entry whatever the scoping decided.
        foreach (var (version, probe, assemblyVersion) in new[] { ("1.0.0", "One", "1.0.0.0"), ("2.0.0", "Second", "2.0.0.0") })
        {
            var lib = Path.Combine(id, version, "lib", "net8.0");
            Directory.CreateDirectory(lib);
            EmitFixture.Emit(lib, "Contoso.Analyzers", $$"""
                [assembly: System.Reflection.AssemblyVersion("{{assemblyVersion}}")]

                namespace Contoso.Analyzers;

                public static class Rules
                {
                    public static bool Check{{probe}}(string value) => !string.IsNullOrEmpty(value);
                }
                """, Path.Combine(fixture.Root, $"Contoso.Analyzers.{version}.cs"));
        }

        var slice = Depscan.Dosai.GetMethodsSlice(id);

        Assert.Contains(slice.Methods ?? [], method => method.FileName == "Contoso.Analyzers.dll" && method.Name == "CheckOne");
        Assert.Contains(slice.Methods ?? [], method => method.FileName == "Contoso.Analyzers.dll" && method.Name == "CheckSecond");
        Assert.Contains(slice.CallGraph?.Nodes ?? [], node => node is { IsExternal: false } && node.FileName == "Contoso.Analyzers.dll");
        Assert.Contains(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("Assembly scoping used the name heuristic", StringComparison.Ordinal));
    }

    private static bool IsUnderPackages(string? path) =>
        path is not null && path.Replace('\\', '/').StartsWith("packages/", StringComparison.Ordinal);

    /// <summary>
    ///     No call-graph node of a test tree comes from a file under one of its package folders.
    ///     A node names its file, not the folder, so the check is against the file names the
    ///     folders hold; an application node naming one of them means the file was analyzed as
    ///     the application's own.
    /// </summary>
    private static void AssertPackageFilesStayOutOfTheCallGraph(string root, MethodsSlice slice, params string[] folders)
    {
        var packageFileNames = folders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*", SearchOption.AllDirectories))
            .Select(Path.GetFileName)
            .ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(slice.CallGraph?.Nodes ?? [], node => node is { IsExternal: false } && packageFileNames.Contains(node.FileName));
    }

    /// <summary>
    ///     The issue's tree: a packages.config console project whose hint path points into the
    ///     package's lib folder, beside the package folder itself, lib and tools included. The
    ///     assemblies are fixture builds, but the layout and every file name are the restore's.
    /// </summary>
    internal static void WriteTree(string root, string appSource)
    {
        var project = Path.Combine(root, "Shop");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "Shop.csproj"), ProjectFile);
        File.WriteAllText(Path.Combine(project, "packages.config"), PackagesConfig);
        File.WriteAllText(Path.Combine(project, "Program.cs"), appSource);

        var lib = Path.Combine(root, "packages", "EntityFramework.6.2.0", "lib", "net45");
        Directory.CreateDirectory(lib);
        var libAssembly = EmitFixture.Emit(lib, "EntityFramework", LibSource, Path.Combine(root, "Shop.Data.cs"));

        var tools = Path.Combine(root, "packages", "EntityFramework.6.2.0", "tools");
        Directory.CreateDirectory(tools);
        EmitFixture.Emit(tools, "EntityFramework.PowerShell", PowerShellToolSource, Path.Combine(root, "Shop.Data.PowerShell.cs"), libAssembly);
        EmitFixture.Emit(tools, "EntityFramework.Tools", MigrateToolSource, Path.Combine(root, "Shop.Data.Migrations.cs"));
    }
}
