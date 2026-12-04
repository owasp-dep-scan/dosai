using Depscan;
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

    private static string Csproj(string targetFramework) =>
        $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{targetFramework}</TargetFramework></PropertyGroup></Project>\n";

    private SourceFamilies.PartitionPlan Partition(params string[] files) => SourceFamilies.PartitionSources(_root, files);

    [Fact]
    public void ASingleModernTreeIsOneFamilyAndKeepsTheRepresentative()
    {
        var modern = Write("app", "app.csproj", Csproj("net8.0"));
        var first = Write("app", "A.cs", "class A { }");
        var second = Write("lib", "lib.csproj", Csproj("net10.0"));
        var third = Write("lib", "B.cs", "class B { }");

        var partition = Partition(first, third);

        Assert.True(partition.IsSingleFamily);
        var family = Assert.Single(partition.Families);
        Assert.Equal(SourceFamilies.FamilyKind.ModernNet, family.Kind);
        Assert.Equal("net10.0", family.Moniker);
        Assert.Equal([first, third], family.CSharpFiles);
        Assert.Empty(partition.Diagnostics);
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
    public void NetStandardFilesAnalyzeWithTheModernFamilyAndBridgeIntoNet4x()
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
        // The bridge file is an analysis member of the modern family only, and compiles into
        // the net4x compilation for call binding; both lists keep the input file order.
        Assert.Equal([bridgeFile, modernFile], modernFamily.CSharpFiles);
        Assert.Equal([legacyFile], net4xFamily.CSharpFiles);
        Assert.Equal([bridgeFile], net4xFamily.BridgeCSharpFiles);
        Assert.Equal(modernFamily, partition.HomeByFile[bridgeFile]);
        Assert.Contains(partition.Diagnostics, diagnostic =>
            diagnostic.Contains("Netstandard files analyze with 'net8.0'", StringComparison.Ordinal)
            && diagnostic.Contains("compile into 'net48'", StringComparison.Ordinal));
    }

    [Fact]
    public void NetStandardBesideOnlyNet4xCompilesWithTheNet4xFamily()
    {
        Write("bridge", "bridge.csproj", Csproj("netstandard2.0"));
        var bridgeFile = Write("bridge", "V.cs", "class V { }");
        var legacy = Write("legacy", "legacy.csproj", Csproj("net48"));
        var legacyFile = Write("legacy", "L.cs", "class L { }");

        var partition = Partition(bridgeFile, legacyFile);

        // The tree's representative is netstandard2.0 (it outranks net48), but the netstandard
        // files compile with the net4x family rather than binding the netstandard pack beside a
        // net48 majority: the note says so, and nothing bridges.
        Assert.False(partition.IsSingleFamily);
        var family = Assert.Single(partition.Families);
        Assert.Equal(SourceFamilies.FamilyKind.NetFramework, family.Kind);
        Assert.Equal("net48", family.Moniker);
        Assert.Equal([bridgeFile, legacyFile], family.CSharpFiles);
        Assert.Empty(family.BridgeCSharpFiles);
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
}
