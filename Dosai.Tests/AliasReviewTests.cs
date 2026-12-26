using Depscan;
using Depscan.Model;
using Depscan.Projects;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Review findings against the extern alias plans (PR #169): a plan compilation named after
///     its project keeps <c>InternalsVisibleTo</c> working (R1), the family keeps taking the
///     files of an aliased project that no alias names (A1), a project's own
///     <c>&lt;Compile Include&gt;</c> links join its plan compilation (A2), and a third project
///     of the family that uses an aliased project without an alias keeps binding (A3). The
///     trees are restored and not built, in the style of the issue #157 tests.
/// </summary>
public class AliasReviewTests
{
    private const string ClockSource = "namespace Clock { public static class Instant { public static long Now(long seconds) => seconds; } }";

    private const string VendSource = "namespace Vendor { public static class Tool { public static int Run(int x) => x; } }";

    private const string AliasedVendSource = "namespace AliasedVendor { public static class Tool { public static int Run(int x) => x + 1; } }";

    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-alias-review-" + Guid.NewGuid().ToString("N"));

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

    private static void EmitPackage(string root, string id, string source)
    {
        var directory = System.IO.Path.Combine(root, "pkgs", id.ToLowerInvariant(), "1.0.0", "lib", "net11.0");
        Directory.CreateDirectory(directory);
        global::Dosai.Tests.EmitFixture.Emit(directory, id, source, id + ".cs");
    }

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
    public void Methods_InternalsVisibleTo_KeepsInternalAccessFromAnAliasPlanProject()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "Core", string.Empty, []);
        Write(System.IO.Path.Combine(fixture.Path, "Core"), "Helper.cs", """
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("App1")]
namespace Core;
public static class Helper { public static int Do(int x) => x; internal static int Secret(int x) => x + 1; }
public static class Api { internal static int Hidden() => 7; }
""");
        WriteProject(fixture.Path, "App1", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
    <ProjectReference Include="../Core/Core.csproj" />
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(fixture.Path, "App1"), "Program.cs", """
extern alias Time;
namespace App1;
public static class Gateway
{
    public static long Now() => Time::Clock.Instant.Now(1);
    public static int Public() => Core.Helper.Do(2);
    public static int InternalCall() => Core.Helper.Secret(3);
    public static int HiddenCall() => Core.Api.Hidden();
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var aliased = CallIn(slice, "App1", "Now", 5);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, aliased.EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App1", "Do", 6).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App1", "Secret", 7).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App1", "Hidden", 8).EvidenceKind);
        // The plan compilation carries the project's assembly name for the friend check, and
        // every output field still names the shared compilation.
        var own = Assert.Single(slice.Methods!, method => method.Name == "InternalCall");
        Assert.StartsWith("Dosai.SourceAnalysis.CSharp,", own.Assembly, StringComparison.Ordinal);
        Assert.Equal("Dosai.SourceAnalysis.CSharp.dll", own.Module);
        Assert.DoesNotContain(slice.Diagnostics!, diagnostic => diagnostic.Contains("no reference of their project carries", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_InternalsVisibleTo_NamesAProjectThatIsItselfAnAliasPlan()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "Lib", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(fixture.Path, "Lib"), "Catalogue.cs", """
extern alias Time;
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]
namespace LibNs;
public class Thing { }
public static class Catalogue
{
    public static long Use(Time::Clock.Instant i) => i.Value;
    internal static int Inner() => 5;
}
""");
        WriteProject(fixture.Path, "Tests", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Hour" />
    <ProjectReference Include="../Lib/Lib.csproj" />
""", ("Clock", "Hour"));
        Write(System.IO.Path.Combine(fixture.Path, "Tests"), "Program.cs", """
extern alias Hour;
namespace Tests;
public static class Checks
{
    public static long Use() => LibNs.Catalogue.Use(null);
    public static int Inner() => LibNs.Catalogue.Inner();
    public static long Hour() => Hour::Clock.Instant.Now(9);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "Tests", "Use", 5).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "Tests", "Inner", 6).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "Tests", "Now", 7).EvidenceKind);
    }

    /// <summary>
    ///     A well-formed public key blob of a 1024-bit RSA key: the header the strong-name tools
    ///     write, then a fixed modulus. Binding reads the key and never verifies a signature.
    /// </summary>
    private static string FriendPublicKey() =>
        "0024000004800000940000000602000000240000525341310004000001000100"
        + Convert.ToHexString(Enumerable.Range(0, 128).Select(index => (byte)((index * 37) + 11)).ToArray());

    /// <summary>Core grants App1 its internals under <paramref name="friendDeclaration" />; App1 is an alias plan.</summary>
    private static void WriteStrongNamedFriendTree(string root, string friendDeclaration)
    {
        EmitPackage(root, "Clock", ClockSource);
        WriteProject(root, "Core", string.Empty, []);
        Write(System.IO.Path.Combine(root, "Core"), "Helper.cs", $$"""
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("{{friendDeclaration}}")]
namespace Core;
public static class Helper { public static int Do(int x) => x; internal static int Secret(int x) => x + 1; }
""");
        WriteProject(root, "App1", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
    <ProjectReference Include="../Core/Core.csproj" />
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(root, "App1"), "Program.cs", """
extern alias Time;
namespace App1;
public static class Gateway
{
    public static long Now() => Time::Clock.Instant.Now(1);
    public static int Public() => Core.Helper.Do(2);
    public static int InternalCall() => Core.Helper.Secret(3);
}
""");
    }

    [Fact]
    public void Methods_StrongNamedInternalsVisibleTo_TakesTheKeyTheDeclarationNames()
    {
        using var fixture = new TempDir();
        WriteStrongNamedFriendTree(fixture.Path, "App1, PublicKey=" + FriendPublicKey());

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App1", "Do", 6).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App1", "Secret", 7).EvidenceKind);
        Assert.DoesNotContain(slice.Diagnostics!, diagnostic => diagnostic.Contains("InternalsVisibleTo", StringComparison.Ordinal));
    }

    [Fact]
    public void Methods_StrongNamedInternalsVisibleToWithAnUnreadableKey_ReportsADiagnostic()
    {
        using var fixture = new TempDir();
        WriteStrongNamedFriendTree(fixture.Path, "App1, PublicKey=00240000zz");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App1", "Do", 6).EvidenceKind);
        Assert.NotEqual(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App1", "Secret", 7).EvidenceKind);
        Assert.Contains(slice.Diagnostics!, diagnostic => diagnostic.Contains("InternalsVisibleTo", StringComparison.Ordinal) && diagnostic.Contains("public key that could not be read", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("App1", "App1", false)]
    [InlineData("Other, PublicKey=00", "App1", false)]
    [InlineData("app1, PublicKey=0a0B", "App1", true)]
    public void FriendKey_ReadsTheKeyOfTheNamedFriendOnly(string declaration, string friend, bool hasKey)
    {
        var key = AliasCompilations.FriendKey(declaration, friend);
        Assert.Equal(hasKey, key is { IsDefaultOrEmpty: false });
    }

    [Fact]
    public void Methods_VendoredDllWithoutAnAlias_StaysWithTheFamily()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "App1", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
    <Reference Include="Vend"><HintPath>lib/Vend.dll</HintPath></Reference>
    <Reference Include="AliasedVend" Aliases="Tool"><HintPath>lib/AliasedVend.dll</HintPath></Reference>
""", ("Clock", "Time"));
        Directory.CreateDirectory(System.IO.Path.Combine(fixture.Path, "App1", "lib"));
        global::Dosai.Tests.EmitFixture.Emit(System.IO.Path.Combine(fixture.Path, "App1", "lib"), "Vend", VendSource, "Vend.cs");
        global::Dosai.Tests.EmitFixture.Emit(System.IO.Path.Combine(fixture.Path, "App1", "lib"), "AliasedVend", AliasedVendSource, "AliasedVend.cs");
        Write(System.IO.Path.Combine(fixture.Path, "App1"), "Program.cs", """
extern alias Time;
extern alias Tool;
namespace App1;
public static class Gateway
{
    public static long Now() => Time::Clock.Instant.Now(1);
    public static int Vended() => Vendor.Tool.Run(2);
    public static int Aliased() => Tool::AliasedVendor.Tool.Run(3);
}
""");
        WriteProject(fixture.Path, "App2", """    <Reference Include="Vend"><HintPath>../App1/lib/Vend.dll</HintPath></Reference>""", []);
        Write(System.IO.Path.Combine(fixture.Path, "App2"), "Program.cs", """
namespace App2;
public static class Gateway
{
    public static int Vended() => Vendor.Tool.Run(4);
    public static int Aliased() => AliasedVendor.Tool.Run(5);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The DLL no alias names stays with the family, so the other project keeps binding.
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App2", "Vendor", 4).EvidenceKind);
        // The aliased DLL stays with its project: the other project cannot bind it.
        Assert.NotEqual(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App2", "Run", 5).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App1", "Vendor", 7).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App1", "Run", 8).EvidenceKind);
    }

    [Fact]
    public void Methods_LooseLinkedFiles_StayInTheAliasPlanCompilation()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        Write(System.IO.Path.Combine(fixture.Path, "Shared"), "Guard.cs", """
global using SharedNs;
namespace SharedNs;
internal static class Guard { public static int NotNull(object value) => 1; }
""");
        WriteProject(fixture.Path, "A", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
    <Compile Include="../Shared/*.cs" />
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(fixture.Path, "A"), "Program.cs", """
extern alias Time;
namespace A;
public static class Gateway
{
    public static long Now() => Time::Clock.Instant.Now(1);
    public static int Guarded() => Guard.NotNull(2);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "A", "Now", 5).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "A", "NotNull", 6).EvidenceKind);
    }

    /// <summary>
    ///     Lib gives a package an alias, Mid references Lib without one, and App references Lib
    ///     under the alias <c>L</c> and Mid without one.
    /// </summary>
    private static void WriteThirdProjectTree(string root)
    {
        EmitPackage(root, "Clock", ClockSource);
        WriteProject(root, "Lib", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(root, "Lib"), "Api.cs", """
extern alias Time;
namespace LibNs;
public class Thing { }
public static class Api
{
    public static long Use(Time::Clock.Instant i) => i.Value;
    public static long Take(Thing t) => 1;
}
""");
        WriteProject(root, "Mid", """    <ProjectReference Include="../Lib/Lib.csproj" />""", []);
        Write(System.IO.Path.Combine(root, "Mid"), "Mid.cs", """
namespace MidNs;
public static class M { public static long Go(LibNs.Thing t) => LibNs.Api.Take(t); }
""");
        WriteProject(root, "App", """
    <PackageReference Include="Clock" Version="1.0.0" />
    <ProjectReference Include="../Lib/Lib.csproj" Aliases="L" />
    <ProjectReference Include="../Mid/Mid.csproj" />
""", ("Clock", null));
        Write(System.IO.Path.Combine(root, "App"), "Program.cs", """
extern alias L;
namespace App;
public static class Gateway
{
    public static long A() => L::LibNs.Api.Use(null);
    public static long B() => L::LibNs.Api.Take(null);
    public static long C() => MidNs.M.Go(null);
}
""");
    }

    [Fact]
    public void Methods_ThirdProjectWithoutAnAlias_KeepsBindingThroughTheAliasedOne()
    {
        using var fixture = new TempDir();
        WriteThirdProjectTree(fixture.Path);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App", "Use", 5).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App", "Take", 6).EvidenceKind);
        // The third project's method keeps its signature complete, so the call through it binds.
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App", "Go", 7).EvidenceKind);
    }

    [Fact]
    public void Methods_CompileIncludeWithRepeatedGlobstars_FinishesQuickly()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        var deep = System.IO.Path.Combine([fixture.Path, "Shared", .. Enumerable.Range(0, 12).Select(index => "d" + index)]);
        Write(deep, "Guard.cs", "namespace SharedNs; internal static class Guard { public static int NotNull(object value) => 1; }");
        WriteProject(fixture.Path, "A", $"""
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
    <Compile Include="../{string.Concat(Enumerable.Repeat("**/", 30))}nomatch.cs" />
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(fixture.Path, "A"), "Program.cs", """
extern alias Time;
namespace A;
public static class Gateway
{
    public static long Now() => Time::Clock.Instant.Now(1);
}
""");
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"analysis took {watch.Elapsed}");
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "A", "Now", 5).EvidenceKind);
    }

    // A plan compilation sees a binding compilation through a retargeting assembly symbol of
    // its own, which the rename table did not know: calls into Lib named "Lib, Version=0.0.0.0"
    // and "Lib.dll" in MethodCalls.
    [Fact]
    public void Methods_BindingCompilationNames_NeverReachTheOutput()
    {
        using var fixture = new TempDir();
        WriteThirdProjectTree(fixture.Path);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var intoTree = slice.MethodCalls!.Where(call => call.CalledMethod is { } called && (called.Contains("LibNs", StringComparison.Ordinal) || called.Contains("MidNs", StringComparison.Ordinal))).ToList();
        Assert.NotEmpty(intoTree);
        Assert.All(intoTree, call =>
        {
            Assert.StartsWith("Dosai.SourceAnalysis.CSharp,", call.Assembly, StringComparison.Ordinal);
            Assert.Equal("Dosai.SourceAnalysis.CSharp.dll", call.Module);
        });
        Assert.All(slice.Methods!, method =>
        {
            Assert.StartsWith("Dosai.SourceAnalysis.CSharp,", method.Assembly, StringComparison.Ordinal);
            Assert.Equal("Dosai.SourceAnalysis.CSharp.dll", method.Module);
        });
        var json = System.Text.Json.JsonSerializer.Serialize(slice);
        foreach (var project in new[] { "Lib", "Mid", "App" })
        {
            Assert.DoesNotContain($"\"{project}, Version=", json, StringComparison.Ordinal);
            Assert.DoesNotContain($"\"{project}.dll\"", json, StringComparison.Ordinal);
        }
    }

    // App2 references App1/lib/Vend.dll by path. A different Vend.dll under App1 (here one that
    // sorts first, so it would win the family's one slot per name) is not the file App2
    // references and stays with App1.
    [Fact]
    public void Methods_FileReferenceAdmitsOnlyTheReferencedPathToTheFamily()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "App1", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
""", ("Clock", "Time"));
        Directory.CreateDirectory(System.IO.Path.Combine(fixture.Path, "App1", "a"));
        Directory.CreateDirectory(System.IO.Path.Combine(fixture.Path, "App1", "lib"));
        global::Dosai.Tests.EmitFixture.Emit(System.IO.Path.Combine(fixture.Path, "App1", "a"), "Vend", "namespace OtherVendor { public static class Tool { public static int Run(int x) => x; } }", "Other.cs");
        global::Dosai.Tests.EmitFixture.Emit(System.IO.Path.Combine(fixture.Path, "App1", "lib"), "Vend", VendSource, "Vend.cs");
        Write(System.IO.Path.Combine(fixture.Path, "App1"), "Program.cs", """
extern alias Time;
namespace App1;
public static class Gateway { public static long Now() => Time::Clock.Instant.Now(1); }
""");
        WriteProject(fixture.Path, "App2", """    <Reference Include="Vend"><HintPath>../App1/lib/Vend.dll</HintPath></Reference>""", []);
        Write(System.IO.Path.Combine(fixture.Path, "App2"), "Program.cs", """
namespace App2;
public static class Gateway
{
    public static int Vended() => Vendor.Tool.Run(4);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App2", "Vendor", 4).EvidenceKind);
    }

    // S and S2 are alias plans the family references, and S references S2. S's binding must
    // reference S2's binding: S's signatures name S2's types, and a project that calls through
    // them binds only when those types resolve.
    [Fact]
    public void Methods_SiblingPlansThatReferenceEachOther_BindThroughEachOthersBindings()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "S2", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(fixture.Path, "S2"), "Box.cs", """
extern alias Time;
namespace S2Ns;
public class Box { public long V(Time::Clock.Instant i) => 1; }
public static class Factory { public static Box Make() => new Box(); }
""");
        WriteProject(fixture.Path, "S", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Hour" />
    <ProjectReference Include="../S2/S2.csproj" />
""", ("Clock", "Hour"));
        Write(System.IO.Path.Combine(fixture.Path, "S"), "Api.cs", """
extern alias Hour;
namespace SNs;
public static class Api
{
    public static S2Ns.Box Get() => S2Ns.Factory.Make();
    public static long H(Hour::Clock.Instant i) => 2;
}
""");
        WriteProject(fixture.Path, "App", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Tick" />
    <ProjectReference Include="../S/S.csproj" />
""", ("Clock", "Tick"));
        Write(System.IO.Path.Combine(fixture.Path, "App"), "Program.cs", """
extern alias Tick;
namespace App;
public static class Gateway
{
    public static long A() => SNs.Api.Get().V(null);
    public static long B() => SNs.Api.H(null);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App", "Get", 5).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App", "V", 5).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App", "H", 6).EvidenceKind);
    }

    private const string AliasedProgram = """
extern alias Time;
namespace A;
public static class Gateway
{
    public static long Now() => Time::Clock.Instant.Now(1);
    public static int Use() => Guard.NotNull(2);
}
""";

    private const string GuardSource = "namespace A; internal static class Guard { public static int NotNull(object value) => 1; }";

    // The build compiles Common/Guard.cs into A as well, so A's internal call binds in A's
    // own compilation, not through Common's assembly.
    [Fact]
    public void Methods_CompileIncludeIntoAnotherProjectsDirectory_JoinsThePlan()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "Common", string.Empty, []);
        Write(System.IO.Path.Combine(fixture.Path, "Common"), "Guard.cs", GuardSource);
        WriteProject(fixture.Path, "A", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
    <Compile Include="../Common/Guard.cs" />
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(fixture.Path, "A"), "Program.cs", AliasedProgram);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "A", "NotNull", 6).EvidenceKind);
    }

    // Two files declare the same internal Guard; the project's build takes one out, so the call
    // binds to the other instead of to an ambiguous pair.
    [Theory]
    [InlineData("""    <Compile Remove="Legacy/**" />""", "A/Legacy")]
    [InlineData("""    <Compile Include="../Shared/*.cs" Exclude="../Shared/Old.cs" />""", "Shared")]
    public void Methods_CompileRemoveAndExclude_TakeFilesOutOfThePlan(string items, string duplicateDirectory)
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        if (duplicateDirectory == "Shared")
        {
            Write(System.IO.Path.Combine(fixture.Path, "Shared"), "Guard.cs", GuardSource);
        }
        else
        {
            Write(System.IO.Path.Combine(fixture.Path, "A"), "Guard.cs", GuardSource);
        }

        Write(System.IO.Path.Combine(fixture.Path, duplicateDirectory), "Old.cs", GuardSource);
        WriteProject(fixture.Path, "A", $"""
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
{items}
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(fixture.Path, "A"), "Program.cs", AliasedProgram);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "A", "NotNull", 6).EvidenceKind);
    }

    // App is an alias plan and App.Shared sits beside it with a name that starts with App's.
    // App.Shared's build output belongs to App.Shared, not to App's plan: the family takes it
    // without any other project referencing the file.
    [Fact]
    public void Methods_SiblingDirectoryThatSharesThePlansNamePrefix_StaysWithTheFamily()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "App", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(fixture.Path, "App"), "Program.cs", """
extern alias Time;
namespace App;
public static class Gateway { public static long Now() => Time::Clock.Instant.Now(1); }
""");
        WriteProject(fixture.Path, "App.Shared", string.Empty, []);
        var output = System.IO.Path.Combine(fixture.Path, "App.Shared", "bin", "Debug", "net11.0");
        Directory.CreateDirectory(output);
        global::Dosai.Tests.EmitFixture.Emit(output, "Vend", VendSource, "Vend.cs");
        Write(System.IO.Path.Combine(fixture.Path, "App.Shared"), "Program.cs", """
namespace AppShared;
public static class Gateway
{
    public static int Vended() => Vendor.Tool.Run(4);
}
""");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App.Shared", "Vendor", 4).EvidenceKind);
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "App", "Now", 3).EvidenceKind);
    }

    [Fact]
    public void Methods_CompileIncludeThroughAProperty_IsNamedOnceInADiagnostic()
    {
        using var fixture = new TempDir();
        EmitPackage(fixture.Path, "Clock", ClockSource);
        WriteProject(fixture.Path, "A", """
    <PackageReference Include="Clock" Version="1.0.0" Aliases="Time" />
    <Compile Include="$(SharedDir)/*.cs" />
    <Compile Include="$(OtherDir)/*.cs" />
""", ("Clock", "Time"));
        Write(System.IO.Path.Combine(fixture.Path, "A"), "Program.cs", AliasedProgram);
        Write(System.IO.Path.Combine(fixture.Path, "A"), "Guard.cs", GuardSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Single(slice.Diagnostics!, diagnostic => diagnostic.Contains("<Compile> item of A.csproj names its files through an MSBuild property", StringComparison.Ordinal));
        Assert.Equal(AnalysisEvidenceKind.SourceRoslynDirect, CallIn(slice, "A", "Now", 5).EvidenceKind);
    }
}
