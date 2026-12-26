using Depscan;
using Depscan.Crypto;
using Depscan.DataFlow;
using Depscan.Model;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #157: a call written through an <c>extern alias</c> bound nowhere, because every
///     reference entered the compilation without the alias its project gives it, and every
///     project of a target family shared that one compilation. These trees are restored (each
///     project has its <c>obj/project.assets.json</c>, its package in a package folder under the
///     scan root) and not built, and each would build with no errors. <c>Clock</c> is a package;
///     <c>FakeClock</c> is a vendored DLL that declares the same <c>Clock.Instant</c> type, which is
///     why the build aliases it.
/// </summary>
public class Issue157ExternAliasTests
{
    private const string ClockSource = "namespace Clock { public static class Instant { public static long Now(long seconds) => seconds; } }";

    private const string FakeClockSource = "namespace Clock { public static class Instant { public static string Now(long seconds) => \"fake\"; } }";

    private const string JsonSource = """
namespace Newtonsoft.Json
{
    public static class JsonConvert
    {
        public static object DeserializeObject(string value) => value;
        public static string SerializeObject(object value) => value.ToString();
    }
}
""";

    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue157-" + Guid.NewGuid().ToString("N"));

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
        var file = System.IO.Path.Combine(directory, name);
        File.WriteAllText(file, content);
        return file;
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    /// <summary>Emits a package's assembly into <c>pkgs/&lt;id&gt;/&lt;version&gt;/lib/net11.0</c> under the root.</summary>
    private static void EmitPackage(string root, string id, string source)
    {
        var directory = System.IO.Path.Combine(root, "pkgs", id.ToLowerInvariant(), "1.0.0", "lib", "net11.0");
        Directory.CreateDirectory(directory);
        global::Dosai.Tests.EmitFixture.Emit(directory, id, source, id + ".cs");
    }

    /// <summary>
    ///     Writes <c>&lt;project&gt;/&lt;project&gt;.csproj</c> with the given items and, when
    ///     <paramref name="packages" /> is not null, its restore output: each package with its
    ///     compile asset, and the asset's <c>aliases</c> where the package reference gives some.
    /// </summary>
    private static void WriteProject(string root, string project, string items, params (string Id, string? Aliases)[]? packages)
    {
        var directory = System.IO.Path.Combine(root, project);
        var projectFile = Write(directory, project + ".csproj", $"""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
  <ItemGroup>
{items}
  </ItemGroup>
</Project>
""");
        if (packages is null)
        {
            return;
        }

        var target = string.Join(",", packages.Select(package => $$"""
"{{package.Id}}/1.0.0": { "type": "package", "compile": { "lib/net11.0/{{package.Id}}.dll": { {{(package.Aliases is null ? string.Empty : $"\"aliases\": \"{package.Aliases}\"")}} } } }
"""));
        var libraries = string.Join(",", packages.Select(package => $$"""
"{{package.Id}}/1.0.0": { "type": "package", "path": "{{package.Id.ToLowerInvariant()}}/1.0.0" }
"""));
        Write(System.IO.Path.Combine(directory, "obj"), "project.assets.json", $$"""
{
  "version": 3,
  "targets": { "net11.0": { {{target}} } },
  "libraries": { {{libraries}} },
  "packageFolders": { "{{Escape(System.IO.Path.Combine(root, "pkgs") + System.IO.Path.DirectorySeparatorChar)}}": {} },
  "project": { "restore": { "projectPath": "{{Escape(projectFile)}}" }, "frameworks": { "net11.0": {} } }
}
""");
    }

    private static MethodCalls CallIn(MethodsSlice slice, string project, string calledMethodPart, int line) =>
        Assert.Single(slice.MethodCalls!, call => call.Path == $"{project}/Program.cs" && call.LineNumber == line && call.CalledMethod is { } called && called.Contains(calledMethodPart, StringComparison.Ordinal));

