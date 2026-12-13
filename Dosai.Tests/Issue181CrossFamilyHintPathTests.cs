using System.Text.Json;
using Depscan;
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

    private static void WriteLegacy(string root)
    {
        var legacy = Path.Combine(root, "legacy");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "Legacy.Tests.csproj"), LegacyProject);
        File.WriteAllText(Path.Combine(legacy, "LegacyChecks.cs"), LegacyChecks);
    }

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

    // A sibling project's restore output, hand-laid-out the way the package-version scope
    // tests lay it out, with the stub assembly in a package folder inside the tree: the
    // legacy project's call binds against that copy and keeps its hint-path purl.
    [Fact]
    public void Methods_LegacyProjectWithoutItsHintPathFile_BindsTheSiblingRestoreCopy()
    {
        using var fixture = new TempTree("issue181");
        WriteLegacy(fixture.Root);

        var sibling = Path.Combine(fixture.Root, "sibling");
        Directory.CreateDirectory(Path.Combine(sibling, "obj"));
        File.WriteAllText(Path.Combine(sibling, "Sibling.Tests.csproj"), SiblingProject);
        File.WriteAllText(Path.Combine(sibling, "SiblingChecks.cs"), SiblingChecks);

        var cache = Path.Combine(fixture.Root, "cache", "mstest.testframework", "3.8.3", "lib", "net8.0");
        Directory.CreateDirectory(cache);
        EmitFixture.Emit(cache, "Microsoft.VisualStudio.TestPlatform.TestFramework", StubSource, Path.Combine(fixture.Root, "Stub.cs"));

        var projectFile = Path.Combine(sibling, "Sibling.Tests.csproj");
        File.WriteAllText(Path.Combine(sibling, "obj", "project.assets.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["version"] = 3,
            ["targets"] = new Dictionary<string, object>
            {
                ["net10.0"] = new Dictionary<string, object>
                {
                    ["MSTest.TestFramework/3.8.3"] = new Dictionary<string, object>
                    {
                        ["type"] = "package",
                        ["compile"] = new Dictionary<string, object> { ["lib/net8.0/Microsoft.VisualStudio.TestPlatform.TestFramework.dll"] = new Dictionary<string, object>() },
                    },
                },
            },
            ["libraries"] = new Dictionary<string, object>
            {
                ["MSTest.TestFramework/3.8.3"] = new Dictionary<string, object>
                {
                    ["type"] = "package",
                    ["path"] = "mstest.testframework/3.8.3",
                },
            },
            ["packageFolders"] = new Dictionary<string, object> { [Path.Combine(fixture.Root, "cache") + Path.DirectorySeparatorChar] = new Dictionary<string, object>() },
            ["project"] = new Dictionary<string, object> { ["restore"] = new Dictionary<string, object> { ["projectPath"] = projectFile } },
        }));

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        var legacyCall = Assert.Single(slice.MethodCalls!, row => row.Path.Contains("LegacyChecks", StringComparison.Ordinal) && (row.TargetId ?? "").Contains("AreEqual", StringComparison.Ordinal));
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, legacyCall.EvidenceKind);
        Assert.Equal("pkg:nuget/MSTest.TestFramework@2.2.10", legacyCall.Purl);

        var siblingCall = Assert.Single(slice.MethodCalls!, row => row.Path.Contains("SiblingChecks", StringComparison.Ordinal) && (row.TargetId ?? "").Contains("AreEqual", StringComparison.Ordinal));
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, siblingCall.EvidenceKind);
        Assert.Equal("pkg:nuget/MSTest.TestFramework@3.8.3", siblingCall.Purl);
    }
}
