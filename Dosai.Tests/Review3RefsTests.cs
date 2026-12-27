using Depscan;
using Depscan.Projects;
using Depscan.References;
using Xunit;
using Xunit.Sdk;

namespace Depscan.Tests;

/// <summary>
///     Third-review follow-ups on the framework-reference work of issues #146 and #148: the
///     shared-framework evidence of the modern family (netcoreapp targets and ProjectReference
///     closure), the PackageOverrides.txt lists of every shared framework a project uses, the
///     scan-root check on a restore file's recorded project path, and the per-family keying of
///     the references the compilations kept.
/// </summary>
public class Review3RefsTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-review3-refs-" + Guid.NewGuid().ToString("N"));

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

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    // ---- R2: the modern family's shared-framework evidence ----

    private static void WriteModernTree(string root, string libProject)
    {
        Write(System.IO.Path.Combine(root, "App"), "App.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup>
  <ItemGroup><ProjectReference Include="..\Lib\Lib.csproj" /></ItemGroup>
</Project>
""");
        Write(System.IO.Path.Combine(root, "App"), "Program.cs", "public static class Program { public static void Main() { new Microsoft.Extensions.Hosting.HostBuilder().Build(); } }\n");
        Write(System.IO.Path.Combine(root, "Lib"), "Lib.csproj", libProject);
        Write(System.IO.Path.Combine(root, "Lib"), "Marker.cs", "public class Marker { }\n");
        Write(System.IO.Path.Combine(root, "Legacy"), "Legacy.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(root, "Legacy"), "L.cs", "public class L { }\n");
    }

    private static string ModernNames(string root) =>
        string.Join(",", TreeFrameworks.Detect(root, project => FrameworkReferences.ModernEvidenceProjects(root).Contains(project)).Select(framework => framework.Name));

    [Fact]
    public void ModernFamily_TakesAFrameworkReferenceOnANetcoreappArmOfAReferencedLibrary()
    {
        using var fixture = new TempDir();
        WriteModernTree(fixture.Path, """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFrameworks>netstandard2.0;netcoreapp3.1</TargetFrameworks></PropertyGroup>
  <ItemGroup Condition="'$(TargetFramework)'=='netcoreapp3.1'"><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
</Project>
""");

        Assert.Equal("Microsoft.AspNetCore.App", ModernNames(fixture.Path));
    }

    [Fact]
    public void ModernFamily_FollowsProjectReferencesToANetstandardLibraryAndSurvivesACycle()
    {
        using var fixture = new TempDir();
        WriteModernTree(fixture.Path, """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <ProjectReference Include="..\App\App.csproj" />
  </ItemGroup>
</Project>
""");

        Assert.Equal("Microsoft.AspNetCore.App", ModernNames(fixture.Path));
    }

    [Fact]
    public void ModernFamily_DoesNotTakeANet4xProjectsFrameworkReferences()
    {
        using var fixture = new TempDir();
        WriteModernTree(fixture.Path, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Legacy.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>\n");
        // Even a reference from the modern project does not bring a net4x project's Windows Forms.
        Write(System.IO.Path.Combine(fixture.Path, "App"), "App.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup>
  <ItemGroup><ProjectReference Include="..\Legacy\Legacy.csproj" /></ItemGroup>
</Project>
""");

        Assert.Equal("", ModernNames(fixture.Path));
    }

    [Fact]
    public void ModernFamily_IgnoresAProjectReferenceOutsideTheScanRoot()
    {
        using var fixture = new TempDir();
        var root = System.IO.Path.Combine(fixture.Path, "tree");
        Write(System.IO.Path.Combine(fixture.Path, "outside"), "Out.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup><ItemGroup><FrameworkReference Include=\"Microsoft.AspNetCore.App\" /></ItemGroup></Project>\n");
        Write(System.IO.Path.Combine(root, "App"), "App.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
  <ItemGroup><ProjectReference Include="..\..\outside\Out.csproj" /></ItemGroup>
</Project>
""");

        Assert.Equal("", ModernNames(root));
    }

    // ---- R5: the override lists of every shared framework the project uses ----

    private static bool AspNetPackInstalled() =>
        FrameworkReferences.PackDirectories().Any(packs => Directory.Exists(System.IO.Path.Combine(packs, "Microsoft.AspNetCore.App.Ref")));

    [SkippableFact]
    public void Supersedes_AsksTheAspNetCorePackWhenTheProjectUsesThatFramework()
    {
        Skip.IfNot(AspNetPackInstalled(), "no Microsoft.AspNetCore.App.Ref pack is installed");

        Assert.True(FrameworkPackageOverrides.Supersedes(9, "Microsoft.Extensions.Logging.Abstractions", "8.0.2", ["Microsoft.AspNetCore.App"]));
        Assert.False(FrameworkPackageOverrides.Supersedes(9, "Microsoft.Extensions.Logging.Abstractions", "99.0.0", ["Microsoft.AspNetCore.App"]));
        // A framework name that has no list of its own adds nothing.
        Assert.Equal(FrameworkPackageOverrides.Supersedes(9, "Newtonsoft.Json", "13.0.3"), FrameworkPackageOverrides.Supersedes(9, "Newtonsoft.Json", "13.0.3", ["Some.Other.App"]));
    }

    [Fact]
    public void PackOf_NamesTheReferencePackOfEachSharedFramework()
    {
        Assert.Equal("Microsoft.NETCore.App.Ref", FrameworkPackageOverrides.PackOf("Microsoft.NETCore.App"));
        Assert.Equal("Microsoft.AspNetCore.App.Ref", FrameworkPackageOverrides.PackOf("Microsoft.AspNetCore.App"));
        Assert.Equal("Microsoft.WindowsDesktop.App.Ref", FrameworkPackageOverrides.PackOf("Microsoft.WindowsDesktop.App.WindowsForms"));
        Assert.Null(FrameworkPackageOverrides.PackOf("Unknown.App"));
    }

    private static void WriteWebAssets(string root, string frameworkReferences)
    {
        Write(System.IO.Path.Combine(root, "Web"), "Web.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>\n");
        // The asset's file is in no package folder here: the tree was restored on another machine.
        Write(System.IO.Path.Combine(root, "Web", "obj"), "project.assets.json", $$"""
{
  "version": 3,
  "targets": { "net9.0": { "Microsoft.Extensions.Logging.Abstractions/8.0.2": { "type": "package", "compile": { "lib/net8.0/Microsoft.Extensions.Logging.Abstractions.dll": {} } } } },
  "libraries": { "Microsoft.Extensions.Logging.Abstractions/8.0.2": { "type": "package", "path": "microsoft.extensions.logging.abstractions/8.0.2" } },
  "packageFolders": { "/root/.nuget/packages/": {} },
  "project": {
    "restore": { "projectPath": "{{Escape(System.IO.Path.Combine(root, "Web", "Web.csproj"))}}" },
    "frameworks": { "net9.0": { "targetAlias": "net9.0", "frameworkReferences": {{{frameworkReferences}}} } }
  }
}
""");
    }

    [SkippableFact]
    public void Resolve_UnreadableAssetOfAWebProject_LosesToTheAspNetCoreFrameworkCopy()
    {
        Skip.IfNot(AspNetPackInstalled(), "no Microsoft.AspNetCore.App.Ref pack is installed");
        using var fixture = new TempDir();
        WriteWebAssets(fixture.Path, """ "Microsoft.AspNetCore.App": { "privateAssets": "none" }, "Microsoft.NETCore.App": { "privateAssets": "all" } """);
        var resolver = PackageUrlResolver.Create(fixture.Path);

        // The 9.0 ASP.NET Core pack lists the package at 9.0.0, so the 8.0.2 asset lost the
        // binding wherever the tree was restored, as the local-cache run shows.
        Assert.Null(resolver.Resolve(assembly: "Microsoft.Extensions.Logging.Abstractions, Version=9.0.0.0, Culture=neutral", module: "Microsoft.Extensions.Logging.Abstractions.dll", symbol: "Microsoft.Extensions.Logging.LoggerExtensions.LogInformation()", location: System.IO.Path.Combine("Web", "Program.cs"), boundToTreeAssembly: true));
    }

    // ---- recorded project path ----

    [Fact]
    public void OwningProjectDirectory_RefusesARecordedPathOutsideTheScanRoot()
    {
        using var fixture = new TempDir();
        var root = System.IO.Path.Combine(fixture.Path, "tree");
        var outside = System.IO.Path.Combine(fixture.Path, "elsewhere");
        Directory.CreateDirectory(outside);
        var assets = System.IO.Path.Combine(root, "Proj", "obj", "project.assets.json");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(assets)!);

        var outsideAnswer = NuGetRestoreCache.OwningProjectDirectory(assets, System.IO.Path.Combine(outside, "Other.csproj"), root);
        var insideAnswer = NuGetRestoreCache.OwningProjectDirectory(assets, System.IO.Path.Combine(root, "Proj", "Proj.csproj"), root);

        Assert.Equal(System.IO.Path.Combine(root, "Proj"), outsideAnswer);
        Assert.Equal(System.IO.Path.Combine(root, "Proj"), insideAnswer);
    }

    [SkippableFact]
    public void OwningProjectDirectory_TreatsADifferentDriveAsOutsideTheScanRoot()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "drive letters exist only on Windows");
        using var fixture = new TempDir();
        var root = System.IO.Path.Combine(fixture.Path, "tree");
        var assets = System.IO.Path.Combine(root, "Proj", "obj", "project.assets.json");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(assets)!);
        var currentDrive = char.ToUpperInvariant(System.IO.Path.GetPathRoot(root)![0]);
        var otherDrive = currentDrive == 'Z' ? 'Y' : 'Z';

        var answer = NuGetRestoreCache.OwningProjectDirectory(assets, $@"{otherDrive}:\work\Other\Other.csproj", root);

        Assert.Equal(System.IO.Path.Combine(root, "Proj"), answer);
    }

    // ---- KeptReferences across families ----

    [SkippableFact]
    public void Methods_NetFamilyCallIntoTheFramework_IsNotCreditedToAnotherFamilysPackageCopyOfTheSameVersion()
    {
        Skip.If(FrameworkReferences.ResolveNetStandardReferenceAssemblies([NuGetCache()]) is null, "netstandard.library is not in the NuGet cache");
        using var fixture = new TempDir();
        var frameworkVersion = FrameworkVersionOfPackSystemTextJson();
        Skip.If(frameworkVersion is null, "the Microsoft.NETCore.App reference pack of Dosai's own major is not installed");
        // Lib (netstandard2.0, restored) keeps a package copy of System.Text.Json whose assembly
        // version equals the version the net11.0 framework reference has. App (net11.0, not
        // restored) calls the framework's System.Text.Json: that call binds the framework copy.
        var packages = System.IO.Path.Combine(fixture.Path, "pkgs");
        var assetDirectory = System.IO.Path.Combine(packages, "system.text.json", "8.0.5", "lib", "netstandard2.0");
        Directory.CreateDirectory(assetDirectory);
        global::Dosai.Tests.EmitFixture.Emit(assetDirectory, "System.Text.Json", $"[assembly: System.Reflection.AssemblyVersion(\"{frameworkVersion}\")] public class Marker {{ }}", "System.Text.Json.cs");
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Lib.cs", "public static class Lib { public static int One() => 1; }\n");
        Write(System.IO.Path.Combine(fixture.Path, "Lib", "obj"), "project.assets.json", $$"""
{
  "version": 3,
  "targets": { ".NETStandard,Version=v2.0": { "System.Text.Json/8.0.5": { "type": "package", "compile": { "lib/netstandard2.0/System.Text.Json.dll": {} } } } },
  "libraries": { "System.Text.Json/8.0.5": { "type": "package", "path": "system.text.json/8.0.5" } },
  "packageFolders": { "{{Escape(packages + System.IO.Path.DirectorySeparatorChar)}}": {} },
  "project": { "restore": { "projectPath": "{{Escape(System.IO.Path.Combine(fixture.Path, "Lib", "Lib.csproj"))}}" }, "frameworks": { "netstandard2.0": {} } }
}
""");
        // App (net11.0) restores an older System.Text.Json 6.0.0 whose asset (6.0.0.0) loses to the
        // framework's copy: its call must not be credited to that package.
        var appAssetDirectory = System.IO.Path.Combine(packages, "system.text.json", "6.0.0", "lib", "net6.0");
        Directory.CreateDirectory(appAssetDirectory);
        global::Dosai.Tests.EmitFixture.Emit(appAssetDirectory, "System.Text.Json", "[assembly: System.Reflection.AssemblyVersion(\"6.0.0.0\")] public class Marker { }", "System.Text.Json.cs");
        Write(System.IO.Path.Combine(fixture.Path, "App", "obj"), "project.assets.json", $$"""
{
  "version": 3,
  "targets": { "net11.0": { "System.Text.Json/6.0.0": { "type": "package", "compile": { "lib/net6.0/System.Text.Json.dll": {} } } } },
  "libraries": { "System.Text.Json/6.0.0": { "type": "package", "path": "system.text.json/6.0.0" } },
  "packageFolders": { "{{Escape(packages + System.IO.Path.DirectorySeparatorChar)}}": {} },
  "project": { "restore": { "projectPath": "{{Escape(System.IO.Path.Combine(fixture.Path, "App", "App.csproj"))}}" }, "frameworks": { "net11.0": {} } }
}
""");
        Write(System.IO.Path.Combine(fixture.Path, "App"), "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "App"), "Program.cs", "public static class Program { public static void Main() { System.Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(1)); } }\n");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var rows = (result.MethodCalls ?? []).Where(call => call.FileName == "Program.cs" && call.TargetId!.Contains("JsonSerializer.Serialize", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(rows);
        Assert.All(rows, call => Assert.DoesNotContain("@6.0.0", call.Purl ?? string.Empty, StringComparison.Ordinal));
    }

    private static string? FrameworkVersionOfPackSystemTextJson()
    {
        var references = FrameworkReferences.ForFamily(System.IO.Path.GetTempPath(), "net11.0").References;
        var kept = new CompilationReferenceSet(references);
        var json = kept.KeptVersions().FirstOrDefault(entry => entry.Name == "System.Text.Json");
        return json.Version?.Value?.ToString();
    }

    private static string NuGetCache() =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
}
