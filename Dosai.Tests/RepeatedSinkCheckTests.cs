using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// The source pass checks a call for sinks by its symbol, by its text and as part of what is assigned. One flow
// into the call must give one slice whichever of these checks match.
public sealed class RepeatedSinkCheckTests
{
    private const string Read = "System.Console.ReadLine()";

    [Theory]
    [InlineData("using (var stream = System.IO.File.Create(path)) { }")]
    [InlineData("var stream = System.IO.File.OpenWrite(path);")]
    [InlineData("var stream = (System.IO.Stream)System.IO.File.OpenRead(path);")]
    [InlineData("var text = await System.IO.File.ReadAllTextAsync(path);")]
    [InlineData("var text = \"> \" + System.IO.File.ReadAllText(path);")]
    [InlineData("var stream = new System.IO.FileStream(path, System.IO.FileMode.Open);")]
    [InlineData("dynamic path2 = path; var text = System.IO.File.ReadAllText(path2);")]
    public void AnAssignedCall_GivesOneSlice(string statement)
    {
        var slice = Assert.Single(SlicesOf($"var path = {Read}; {statement}").Slices);

        Assert.StartsWith("path", slice.SinkArgument);
        Assert.Equal(0, slice.SinkArgumentIndex);
    }

    [Fact]
    public void AnAssignedCall_NamesTheArgumentThatIsTainted()
    {
        var result = SlicesOf($"var name = {Read}; var process = System.Diagnostics.Process.Start(\"ls\", name);");

        Assert.Equal(1, Assert.Single(result.Slices).SinkArgumentIndex);
    }

    [Theory]
    [InlineData($"System.IO.File.Delete({Read});")]
    [InlineData($"System.IO.File.Delete(string.Concat({Read}, \".txt\"));")]
    [InlineData($"var stream = System.IO.File.Create({Read});")]
    public void ASourceInsideASinkCall_IsOneNodeWithOneSlice(string statement)
    {
        var result = SlicesOf(statement);

        Assert.Single(result.Slices);
        Assert.Single(result.Nodes, node => node.IsSource && node.Code == Read);
    }

    [Fact]
    public void TwoReadsInOneCall_KeepASliceEach()
    {
        var result = SlicesOf($"System.IO.File.Copy({Read}, {Read});");

        Assert.Equal([0, 1], result.Slices.Select(slice => slice.SinkArgumentIndex).Order());
        Assert.Equal(2, result.Slices.Select(slice => slice.SourceId).Distinct().Count());
    }

    [Fact]
    public void TwoCallsOnOneLine_KeepASliceEach()
    {
        var result = SlicesOf($"System.IO.File.Delete({Read}); System.IO.File.Delete({Read});");

        Assert.Equal(2, result.Slices.Count);
        Assert.Equal(2, result.Slices.Select(slice => slice.SourceId).Distinct().Count());
    }

    [Fact]
    public void OneValueInTwoArguments_KeepsASliceForEach()
    {
        var result = SlicesOf($"var path = {Read}; System.IO.File.Copy(path, path);");

        Assert.Equal([0, 1], result.Slices.Select(slice => slice.SinkArgumentIndex).Order());
    }

    [Fact]
    public void TwoAssignedCallsOnOneLine_KeepASliceEach()
    {
        var result = SlicesOf($"var path = {Read}; " +
                              "var text = System.IO.File.ReadAllText(path) + System.IO.File.ReadAllText(path);");

        Assert.Equal(2, result.Slices.Select(slice => slice.SinkId).Distinct().Count());
        Assert.Equal(2, result.Slices.Count);
    }

    // The visit of the call knows which parameters matter and what was sanitized; the text of the value does not.
    [Theory]
    [InlineData($"var saved = Store.Save({Read}, \"note\");", 1)]
    [InlineData($"var saved = Store.Save(\"a.txt\", {Read});", 0)]
    [InlineData($"var saved = Store.Save(Store.Clean({Read}), \"note\");", 0)]
    public void AnAssignedCall_IsJudgedByItsOwnRules(string statement, int slices)
    {
        var result = SlicesOf(statement, """
            "Sinks": [{ "Target": "Sink", "Kind": "Method", "Pattern": "Store.Save", "Category": "upload",
                        "SinkParameters": ["path"] }],
            "Sanitizers": [{ "Target": "Sanitizer", "Kind": "Method", "Pattern": "Store.Clean",
                             "SanitizesCategories": ["upload"] }]
            """);

        Assert.Equal(slices, result.Slices.Count);
    }

    // No visit of a call sees what an initializer stores, so the text of the assigned value is the only match.
    [Fact]
    public void ATaintedInitializer_IsStillMatchedByTheTextOfTheValue()
    {
        var result = SlicesOf($"var upload = new Upload {{ Name = {Read} }};", """
            "Sinks": [{ "Target": "Sink", "Kind": "Code", "Pattern": "new Upload", "Category": "upload" }]
            """);

        Assert.StartsWith("new Upload", Assert.Single(result.Slices).SinkArgument);
    }

    private static DataFlowResult SlicesOf(string statements, string? patterns = null)
    {
        using var tree = new TempTree("repeated-sink-check");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), $$"""
            class Upload { public string Name; }
            static class Store
            {
                public static string Save(string path, string note) => null;
                public static string Clean(string path) => path;
            }
            static class Program
            {
                static async System.Threading.Tasks.Task Main() { {{statements}} }
            }
            """);
        if (patterns is null) return DataFlowAnalyzer.Analyze(tree.Root);

        using var patternTree = new TempTree("repeated-sink-check-patterns");
        var patternsPath = Path.Combine(patternTree.Root, "patterns.json");
        File.WriteAllText(patternsPath, $$"""
            {
              "Sources": [{ "Target": "Source", "Kind": "Method", "Pattern": "System.Console.ReadLine",
                            "Category": "cli" }],
              {{patterns}}
            }
            """);
        return DataFlowAnalyzer.Analyze(tree.Root, patternsPath);
    }
}
