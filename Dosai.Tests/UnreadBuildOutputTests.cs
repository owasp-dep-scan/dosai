using Depscan;
using Depscan.References;
using Xunit;

namespace Dosai.Tests;

/// <summary>A build-output file that disappears during a scan costs its own reference and nothing else.</summary>
public sealed class UnreadBuildOutputTests
{
    [Fact]
    public void AddBuildOutput_AFileDeletedAfterItWasListed_IsLeftOutAndReported()
    {
        using var tree = new TempTree("unread-build-output");
        var gone = EmitFixture.Emit(tree.Root, "Gone", "public class Gone { }", "Gone.cs");
        var kept = EmitFixture.Emit(tree.Root, "Kept", "public class Kept { }", "Kept.cs");
        File.Delete(gone);

        var references = new CompilationReferenceSet([], tree.Root);
        references.AddBuildOutput(gone);
        references.AddBuildOutput(kept);

        Assert.False(references.Holds("Gone"));
        Assert.True(references.Holds("Kept"));
        var diagnostic = Assert.Single(references.Diagnostics());
        Assert.StartsWith("1 build-output assembly file(s) could not be read", diagnostic, StringComparison.Ordinal);
        Assert.Contains("(Gone.dll)", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void AddBuildOutput_FilesThatCanBeRead_GiveNoDiagnostic()
    {
        using var tree = new TempTree("read-build-output");
        var kept = EmitFixture.Emit(tree.Root, "Kept", "public class Kept { }", "Kept.cs");

        var references = new CompilationReferenceSet([], tree.Root);
        references.AddBuildOutput(kept);

        Assert.True(references.Holds("Kept"));
        Assert.Empty(references.Diagnostics());
    }

    [Fact]
    public void AddBuildOutput_AnotherCopyOfADeletedFile_TakesItsPlace()
    {
        using var tree = new TempTree("second-build-output");
        var first = Directory.CreateDirectory(Path.Combine(tree.Root, "a")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(tree.Root, "b")).FullName;
        var gone = EmitFixture.Emit(first, "Shared", "public class Shared { }", "Shared.cs");
        var copy = EmitFixture.Emit(second, "Shared", "public class Shared { }", "Shared.cs");
        File.Delete(gone);

        var references = new CompilationReferenceSet([], tree.Root);
        references.AddBuildOutput(gone);
        references.AddBuildOutput(copy);

        Assert.Equal(("Shared", copy), Assert.Single(references.TreeBindings()));
    }
}
