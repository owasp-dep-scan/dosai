using System.Text.Json;
using Depscan.Model;
using Depscan.References;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #181: an old-style net48 project naming MSTest.TestFramework by a HintPath into
///     an unrestored <c>packages/</c> folder got a SourceUnresolved row with no purl since
///     the family partition, although a net10.0 sibling restored the same simple assembly
///     and 5.0.0 bound the call against it. The partition offers restore assemblies of the
///     missing hint paths' simple names across families: the legacy call binds against the
///     sibling's copy and keeps its own project's purl (2.2.10, from the hint path). The
///     unresolved-call diagnostic names the absent hint path instead of blaming every site
///     on the framework reference packs.
/// </summary>
public sealed class Issue181CrossFamilyHintPathTests
{
    private const string LegacyProject = """
        <?xml version="1.0" encoding="utf-8"?>
        <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <PropertyGroup>
            <OutputType>Library</OutputType>
            <RootNamespace>Legacy.Tests</RootNamespace>
            <AssemblyName>Legacy.Tests</AssemblyName>
            <TargetFrameworkVersion>v4.8</TargetFrameworkVersion>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="Microsoft.VisualStudio.TestPlatform.TestFramework">
              <HintPath>..\packages\MSTest.TestFramework.2.2.10\lib\net45\Microsoft.VisualStudio.TestPlatform.TestFramework.dll</HintPath>
            </Reference>
            <Reference Include="System" />
          </ItemGroup>
          <ItemGroup>
            <Compile Include="LegacyChecks.cs" />
          </ItemGroup>
          <Import Project="$(MSBuildToolsPath)\Microsoft.CSharp.targets" />
        </Project>
        """;

    // A hint path in an imported file is relative to the project, not to that file.
    private const string ImportingProject = """
        <?xml version="1.0" encoding="utf-8"?>
        <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <Import Project="..\References.props" />
          <PropertyGroup>
            <OutputType>Library</OutputType>
            <RootNamespace>Legacy.Tests</RootNamespace>
            <AssemblyName>Legacy.Tests</AssemblyName>
            <TargetFrameworkVersion>v4.8</TargetFrameworkVersion>
          </PropertyGroup>
          <ItemGroup>
            <Compile Include="LegacyChecks.cs" />
          </ItemGroup>
          <Import Project="$(MSBuildToolsPath)\Microsoft.CSharp.targets" />
        </Project>
        """;

    private const string ImportedReferences = """
        <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <ItemGroup>
            <Reference Include="Microsoft.VisualStudio.TestPlatform.TestFramework">
              <HintPath>..\packages\MSTest.TestFramework.2.2.10\lib\net45\Microsoft.VisualStudio.TestPlatform.TestFramework.dll</HintPath>
            </Reference>
          </ItemGroup>
        </Project>
        """;

    private const string LegacyChecks = """
        using Microsoft.VisualStudio.TestTools.UnitTesting;

        namespace Legacy.Tests
        {
            [TestClass]
            public class LegacyChecks
            {
                [TestMethod]
                public void Sum()
                {
                    Assert.AreEqual(4, 2 + 2);
                }
            }
        }
        """;

    private const string SiblingProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="MSTest.TestFramework" Version="3.8.3" />
          </ItemGroup>
        </Project>
        """;

    private const string SiblingChecks = """
        using Microsoft.VisualStudio.TestTools.UnitTesting;

        namespace Sibling.Tests
        {
            [TestClass]
            public class SiblingChecks
            {
                [TestMethod]
                public void Sum()
                {
                    Assert.AreEqual(4, 2 + 2);
                }
            }
        }
        """;

    private const string StubSource = """
        namespace Microsoft.VisualStudio.TestTools.UnitTesting
        {
            public static class Assert
            {
                public static void AreEqual(int expected, int actual) { }
            }
        }
        """;

    private const string OlderStubSource = """
        namespace Microsoft.VisualStudio.TestTools.UnitTesting
        {
            public static class Assert
            {
                public static void AreEqual(int expected, int actual) { }
                public static void AreEqual(int expected, int actual, string message) { }
            }
        }
        """;

    private const string OwnCopyChecks = """
        using Microsoft.VisualStudio.TestTools.UnitTesting;

