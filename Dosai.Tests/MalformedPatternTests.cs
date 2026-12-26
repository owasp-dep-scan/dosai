using System.Text.Json;
using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// December 2026 security report, finding 7: one malformed patterns file killed the whole MCP
// server. A null entry reached NormalizeTargets through LoadPatterns and the
// NullReferenceException unwound through the request loop, so no request was answered. The
// validation must reject a malformed pattern with an ArgumentException naming the index and
// quoting no file content, and the server must answer every request, fatally wrong ones with
// a JSON-RPC error object and the rest with results. The user regexes also ran with no match
// timeout; a catastrophic pattern must time out as no match with a diagnostic, not hang.
public class MalformedPatternTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    [Fact]
    public void McpServer_MalformedPatternsFile_FailsOneCallAndKeepsServing()
    {
        var root = Path.Combine(Path.GetTempPath(), "dosai-mcp-patterns-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var scan = Path.Combine(root, "scan");
            Directory.CreateDirectory(scan);
            File.WriteAllText(Path.Combine(scan, "A.cs"), "class A { void M() { System.Console.WriteLine(1); } }\n");
            var patterns = Path.Combine(root, "nullp.json");
            File.WriteAllText(patterns, "{\"sources\":[null]}");
            var requests =
                $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{{\"name\":\"dosai.dataflows\",\"arguments\":{{\"path\":\"{scan.Replace("\\", "\\\\")}\",\"patterns\":\"{patterns.Replace("\\", "\\\\")}\"}}}}}}\n" +
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}\n";

            using var input = new StringReader(requests);
            using var output = new StringWriter();

            var exit = McpServer.Run(input: input, output: output);

            Assert.Equal(0, exit);
            var responses = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(2, responses.Length);
            using var first = JsonDocument.Parse(responses[0]);
            Assert.Equal(1, first.RootElement.GetProperty("id").GetInt32());
            Assert.True(first.RootElement.TryGetProperty("error", out _), "the malformed-pattern call must be answered with a JSON-RPC error object");
            using var second = JsonDocument.Parse(responses[1]);
            Assert.Equal(2, second.RootElement.GetProperty("id").GetInt32());
            Assert.True(second.RootElement.TryGetProperty("result", out _), "tools/list must be answered after a failed call");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableTheory]
    [InlineData("{\"sources\":[null]}", "index 0")]
    [InlineData("{\"sources\":[{\"target\":\"source\",\"kind\":\"code\",\"pattern\":\"\"}]}", "index 0")]
    [InlineData("{\"sources\":[{\"target\":\"source\",\"kind\":999,\"pattern\":\"abc\"}]}", "index 0")]
    [InlineData("{\"sinks\":[{\"target\":\"sink\",\"kind\":\"code\",\"match\":\"regex\",\"pattern\":\"(unclosed\"}]}", "index 0")]
    [InlineData("{\"sources\":null}", "null")]
    public void MalformedPatternFile_IsRejectedWithAnIndexAndNoFileContents(string patternJson, string expectedFragment)
    {
        var tree = Path.Combine(Path.GetTempPath(), "dosai-pat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tree);
        try
        {
            File.WriteAllText(Path.Combine(tree, "A.cs"), "class A { void M() { System.Console.WriteLine(1); } }\n");
            var patterns = Path.Combine(tree, "p.json");
            File.WriteAllText(patterns, patternJson);

            var exception = Assert.Throws<ArgumentException>(() => DataFlowAnalyzer.Analyze(tree, patterns));
            Assert.Contains(expectedFragment, exception.Message, StringComparison.Ordinal);
            // The message must not quote the file's content: a pattern path can name any
            // readable file, and the analyzer's errors travel to MCP clients.
            Assert.DoesNotContain("unclosed", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("abc", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tree, recursive: true);
        }
    }

    [Fact]
    public void CatastrophicUserRegex_TimesOutAsNoMatchWithADiagnostic()
    {
        var tree = Path.Combine(Path.GetTempPath(), "dosai-redos-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tree);
        try
        {
            // A name of 24 a's ending in 'b' makes ^(a|a?)+$ exhaust its exponential space
            // before failing at the anchor, several seconds on any machine and so past the
            // one-second match timeout; the sink's name match runs at call sites, and Main
            // feeds the method a tainted value so the sink is evaluated at all.
            File.WriteAllText(Path.Combine(tree, "A.cs"), "class A {\n  void aaaaaaaaaaaaaaaaaaaaaaaaab(string input) { System.Console.WriteLine(input); }\n  void Main() { aaaaaaaaaaaaaaaaaaaaaaaaab(System.Console.ReadLine()); }\n}\n");
            var patterns = Path.Combine(tree, "redos.json");
            File.WriteAllText(patterns, "{\"sinks\":[{\"target\":\"sink\",\"kind\":\"name\",\"match\":\"regex\",\"pattern\":\"^(a|a?)+$\",\"category\":\"redos-probe\"}]}");

            var result = DataFlowAnalyzer.Analyze(tree, patterns);

            Assert.DoesNotContain(result.Slices, slice => slice.SinkCategory == "redos-probe");
            Assert.Contains(result.Diagnostics, line => line.Contains("timed out", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(result.Diagnostics, line => line.Contains("no match", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(tree, recursive: true);
        }
    }

    [Fact]
    public void UserRegexTimeout_CountsAsNoMatchForThatValueOnly()
    {
        var pattern = new DataFlowPattern { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Match = DataFlowMatchKind.Regex, Pattern = "^(a|a?)+$", Pack = DataFlowAnalyzer.CustomPack };
        DataFlowAnalyzer.UserPatternRegex.Compile(pattern, 0);
        var slow = new string('a', 26) + "b";

        Assert.False(DataFlowAnalyzer.UserPatternRegex.IsMatch(slow, pattern));
        Assert.Equal(1, pattern.TimeoutCount);

        // The pattern is not disabled: later values still match, and a later slow value counts again.
        Assert.True(DataFlowAnalyzer.UserPatternRegex.IsMatch("aaa", pattern));
        Assert.False(DataFlowAnalyzer.UserPatternRegex.IsMatch(slow, pattern));
        Assert.Equal(2, pattern.TimeoutCount);

        var patterns = new DataFlowPatternSet { Sinks = [new DataFlowPattern { Pattern = "x", Pack = "crypto" }, pattern] };
        var diagnostics = new List<string>();
        DataFlowAnalyzer.UserPatternRegex.AddTimeoutDiagnostics(patterns, diagnostics);
        var line = Assert.Single(diagnostics);
        // Index 0 of the user's own sinks: the built-in entry ahead of it is not counted.
        Assert.Contains("user pattern 0 in sinks", line, StringComparison.Ordinal);
        Assert.Contains("2 match attempt(s)", line, StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltInRegexes_RunWithoutATimeout_AndNeverCountTimeouts()
    {
        var patterns = DataFlowAnalyzer.LoadPatterns(null, "all");
        var builtIn = patterns.Sources.Concat(patterns.Sinks).Concat(patterns.Passthroughs).Concat(patterns.Sanitizers)
            .Where(pattern => pattern.Match == DataFlowMatchKind.Regex && pattern.Pack != DataFlowAnalyzer.CustomPack)
            .ToList();
        Assert.NotEmpty(builtIn);
        foreach (var pattern in builtIn)
        {
            DataFlowAnalyzer.UserPatternRegex.IsMatch("probe", pattern);
            var compiled = pattern.CompiledRegex;
            Assert.NotNull(compiled);
            Assert.Equal(Timeout.InfiniteTimeSpan, compiled.MatchTimeout);
            Assert.Equal(0, pattern.TimeoutCount);
        }
    }

    [Fact]
    public void BuiltInRegex_FirstUseFromManyThreads_SharesOneCompiledInstance()
    {
        var pattern = new DataFlowPattern { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Match = DataFlowMatchKind.Regex, Pattern = "^Exec" };
        var seen = new System.Collections.Concurrent.ConcurrentBag<bool>();
        Parallel.For(0, 64, _ => seen.Add(DataFlowAnalyzer.UserPatternRegex.IsMatch("Execute", pattern)));
        Assert.All(seen, Assert.True);
        Assert.NotNull(pattern.CompiledRegex);
    }
}
