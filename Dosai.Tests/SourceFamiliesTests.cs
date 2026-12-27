using Depscan;
using Depscan.Projects;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     The per-family partition behind issue #146: which family each of a mixed tree's files
///     analyzes in, where netstandard files compile for call binding, and the single-family
///     contract that keeps an agreeing tree's output byte-identical to the one compilation it
///     always built.
/// </summary>
public class SourceFamiliesTests : IDisposable
{
    private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-sourcefamilies-" + Guid.NewGuid().ToString("N"));

    public SourceFamiliesTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string Write(string directory, string name, string content)
    {
        directory = System.IO.Path.Combine(_root, directory);
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Csproj(string targetFramework, string extra = "") =>
        $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{targetFramework}</TargetFramework>{extra}</PropertyGroup></Project>\n";

    private SourceFamilies.PartitionPlan Partition(params string[] files) => SourceFamilies.PartitionSources(_root, files);

    [Fact]
    public void ASingleModernTreeIsOneFamilyAndKeepsTheRepresentative()
    {
        var modern = Write("app", "app.csproj", Csproj("net8.0"));
        var first = Write("app", "A.cs", "class A { }");
        var second = Write("lib", "lib.csproj", Csproj("net8.0-windows"));
        var third = Write("lib", "B.cs", "class B { }");

        var partition = Partition(first, third);

        Assert.True(partition.IsSingleFamily);
        var family = Assert.Single(partition.Families);
        Assert.Equal(SourceFamilies.FamilyKind.ModernNet, family.Kind);
        Assert.Equal([first, third], family.CSharpFiles);
        Assert.Empty(partition.Diagnostics);
    }

    [Fact]
    public void AModernTreeAtTwoLanguageVersionsIsOnePlanAtTheHighestAndNamesTheLowerProject()
    {
        // net8.0 builds C# 12 and net10.0 C# 14; one compilation holds one version, so the
        // family parses at C# 14 and the note names the project that builds lower.
        Write("app", "app.csproj", Csproj("net8.0"));
        var first = Write("app", "A.cs", "class A { }");
        Write("lib", "lib.csproj", Csproj("net10.0"));
        var third = Write("lib", "B.cs", "class B { }");

        var partition = Partition(first, third);

        Assert.True(partition.IsSingleFamily);
        var plan = Assert.Single(partition.Families);
        Assert.Equal(14, plan.Version!.Value.Major);
        Assert.Equal([first, third], plan.CSharpFiles);
        Assert.Empty(plan.BridgeCSharpFiles);
        Assert.Equal(14, partition.ParseVersion(first)!.Value.Major);
        var lower = Assert.Single(plan.LowerProjects);
        Assert.Equal("app/app.csproj", lower.Name.Replace('\\', '/'));
        Assert.Equal(12, lower.Version.Major);
        var note = Assert.Single(partition.Diagnostics);
        Assert.Contains("C# 14", note, StringComparison.Ordinal);
        Assert.Contains("app/app.csproj (C# 12)", note.Replace('\\', '/'), StringComparison.Ordinal);
    }

    [Fact]
    public void AFamilyWhoseProjectsAllBuildAtTheSameVersionHasNoVersionNote()
    {
        Write("app", "app.csproj", Csproj("net8.0"));
        var first = Write("app", "A.cs", "class A { }");
        Write("lib", "lib.csproj", Csproj("net8.0"));
        var second = Write("lib", "B.cs", "class B { }");

        var partition = Partition(first, second);

        Assert.Empty(partition.Diagnostics);
        Assert.Empty(Assert.Single(partition.Families).LowerProjects);
    }

    [Fact]
    public void ABridgedLibraryRaisesTheReceivingFamilysVersionToItsOwnAndNeverBelow()
    {
        // The netstandard library builds at C# 14 and a net48 project (C# 7.3) references it:
        // the net48 family parses at C# 14 so the library's trees keep their shape.
        Write("lib", "lib.csproj", Csproj("netstandard2.0", "<LangVersion>latest</LangVersion>"));
        var library = Write("lib", "Person.cs", "namespace Lib; public record Person(string Name);");
        Write("old", "old.csproj", Csproj("net48"));
        var old = Write("old", "Program.cs", "class P { }");

        var partition = Partition(library, old);

        var netFramework = partition.HomeByFile[old];
        Assert.Equal(SourceFamilies.FamilyKind.NetFramework, netFramework.Kind);
        Assert.Equal([library], netFramework.BridgeCSharpFiles);
        Assert.Equal(14, netFramework.Version!.Value.Major);
        Assert.Contains(netFramework.LowerProjects, project => project.Name.Replace('\\', '/') == "old/old.csproj" && project.Version.Major == 7);
    }

    [Fact]
    public void AFileBasedAppBesideAProjectIsItsOwnPlanAndBridgesOnlyItsProjectReferences()
    {
        Write("app", "app.csproj", Csproj("net8.0"));
        var library = Write("app", "A.cs", "class A { }");
        Write("other", "other.csproj", Csproj("net8.0"));
        var other = Write("other", "O.cs", "class O { }");
        var script = Write("tools", "report.cs", "#!/usr/bin/env dotnet\n#:project ../app/app.csproj\nSystem.Console.WriteLine(1);\n");

        var partition = Partition(library, other, script);

        Assert.Equal(2, partition.Families.Count);
        var projectPlan = partition.HomeByFile[library];
        var scriptPlan = partition.HomeByFile[script];
        Assert.NotSame(projectPlan, scriptPlan);
        Assert.True(scriptPlan.IsFileBasedApps);
        Assert.False(projectPlan.IsFileBasedApps);
        Assert.Equal(SourceFamilies.FamilyKind.ModernNet, scriptPlan.Kind);
        Assert.True(scriptPlan.Version!.Value.IsPreview);
        Assert.Equal(12, projectPlan.Version!.Value.Major);
        // The app never raises the project's version and is bridged nowhere; only the project
        // it names joins the app's plan.
        Assert.Empty(projectPlan.BridgeCSharpFiles);
        Assert.Equal([library], scriptPlan.BridgeCSharpFiles);
        Assert.Empty(scriptPlan.VbFiles);
    }

    [Fact]
    public void AMixedTreePartitionsNet4xFromModernWithoutBridging()
    {
        Write("legacy", "legacy.csproj", Csproj("net472"));
        var legacy = Write("legacy", "L.cs", "class L { }");
        Write("legacy2", "legacy2.csproj", Csproj("net48"));
        var legacyNewerFile = Write("legacy2", "L2.cs", "class L2 { }");
        Write("modern", "modern.csproj", Csproj("net8.0"));
        var modern = Write("modern", "M.cs", "class M { }");

        var partition = Partition(legacy, legacyNewerFile, modern);

        Assert.False(partition.IsSingleFamily);
        // Family order is fixed (modern first), and each family's moniker is its own most
        // modern target, never the other family's.
        Assert.Collection(partition.Families,
            family =>
            {
                Assert.Equal(SourceFamilies.FamilyKind.ModernNet, family.Kind);
                Assert.Equal("net8.0", family.Moniker);
                Assert.Equal([modern], family.CSharpFiles);
                Assert.Empty(family.BridgeCSharpFiles);
            },
            family =>
            {
                Assert.Equal(SourceFamilies.FamilyKind.NetFramework, family.Kind);
                Assert.Equal("net48", family.Moniker);
                Assert.Equal([legacy, legacyNewerFile], family.CSharpFiles);
                Assert.Empty(family.BridgeCSharpFiles);
            });
        Assert.Contains(partition.Diagnostics, diagnostic => diagnostic.Contains("source analysis compiles each against its own base", StringComparison.Ordinal));
    }

    [Fact]
    public void NetStandardFilesAnalyzeInTheirOwnFamilyAndBridgeIntoTheOthers()
    {
        Write("bridge", "bridge.csproj", Csproj("netstandard2.0"));
        var bridgeFile = Write("bridge", "V.cs", "class V { }");
        Write("modern", "modern.csproj", Csproj("net8.0"));
        var modernFile = Write("modern", "M.cs", "class M { }");
        Write("legacy", "legacy.csproj", Csproj("net48"));
        var legacyFile = Write("legacy", "L.cs", "class L { }");

        var partition = Partition(bridgeFile, modernFile, legacyFile);

        Assert.False(partition.IsSingleFamily);
        var modernFamily = partition.Families.Single(family => family.Kind == SourceFamilies.FamilyKind.ModernNet);
        var net4xFamily = partition.Families.Single(family => family.Kind == SourceFamilies.FamilyKind.NetFramework);
        var netStandardFamily = partition.Families.Single(family => family.Kind == SourceFamilies.FamilyKind.NetStandard);
        // Issue #154: the library analyzes against the netstandard reference assemblies, the
        // base its own build binds, and compiles into the other two families for call binding.
        Assert.Equal([modernFile], modernFamily.CSharpFiles);
        Assert.Equal([legacyFile], net4xFamily.CSharpFiles);
        Assert.Equal([bridgeFile], netStandardFamily.CSharpFiles);
        Assert.Equal([bridgeFile], modernFamily.BridgeCSharpFiles);
        Assert.Equal([bridgeFile], net4xFamily.BridgeCSharpFiles);
        Assert.Empty(netStandardFamily.BridgeCSharpFiles);
        Assert.Equal(netStandardFamily, partition.HomeByFile[bridgeFile]);
        Assert.Contains(partition.Diagnostics, diagnostic =>
            diagnostic.Contains("also compile into", StringComparison.Ordinal)
            && diagnostic.Contains("'net48' (1 file(s))", StringComparison.Ordinal)
            && diagnostic.Contains("restore", StringComparison.Ordinal));
    }

    [Fact]
    public void NetStandardBesideOnlyNet4xKeepsTheNetStandardFamilyAndBridgesIntoNet4x()
    {
        Write("bridge", "bridge.csproj", Csproj("netstandard2.0"));
        var bridgeFile = Write("bridge", "V.cs", "class V { }");
        Write("legacy", "legacy.csproj", Csproj("net48"));
        var legacyFile = Write("legacy", "L.cs", "class L { }");

        var partition = Partition(bridgeFile, legacyFile);

        Assert.False(partition.IsSingleFamily);
        var net4x = partition.Families.Single(family => family.Kind == SourceFamilies.FamilyKind.NetFramework);
        var netStandard = partition.Families.Single(family => family.Kind == SourceFamilies.FamilyKind.NetStandard);
        Assert.Equal([legacyFile], net4x.CSharpFiles);
        Assert.Equal([bridgeFile], net4x.BridgeCSharpFiles);
        Assert.Equal([bridgeFile], netStandard.CSharpFiles);
    }

    [Fact]
    public void AMultiTargetLibraryBridgesIntoEveryFamilyItsProjectDeclares()
    {
        // Issue #146 review (D1): Lib targets net48 and net8.0, so its representative is net8.0
        // and the net48 project that references it needs its trees in the net48 compilation.
        Write("lib", "lib.csproj", Csproj("net48;net8.0").Replace("<TargetFramework>net48;net8.0</TargetFramework>", "<TargetFrameworks>net48;net8.0</TargetFrameworks>", StringComparison.Ordinal));
        var libFile = Write("lib", "Box.cs", "class Box { }");
        Write("legacy", "legacy.csproj", Csproj("net48"));
        var legacyFile = Write("legacy", "P.cs", "class P { }");
        Write("modern", "modern.csproj", Csproj("net8.0"));
        var modernFile = Write("modern", "M.cs", "class M { }");

        var partition = Partition(libFile, legacyFile, modernFile);

        var modern = partition.Families.Single(family => family.Kind == SourceFamilies.FamilyKind.ModernNet);
        var net4x = partition.Families.Single(family => family.Kind == SourceFamilies.FamilyKind.NetFramework);
        Assert.Equal([libFile, modernFile], modern.CSharpFiles);
        Assert.Empty(modern.BridgeCSharpFiles);
        Assert.Equal([legacyFile], net4x.CSharpFiles);
        Assert.Equal([libFile], net4x.BridgeCSharpFiles);
    }

    [Fact]
    public void AMultiTargetLibraryWithNetStandardBridgesIntoNet4xAndTheNetStandardFamily()
    {
        Write("lib", "lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks></PropertyGroup></Project>\n");
        var libFile = Write("lib", "Box.cs", "class Box { }");
        Write("legacy", "legacy.csproj", Csproj("net48"));
        var legacyFile = Write("legacy", "P.cs", "class P { }");

        var partition = Partition(libFile, legacyFile);

        Assert.Contains(partition.Families, family => family.Kind == SourceFamilies.FamilyKind.ModernNet && family.CSharpFiles.SequenceEqual([libFile]));
        Assert.Contains(partition.Families, family => family.Kind == SourceFamilies.FamilyKind.NetFramework && family.BridgeCSharpFiles.SequenceEqual([libFile]));
    }

    [Fact]
    public void AModernOnlyProjectIsNeverBridged()
    {
        Write("modern", "modern.csproj", Csproj("net8.0"));
        var modernFile = Write("modern", "M.cs", "class M { }");
        Write("legacy", "legacy.csproj", Csproj("net48"));
        var legacyFile = Write("legacy", "L.cs", "class L { }");

        var partition = Partition(modernFile, legacyFile);

        Assert.All(partition.Families, family => Assert.Empty(family.BridgeCSharpFiles));
    }

    [Fact]
    public void ProjectOutputAndRestoreAssetsBelongToTheFamilyOfTheirProject()
    {
        // Issue #146 review (D12): a family compiles against its own projects' assemblies only.
        Write("modern", "modern.csproj", Csproj("net8.0"));
        var modernFile = Write("modern", "M.cs", "class M { }");
        Write("legacy", "legacy.csproj", Csproj("net48"));
        var legacyFile = Write("legacy", "L.cs", "class L { }");

        var partition = Partition(modernFile, legacyFile);

        var modern = partition.Families.Single(family => family.Kind == SourceFamilies.FamilyKind.ModernNet);
        var net4x = partition.Families.Single(family => family.Kind == SourceFamilies.FamilyKind.NetFramework);
        var legacyOutput = System.IO.Path.Combine(_root, "legacy", "bin", "Debug", "net48", "Newtonsoft.Json.dll");
        Assert.True(partition.Offers(net4x, legacyOutput));
        Assert.False(partition.Offers(modern, legacyOutput));
        Assert.True(partition.Offers(modern, System.IO.Path.Combine(_root, "lib", "Shared.dll")));
        Assert.True(partition.OffersProject(modern, System.IO.Path.Combine(_root, "modern")));
        Assert.False(partition.OffersProject(modern, System.IO.Path.Combine(_root, "legacy")));
    }

    [Fact]
    public void ANetStandardOnlyTreeKeepsItsOwnFamily()
    {
        Write("lib", "lib.csproj", Csproj("netstandard2.0"));
        var file = Write("lib", "L.cs", "class L { }");

        var partition = Partition(file);

        Assert.True(partition.IsSingleFamily);
        var family = Assert.Single(partition.Families);
        Assert.Equal(SourceFamilies.FamilyKind.NetStandard, family.Kind);
        Assert.Equal("netstandard2.0", family.Moniker);
        Assert.Equal([file], family.CSharpFiles);
        Assert.Empty(partition.Diagnostics);
    }

    [Fact]
    public void FilesOutsideEveryProjectFollowTheRootRepresentative()
    {
        var modern = Write("modern", "modern.csproj", Csproj("net8.0"));
        var modernFile = Write("modern", "M.cs", "class M { }");
        var orphan = Write(string.Empty, "Orphan.cs", "class Orphan { }");

        var partition = Partition(modern, modernFile, orphan);

        Assert.True(partition.IsSingleFamily);
        Assert.Contains(orphan, Assert.Single(partition.Families).CSharpFiles);
        Assert.Contains(orphan, partition.HomeByFile.Keys);
    }

    [Fact]
    public void ANetCoreAppOnlyTreeStaysOneFamilyWithNoReferencePack()
    {
        Write("old", "old.csproj", Csproj("netcoreapp3.1"));
        var file = Write("old", "O.cs", "class O { }");

        var partition = Partition(file);

        Assert.True(partition.IsSingleFamily);
        var family = Assert.Single(partition.Families);
        Assert.Equal(SourceFamilies.FamilyKind.None, family.Kind);
        Assert.Equal("netcoreapp3.1", family.Moniker);
    }

    [Fact]
    public void NetStandard1xAndNetStandard21LibrariesJoinTheNetStandardFamily()
    {
        Write("old", "old.csproj", Csproj("netstandard1.3"));
        var oldLib = Write("old", "O.cs", "class O { }");
        Write("new", "new.csproj", Csproj("netstandard2.1"));
        var newLib = Write("new", "N.cs", "class N { }");
        Write("modern", "modern.csproj", Csproj("net8.0"));
        var modernFile = Write("modern", "M.cs", "class M { }");
        Write("legacy", "legacy.csproj", Csproj("net48"));
        var legacyFile = Write("legacy", "L.cs", "class L { }");

        var partition = Partition(oldLib, newLib, modernFile, legacyFile);

        // Both libraries join the netstandard family, which binds the most modern netstandard set;
        // they build at different C# versions (7.3 and 8), and the one plan parses at the higher.
        var standard = Assert.Single(partition.Families, family => family.Kind == SourceFamilies.FamilyKind.NetStandard);
        Assert.Equal("netstandard2.1", standard.Moniker);
        Assert.Equal([oldLib, newLib], standard.CSharpFiles);
        Assert.Equal(8, standard.Version!.Value.Major);
        // The 1.x library reaches every other family; the 2.1 one never the net4x family.
        var net4x = Assert.Single(partition.Families, family => family.Kind == SourceFamilies.FamilyKind.NetFramework);
        var modern = Assert.Single(partition.Families, family => family.Kind == SourceFamilies.FamilyKind.ModernNet);
        Assert.Equal([oldLib], net4x.BridgeCSharpFiles);
        Assert.Equal([oldLib, newLib], modern.BridgeCSharpFiles);
    }
}