        namespace OwnCopy.Tests
        {
            [TestClass]
            public class OwnCopyChecks
            {
                [TestMethod]
                public void Sum()
                {
                    Assert.AreEqual(4, 2 + 2, "sum");
                }
            }
        }
        """;

    private static void WriteLegacy(string root, string project = LegacyProject)
    {
        var legacy = Path.Combine(root, "legacy");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "Legacy.Tests.csproj"), project);
        File.WriteAllText(Path.Combine(legacy, "LegacyChecks.cs"), LegacyChecks);
    }

    private static void WriteSibling(string root, string version = "3.8.3", string assemblyName = "Microsoft.VisualStudio.TestPlatform.TestFramework")
    {
        var sibling = Path.Combine(root, "sibling");
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "Sibling.Tests.csproj"), SiblingProject);
        File.WriteAllText(Path.Combine(sibling, "SiblingChecks.cs"), SiblingChecks);
        WriteRestoreOutput(root, Path.Combine(sibling, "Sibling.Tests.csproj"), "net10.0", version, "lib/net8.0", StubSource, assemblyName);
    }

    private static void WriteOwnCopyProject(string root, string reference)
    {
        var project = Path.Combine(root, "owncopy");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "OwnCopy.Tests.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net48</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                {reference}
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(project, "OwnCopyChecks.cs"), OwnCopyChecks);
    }

    private static void EmitStub(string directory, string version, string stubSource, string assemblyName = "Microsoft.VisualStudio.TestPlatform.TestFramework")
    {
        Directory.CreateDirectory(directory);
        EmitFixture.Emit(directory, assemblyName, $"[assembly: System.Reflection.AssemblyVersion(\"{version}\")]\n{stubSource}", Path.Combine(directory, "Stub.cs"));
    }

    // Hand-laid-out the way the package-version scope tests lay it out, in a package folder
    // inside the tree. NuGet's marker file keeps the folder out of the build output, so a
    // family gets the assembly through restore offers alone.
    private static void WriteRestoreOutput(string root, string projectFile, string target, string version, string library, string stubSource, string assemblyName = "Microsoft.VisualStudio.TestPlatform.TestFramework")
    {
        var package = Path.Combine(root, "cache", "mstest.testframework", version);
        EmitStub(Path.Combine(package, library.Replace('/', Path.DirectorySeparatorChar)), version, stubSource, assemblyName);
        File.WriteAllText(Path.Combine(package, ".nupkg.metadata"), "{}");

        var obj = Path.Combine(Path.GetDirectoryName(projectFile)!, "obj");
        Directory.CreateDirectory(obj);
        File.WriteAllText(Path.Combine(obj, "project.assets.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["version"] = 3,
            ["targets"] = new Dictionary<string, object>
            {
                [target] = new Dictionary<string, object>
                {
                    [$"MSTest.TestFramework/{version}"] = new Dictionary<string, object>
                    {
                        ["type"] = "package",
                        ["compile"] = new Dictionary<string, object> { [$"{library}/{assemblyName}.dll"] = new Dictionary<string, object>() },
                    },
                },
            },
            ["libraries"] = new Dictionary<string, object>
            {
                [$"MSTest.TestFramework/{version}"] = new Dictionary<string, object>
                {
                    ["type"] = "package",
                    ["path"] = $"mstest.testframework/{version}",
                },
            },
            ["packageFolders"] = new Dictionary<string, object> { [Path.Combine(root, "cache") + Path.DirectorySeparatorChar] = new Dictionary<string, object>() },
            ["project"] = new Dictionary<string, object> { ["restore"] = new Dictionary<string, object> { ["projectPath"] = projectFile } },
        }));
    }

    private static MethodCalls AreEqualCall(MethodsSlice slice, string file) =>
        Assert.Single(slice.MethodCalls!, row => row.Path?.Contains(file, StringComparison.Ordinal) == true && (row.TargetId ?? "").Contains("AreEqual", StringComparison.Ordinal));

    [Fact]
    public void MissingHintPathReferences_FindsTheUnrestoredPackagesFolderReference()
    {
        using var fixture = new TempTree("issue181");
        WriteLegacy(fixture.Root);

        var missing = PackageUrlResolver.MissingHintPathReferences(fixture.Root);

        var entry = Assert.Single(missing);
        Assert.Equal("Microsoft.VisualStudio.TestPlatform.TestFramework", entry.SimpleName);
        Assert.Contains("MSTest.TestFramework.2.2.10", entry.HintPath, StringComparison.Ordinal);
    }

    // MSTest 4 ships MSTest.TestFramework.dll, not the assembly the legacy project names:
    // no sibling copy of that name exists, so the diagnostic must not promise one.
    [Fact]
    public void Methods_SiblingShippingAnotherAssemblyName_IsNotSaidToBeOffered()
    {
        using var fixture = new TempTree("issue181");
        WriteLegacy(fixture.Root);
        WriteSibling(fixture.Root, "4.0.1", "MSTest.TestFramework");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        Assert.Equal(AnalysisEvidenceKind.SourceUnresolved, AreEqualCall(slice, "LegacyChecks").EvidenceKind);
        var diagnostic = Assert.Single(slice.Diagnostics!, note => note.Contains("hint path whose file is absent", StringComparison.Ordinal));
        Assert.Contains("restoring that packages folder provides the assembly.", diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain("sibling", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void Methods_SiblingShippingTheSameAssemblyName_IsSaidToBeOffered()
    {
        using var fixture = new TempTree("issue181");
        WriteLegacy(fixture.Root);
        WriteSibling(fixture.Root);
        File.WriteAllText(Path.Combine(fixture.Root, "legacy", "LegacyChecks.cs"), LegacyChecks.Replace("Assert.AreEqual(4, 2 + 2);", "Assert.AreEqual(4, 2 + 2); Missing.Call();"));

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        var diagnostic = Assert.Single(slice.Diagnostics!, note => note.Contains("hint path whose file is absent", StringComparison.Ordinal));
        Assert.Contains("a sibling project's restore output of the same assembly is offered to the binding", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void UnresolvedCallDiagnostic_NamesTheAbsentHintPath()
    {
        var missing = new List<(string SimpleName, string HintPath, string ProjectDirectory)>
        {
            ("Microsoft.VisualStudio.TestPlatform.TestFramework", @"..\packages\MSTest.TestFramework.2.2.10\lib\net45\Microsoft.VisualStudio.TestPlatform.TestFramework.dll", "legacy"),
        };

        var diagnostic = Depscan.Dosai.UnresolvedCallDiagnostic(1, FrameworkReferences.ForTree(null), [], missingHintPaths: missing);

        Assert.Contains("MSTest.TestFramework.2.2.10", diagnostic, StringComparison.Ordinal);
        Assert.Contains("hint path whose file is absent", diagnostic, StringComparison.Ordinal);
    }

    // A sibling project's restore output: the legacy project's call binds against that copy
    // and keeps its hint-path purl.
    [Fact]
    public void Methods_LegacyProjectWithoutItsHintPathFile_BindsTheSiblingRestoreCopy()
    {
        using var fixture = new TempTree("issue181");
        WriteLegacy(fixture.Root);
        WriteSibling(fixture.Root);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        var legacyCall = AreEqualCall(slice, "LegacyChecks");
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, legacyCall.EvidenceKind);
        Assert.Equal("pkg:nuget/MSTest.TestFramework@2.2.10", legacyCall.Purl);

        var siblingCall = AreEqualCall(slice, "SiblingChecks");
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, siblingCall.EvidenceKind);
        Assert.Equal("pkg:nuget/MSTest.TestFramework@3.8.3", siblingCall.Purl);
    }

    [Fact]
    public void Methods_HintPathInAnImportedFile_BindsTheSiblingRestoreCopyAndKeepsItsOwnPurl()
    {
        using var fixture = new TempTree("issue181");
        WriteLegacy(fixture.Root, ImportingProject);
        File.WriteAllText(Path.Combine(fixture.Root, "References.props"), ImportedReferences);
        WriteSibling(fixture.Root);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        var legacyCall = AreEqualCall(slice, "LegacyChecks");
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, legacyCall.EvidenceKind);
        Assert.Equal("pkg:nuget/MSTest.TestFramework@2.2.10", legacyCall.Purl);
    }

    [Fact]
    public void Methods_FamilyThatRestoredItsOwnCopy_IsNotLentTheNewerSiblingCopy()
    {
        using var fixture = new TempTree("issue181");
        WriteLegacy(fixture.Root);
        WriteSibling(fixture.Root);
        WriteOwnCopyProject(fixture.Root, """<PackageReference Include="MSTest.TestFramework" Version="2.2.10" />""");
        WriteRestoreOutput(fixture.Root, Path.Combine(fixture.Root, "owncopy", "OwnCopy.Tests.csproj"), ".NETFramework,Version=v4.8", "2.2.10", "lib/net45", OlderStubSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        var ownCopyCall = AreEqualCall(slice, "OwnCopyChecks");
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, ownCopyCall.EvidenceKind);
        Assert.Equal("pkg:nuget/MSTest.TestFramework@2.2.10", ownCopyCall.Purl);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, AreEqualCall(slice, "LegacyChecks").EvidenceKind);
    }

    [Fact]
    public void Methods_FamilyWithItsOwnCopyInTheTree_IsNotLentTheNewerSiblingCopy()
    {
        using var fixture = new TempTree("issue181");
        WriteLegacy(fixture.Root);
        WriteSibling(fixture.Root);
        WriteOwnCopyProject(fixture.Root, """<Reference Include="Microsoft.VisualStudio.TestPlatform.TestFramework"><HintPath>lib\Microsoft.VisualStudio.TestPlatform.TestFramework.dll</HintPath></Reference>""");
        EmitStub(Path.Combine(fixture.Root, "owncopy", "lib"), "2.2.10", OlderStubSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, AreEqualCall(slice, "OwnCopyChecks").EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, AreEqualCall(slice, "LegacyChecks").EvidenceKind);
    }
}
