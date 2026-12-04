using Depscan;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #153: an npm package's .NET content under node_modules was read as the tree's own.
///     nswag ships .NET assemblies and deps files, edge-js ships C, C++ and C# sources, and a
///     <c>dotnet-nswag.runtimeconfig.json</c> made the tree take an ASP.NET Core reference pack.
///     Every tree reader now leaves node_modules out: the source and assembly discovery, the
///     runtimeconfig, deps and assets readers, and the IL passes' shared walk. A scan root
///     inside node_modules keeps working, as the #145 property requires.
/// </summary>
public class Issue153NodeModulesTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue153-" + Guid.NewGuid().ToString("N"));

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

    [Fact]
    public void Methods_NpmPackageContent_IsNotTheTreeSOwn()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "App.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Newtonsoft.Json" Version="13.0.1" />
  </ItemGroup>
</Project>
""");
        Write(fixture.Path, "Program.cs", "Newtonsoft.Json.JsonConvert.SerializeObject(1);\n");

        // An npm package of the shape nswag ships: .NET binaries, a C# source, a deps file
        // naming a version the tree never restores, and a runtimeconfig naming a shared
        // framework the tree's app never declares.
        var packageRoot = System.IO.Path.Combine(fixture.Path, "node_modules", "fake-pkg");
        var managedAssembly = typeof(Issue153NodeModulesTests).Assembly.Location;
        Directory.CreateDirectory(System.IO.Path.Combine(packageRoot, "bin", "binaries"));
        File.Copy(managedAssembly, System.IO.Path.Combine(packageRoot, "bin", "binaries", "fake-pkg.dll"), overwrite: true);
        Write(System.IO.Path.Combine(fixture.Path, "node_modules", "fake-pkg", "lib"), "helper.cs", "public class PlantedFromNodeModules { public void Run() { } }\n");
        Write(packageRoot, "dotnet-fake-pkg.deps.json", """
{
  "runtimeTarget": { "name": "net8.0" },
  "libraries": { "Newtonsoft.Json/13.0.9": { "type": "package" } },
  "targets": { "net8.0": { "Newtonsoft.Json/13.0.9": { "type": "package" } } }
}
""");
        Write(packageRoot, "dotnet-fake-pkg.runtimeconfig.json", """
{
  "runtimeOptions": {
    "tfm": "net8.0",
    "frameworks": { "Microsoft.AspNetCore.App": { "version": "8.0.0" } }
  }
}
""");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The app's own single method, no planted source, no assembly information from the
        // package's binaries, and the tree's own package version everywhere.
        Assert.Single(result.Methods!, method => method.FileName == "Program.cs");
        Assert.DoesNotContain(result.Methods!, method => method.FileName!.Contains("node_modules", StringComparison.Ordinal));
        Assert.Empty(result.AssemblyInformation ?? []);
        Assert.DoesNotContain(result.Dependencies ?? [], dependency => (dependency.Purl ?? string.Empty).Contains("@13.0.9", StringComparison.Ordinal));
        Assert.DoesNotContain(result.PackageReachability ?? [], package => package.Purl!.Contains("@13.0.9", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("via runtimeconfig", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_ScanRootInsideNodeModules_StillReadsThePackage()
    {
        // The #145 property: the names each analysis skips apply below the root, so pointing the
        // scan root at an npm package analyzes that package.
        using var fixture = new TempDir();
        var packageRoot = System.IO.Path.Combine(fixture.Path, "node_modules", "wanted");
        Write(packageRoot, "Helper.cs", "public class Wanted { public void Run() { System.Console.WriteLine(\"x\"); } }\n");

        var result = Depscan.Dosai.GetMethodsSlice(packageRoot);

        Assert.Contains(result.Methods!, method => method.ClassName == "Wanted" && method.Name == "Run");
    }
}
