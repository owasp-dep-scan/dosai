using System.Text.Json;
using Depscan;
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
            // A 30-character name drives (a|aa)+$ past a one-second match timeout on every
            // plausible machine, while the members around it fail at the first character.
            File.WriteAllText(Path.Combine(tree, "A.cs"), "class A {\n  void aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa() { System.Console.WriteLine(1); }\n  void Main() { System.Console.WriteLine(2); }\n}\n");
            var patterns = Path.Combine(tree, "redos.json");
            File.WriteAllText(patterns, "{\"sinks\":[{\"target\":\"sink\",\"kind\":\"name\",\"match\":\"regex\",\"pattern\":\"^(a|aa)+$\",\"category\":\"redos-probe\"}]}");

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
}