    [Fact]
    public void Methods_PackageAliasedInOneProject_BindsTheAliasedAndThePlainProject()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "App1", """    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(fixture.Path, "App1"), "Program.cs", """
extern alias Time;
namespace App1;
public static class Program
{
    public static long Main() => Time::Clock.Instant.Now(1);
}
""");
        WriteProject(fixture.Path, "App2", """    <PackageReference Include="Clock" Version="1.0.0" />""", ("Clock", null));
        Write(System.IO.Path.Combine(fixture.Path, "App2"), "Program.cs", """
namespace App2;
public static class Program
{
    public static long Main() => Clock.Instant.Now(2);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        foreach (var (project, line) in new[] { ("App1", 5), ("App2", 4) })
        {
            var call = CallIn(slice, project, "Now", line);
            Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, call.EvidenceKind);
            Assert.Equal("Clock", call.Namespace);
            Assert.StartsWith("Clock,", call.Assembly, StringComparison.Ordinal);
            Assert.Equal("pkg:nuget/Clock@1.0.0", call.Purl);
        }

        Assert.DoesNotContain(slice.Diagnostics!, diagnostic => diagnostic.Contains("no reference of their project carries", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_AliasedVendoredDllInOneProject_LeavesAnotherProjectsCallBound()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "App2", """    <PackageReference Include="Clock" Version="1.0.0" />""", ("Clock", null));
        Write(System.IO.Path.Combine(fixture.Path, "App2"), "Program.cs", """
namespace App2;
public static class Program
{
    public static long Main() => Clock.Instant.Now(2);
}
""");
        WriteProject(fixture.Path, "App6", """    <Reference Include="FakeClock" Aliases="Fake"><HintPath>lib/FakeClock.dll</HintPath></Reference>""", []);
        Directory.CreateDirectory(System.IO.Path.Combine(fixture.Path, "App6", "lib"));
        global::Dosai.Tests.EmitFixture.Emit(System.IO.Path.Combine(fixture.Path, "App6", "lib"), "FakeClock", FakeClockSource, "FakeClock.cs");
        Write(System.IO.Path.Combine(fixture.Path, "App6"), "Program.cs", """
extern alias Fake;
namespace App6;
public static class Program
{
    public static string Main() => Fake::Clock.Instant.Now(6);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var plain = CallIn(slice, "App2", "Now", 4);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, plain.EvidenceKind);
        Assert.StartsWith("Clock,", plain.Assembly, StringComparison.Ordinal);
        Assert.Equal("pkg:nuget/Clock@1.0.0", plain.Purl);
        var aliased = CallIn(slice, "App6", "Now", 5);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, aliased.EvidenceKind);
        Assert.StartsWith("FakeClock,", aliased.Assembly, StringComparison.Ordinal);
        Assert.Null(aliased.Purl);
    }

    [Fact]
    public void Methods_PlainCallBesideAnAliasedPackage_BindsTheVendoredDllAndNotThePackage()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "App4", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
    <Reference Include="FakeClock"><HintPath>lib/FakeClock.dll</HintPath></Reference>
""", ("Clock", "Time"));
        Directory.CreateDirectory(System.IO.Path.Combine(fixture.Path, "App4", "lib"));
        global::Dosai.Tests.EmitFixture.Emit(System.IO.Path.Combine(fixture.Path, "App4", "lib"), "FakeClock", FakeClockSource, "FakeClock.cs");
        Write(System.IO.Path.Combine(fixture.Path, "App4"), "Program.cs", """
extern alias Time;
namespace App4;
public static class Program
{
    public static long Aliased() => Time::Clock.Instant.Now(4);
    public static string Plain() => Clock.Instant.Now(44);
}
""");
        WriteProject(fixture.Path, "App2", """    <PackageReference Include="Clock" Version="1.0.0" />""", ("Clock", null));
        Write(System.IO.Path.Combine(fixture.Path, "App2"), "Program.cs", """
namespace App2;
public static class Program
{
    public static long Main() => Clock.Instant.Now(2);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var aliased = CallIn(slice, "App4", "Now", 5);
        Assert.StartsWith("Clock,", aliased.Assembly, StringComparison.Ordinal);
        Assert.Equal("pkg:nuget/Clock@1.0.0", aliased.Purl);
        // The build binds the plain call to the vendored DLL; the package must not be credited.
        var plain = CallIn(slice, "App4", "Now", 6);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, plain.EvidenceKind);
        Assert.StartsWith("FakeClock,", plain.Assembly, StringComparison.Ordinal);
        Assert.Null(plain.Purl);
        // App4's lib/ is App4's alone: App2 still binds the package.
        var other = CallIn(slice, "App2", "Now", 4);
        Assert.StartsWith("Clock,", other.Assembly, StringComparison.Ordinal);
        Assert.Equal("pkg:nuget/Clock@1.0.0", other.Purl);
    }

    [Fact]
    public void Methods_ProjectReferenceAlias_BindsTheReferencedProjectsMethod()
    {
        using var fixture = new TempDir();
        WriteProject(fixture.Path, "Lib", string.Empty, []);
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Catalogue.cs", """
namespace Shelf;
public static class Catalogue { public static string Name() => "shelf"; }
""");
        WriteProject(fixture.Path, "App5", """    <ProjectReference Include="../Lib/Lib.csproj" Aliases="Shelves" />""", []);
        Write(System.IO.Path.Combine(fixture.Path, "App5"), "Program.cs", """
extern alias Shelves;
namespace App5;
public static class Program
{
    public static string Main() => Shelves::Shelf.Catalogue.Name();
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var call = CallIn(slice, "App5", "Name", 5);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, call.EvidenceKind);
        Assert.Equal("Shelf.Catalogue.Name():string", call.TargetId);
        Assert.Contains(slice.CallGraph!.Edges, edge => edge.SourceId == "App5.Program.Main():string" && edge.TargetId == "Shelf.Catalogue.Name():string");
        Assert.DoesNotContain(slice.DeadCode ?? [], dead => dead.NodeId == "Shelf.Catalogue.Name():string");
    }

    [Fact]
    public void Methods_AliasesFromAnImportedFile_ApplyToTheProject()
    {
        using var fixture = new TempDir();
        // The Reference item, with its alias as a child element, comes from Directory.Build.props.
        Write(fixture.Path, "Directory.Build.props", """
<Project>
  <ItemGroup>
    <Reference Include="FakeClock">
      <HintPath>lib/FakeClock.dll</HintPath>
      <Aliases>Fake</Aliases>
    </Reference>
  </ItemGroup>
</Project>
""");
        WriteProject(fixture.Path, "App", string.Empty, []);
        Directory.CreateDirectory(System.IO.Path.Combine(fixture.Path, "App", "lib"));
        global::Dosai.Tests.EmitFixture.Emit(System.IO.Path.Combine(fixture.Path, "App", "lib"), "FakeClock", FakeClockSource, "FakeClock.cs");
        Write(System.IO.Path.Combine(fixture.Path, "App"), "Program.cs", """
extern alias Fake;
namespace App;
public static class Program
{
    public static string Main() => Fake::Clock.Instant.Now(7);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var call = CallIn(slice, "App", "Now", 5);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, call.EvidenceKind);
        Assert.StartsWith("FakeClock,", call.Assembly, StringComparison.Ordinal);
    }

    [Fact]
    public void Methods_ExternAliasNoReferenceCarries_KeepsTheNamespaceAndNamesTheAlias()
    {
        using var fixture = new TempDir();
        // Not restored, and the project gives no alias: the directive has nothing to name.
        WriteProject(fixture.Path, "App", """    <PackageReference Include="Clock" Version="1.0.0" />""", null);
        Write(System.IO.Path.Combine(fixture.Path, "App"), "Program.cs", """
extern alias Time;
namespace App;
public static class Program
{
    public static long Main() => Time::Clock.Instant.Now(1);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var call = CallIn(slice, "App", "Now", 5);
        Assert.Equal(AnalysisEvidenceKind.SourceUnresolved, call.EvidenceKind);
        Assert.Equal("Clock", call.Namespace);
        Assert.Equal("Unresolved:Clock.Instant.Now", call.TargetId);
        Assert.Contains(slice.Diagnostics!, diagnostic => diagnostic.Contains("no reference of their project carries", StringComparison.Ordinal)
                                                        && diagnostic.Contains("Time (App/App.csproj)", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_UsingAliasQualifier_StaysOnTheUnresolvedName()
    {
        using var fixture = new TempDir();
        // A using alias stands for a namespace of its own, so its qualifier is not dropped the
        // way an extern alias's is (generated gRPC code writes `pbr::FileDescriptor`).
        WriteProject(fixture.Path, "App", """    <PackageReference Include="Clock" Version="1.0.0" />""", null);
        Write(System.IO.Path.Combine(fixture.Path, "App"), "Program.cs", """
using pbr = global::Clock.Reflection;
namespace App;
public static class Program
{
    public static long Main() => pbr::Descriptor.Read(1);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var call = CallIn(slice, "App", "Read", 5);
        Assert.Equal(AnalysisEvidenceKind.SourceUnresolved, call.EvidenceKind);
        Assert.Equal("Unresolved:pbr::Descriptor.Read", call.TargetId);
    }

    [Fact]
    public void Methods_RestoredTreeWithAnUnresolvedCall_DoesNotAdviseRestoring()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "App", """    <PackageReference Include="Clock" Version="1.0.0" />""", ("Clock", null));
        Write(System.IO.Path.Combine(fixture.Path, "App"), "Program.cs", """
namespace App;
public static class Program
{
    public static long Main() => Clock.Calendar.Today(1);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var binding = Assert.Single(slice.Diagnostics!, diagnostic => diagnostic.StartsWith("Semantic binding failed", StringComparison.Ordinal));
        Assert.DoesNotContain("--restore/--build", binding, StringComparison.Ordinal);
    }

    private static void WriteJsonApp(string root, bool aliased)
    {
        EmitPackage(root, "Newtonsoft.Json", JsonSource);
        WriteProject(root, "App", $"""    <PackageReference Include="Newtonsoft.Json" Version="1.0.0"{(aliased ? " Aliases=\"Json\"" : string.Empty)} />""", ("Newtonsoft.Json", aliased ? "Json" : null));
        Write(System.IO.Path.Combine(root, "App"), "Program.cs", $$"""
{{(aliased ? "extern alias Json;" : string.Empty)}}
using System;
using System.Security.Cryptography;
using {{(aliased ? "Json::" : string.Empty)}}Newtonsoft.Json;

public static class Program
{
    public static void Main()
    {
        var value = JsonConvert.DeserializeObject(Console.ReadLine());
        var key = Rfc2898DeriveBytes.Pbkdf2(JsonConvert.SerializeObject(value), new byte[16], 1000, HashAlgorithmName.SHA1, 32);
        Console.WriteLine(key.Length);
    }
}
""");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_PackageAlias_KeepsTheDeserializationFlow(bool aliased)
    {
        using var fixture = new TempDir();
        WriteJsonApp(fixture.Path, aliased);

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        Assert.Contains(result.Slices, slice => slice.SinkCategory == "deserialization");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Crypto_PackageAlias_KeepsTheFindingsOfACallFedThroughTheAlias(bool aliased)
    {
        using var fixture = new TempDir();
        WriteJsonApp(fixture.Path, aliased);

        var result = CryptoAnalyzer.Analyze(fixture.Path);

        Assert.Contains(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-LOW-PBKDF2-ITERATIONS");
        Assert.Contains(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-WEAK-KDF-PRF");
    }
}
