using System.Text.Json;
using Depscan;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Behaviour the hostile-tree hardening must keep: the bounded and NonBacktracking forms of
///     the scanners give the answers the earlier forms gave on ordinary code, the unresolved-call
///     cap counts only sites that give rows, and the confined open releases every descriptor.
/// </summary>
public class HostileTreeReviewTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-hostile-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            Path = SafeFileRead.TryResolvePhysicalPath(Path) ?? Path;
        }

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
        }
    }

    [Theory]
    [InlineData("M(System.Int32, System.String)", "M(int, string)")]
    [InlineData("Ns.T.M(System.Boolean, System.Collections.Generic.List<System.Int64>)", "Ns.T.M(bool, System.Collections.Generic.List<long>)")]
    public void SignatureKey_PredefinedTypeAfterASpaceOrBracket_IsNormalized(string spelled, string keyword)
    {
        Assert.Equal(GraphIdNormalizer.SignatureKey(keyword), GraphIdNormalizer.SignatureKey(spelled));
    }

    [Fact]
    public void SignatureKey_QualifiedOrLongerNames_AreLeftAlone()
    {
        Assert.Equal("M(MySystem.Int32, System.Int32Ext)", GraphIdNormalizer.SignatureKey("M(MySystem.Int32, System.Int32Ext)"));
    }

    private static CryptoAnalysisResult AnalyzeCrypto(string source)
    {
        using var fixture = new TempDir();
        File.WriteAllText(Path.Combine(fixture.Path, "Fixture.cs"), source);
        return CryptoAnalyzer.Analyze(fixture.Path);
    }

    private static int LineOf(string source, string marker) =>
        Array.FindIndex(source.Split('\n'), line => line.Contains(marker, StringComparison.Ordinal)) + 1;

    [Fact]
    public void CertificateCallback_AssignedAtTheEndOfALine_IsStillReported()
    {
        const string source = """
using System.Net.Http;
public static class Tls
{
    public static HttpClientHandler Handler()
    {
        var handler = new HttpClientHandler();
        handler.ServerCertificateCustomValidationCallback = // m:eol
            (message, certificate, chain, errors) => Check(errors);
        return handler;
    }

    private static bool Check(System.Net.Security.SslPolicyErrors errors) => errors == System.Net.Security.SslPolicyErrors.None;
}
""";
        var result = AnalyzeCrypto(source);

        Assert.Contains(result.Findings, finding => finding.RuleId.StartsWith("DOSAI-CRYPTO-TLS-CERT-VALIDATION", StringComparison.Ordinal)
            && finding.Location.LineNumber == LineOf(source, "m:eol"));
    }

    [Fact]
    public void IvLiteral_AssignedWithAColon_IsStillRecognized()
    {
        // A named argument and an object-initializer-like "iv: value" assign through a colon
        // followed by a space; only "::" is not an assignment.
        const string source = """
public static class Ivs
{
    public static object Named() => Build(iv: "abcdefgh12345678"); // m:colon
    public static object Scoped() => global::System.String.Concat("ivs::abcdefgh12345678"); // m:scope
    private static object Build(string iv) => iv;
}
""";
        var result = AnalyzeCrypto(source);
        var lines = result.Materials.Where(material => material.MaterialType == "iv-or-nonce").Select(material => material.Location.LineNumber).ToHashSet();

        Assert.Contains(LineOf(source, "m:colon"), lines);
        Assert.DoesNotContain(LineOf(source, "m:scope"), lines);
    }

    private const string UnrestoredProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>
</Project>
""";

    [Fact]
    public void UnresolvedCallCap_CallsIntoAvailableMethodsWithPoisonedArguments_DoNotUseItUp()
    {
        // Each of these binds to IInvalidOperation (the argument's type is missing) but its
        // target exists, so it gives no row; it must not count against the cap either.
        using var root = new TempDir();
        File.WriteAllText(Path.Combine(root.Path, "App.csproj"), UnrestoredProject);
        var poisoned = string.Join('\n', Enumerable.Range(0, 600).Select(i => $"        System.Console.WriteLine(missing{i}, 1, 2, 3, 4);"));
        File.WriteAllText(Path.Combine(root.Path, "Padded.cs"), $"public static class Padded\n{{\n    public static void Run()\n    {{\n{poisoned}\n        Helper.Unqualified();\n    }}\n}}\n");

        var slice = Dosai.GetMethodsSlice(root.Path);

        Assert.Contains(slice.MethodCalls, call => call.CalledMethod == "Unqualified" && call.TargetId == "Unresolved:Helper.Unqualified");
        Assert.DoesNotContain(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("past the per-file cap", StringComparison.Ordinal));
    }

    [Fact]
    public void UnresolvedCall_AtTheEndOfALongChain_KeepsARowNamedByItsMember()
    {
        using var root = new TempDir();
        File.WriteAllText(Path.Combine(root.Path, "App.csproj"), UnrestoredProject);
        var lambdaBody = string.Join(' ', Enumerable.Range(0, 60).Select(i => $"value += {i};"));
        File.WriteAllText(Path.Combine(root.Path, "Chain.cs"), $$"""
public static class Chain
{
    public static void Run(Missing.Builder builder)
    {
        builder.Configure(value => { {{lambdaBody}} }).AddMissingFeature();
    }
}
""");

        var slice = Dosai.GetMethodsSlice(root.Path);

        Assert.Contains(slice.MethodCalls, call => call.CalledMethod == "AddMissingFeature" && call.Namespace is null);
    }

    [Fact]
    public void InvalidCodeSink_WithAnArgumentLongerThanTheWindow_IsStillMatched()
    {
        using var root = new TempDir();
        var longLiteral = new string('x', 3000);
        File.WriteAllText(Path.Combine(root.Path, "Page.cs"), $$"""
public class Page
{
    public object Render(string input)
    {
        return Html.Raw(input + "{{longLiteral}}");
    }
}
""");
        var patterns = Path.Combine(root.Path, "patterns.json");
        File.WriteAllText(patterns, """{"sources":[{"kind":"Parameter","pattern":"input","match":"Exact","category":"user-input"}],"sinks":[],"passthroughs":[],"sanitizers":[]}""");

        var result = DataFlowAnalyzer.Analyze(root.Path, patterns);

        Assert.Contains(result.Slices, slice => slice.SinkCategory == "xss");
    }

    [Fact]
    public void ConfinedOpen_RepeatedReads_ReleaseEveryDescriptor()
    {
        // More reads than any default descriptor limit: a handle kept referenced after the
        // confinement check would exhaust them.
        using var root = new TempDir();
        var file = Path.Combine(root.Path, "a.cs");
        File.WriteAllText(file, "class A { }");
        using var scope = SafeFileRead.ConfineTo(root.Path);
        for (var i = 0; i < 20_000; i++)
        {
            Assert.True(SafeFileRead.TryReadAllText(file, out var content), $"read {i} failed");
            Assert.Equal("class A { }", content);
        }
    }

    [Fact]
    public void ConfinedOpen_SeekBackAndPartialReads_ReturnTheFileBytes()
    {
        using var root = new TempDir();
        var file = Path.Combine(root.Path, "data.bin");
        var bytes = Enumerable.Range(0, 70_000).Select(i => (byte)(i * 31)).ToArray();
        File.WriteAllBytes(file, bytes);

        using var stream = SafeFileRead.OpenRead(file);
        var head = new byte[100];
        Assert.Equal(100, stream.Read(head, 0, head.Length));
        stream.Seek(60_000, SeekOrigin.Begin);
        var tail = new byte[20_000];
        Assert.Equal(10_000, stream.Read(tail, 0, tail.Length));
        stream.Position = 50;
        var middle = new byte[10];
        Assert.Equal(10, stream.Read(middle, 0, middle.Length));

        Assert.Equal(bytes[..100], head);
        Assert.Equal(bytes[60_000..], tail[..10_000]);
        Assert.Equal(bytes[50..60], middle);
    }

    [Fact]
    public void IsWithinRoot_TheFileSystemRoot_ContainsEverything()
    {
        var fileSystemRoot = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.True(SafeFileRead.IsWithinRoot(Path.GetTempPath(), fileSystemRoot));
        Assert.True(SafeFileRead.IsWithinRoot(fileSystemRoot, fileSystemRoot));
    }

    [Fact]
    public void ResolveDotnet_ScanRootIsTheFileSystemRoot_AcceptsNothingFromPath()
    {
        using var temp = new TempDir();
        var bin = Path.Combine(temp.Path, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"), "planted");

        Assert.Null(SafeProcess.ResolveDotnet(null, "/opt/tools/Dosai", null, bin, [Path.GetPathRoot(temp.Path)!]));
    }

    [Fact]
    public void RazorAuthorizeDirective_WithoutAClosingParenthesis_TakesNoArgumentsFromLaterText()
    {
        using var root = new TempDir();
        Directory.CreateDirectory(Path.Combine(root.Path, "Pages"));
        File.WriteAllText(Path.Combine(root.Path, "App.csproj"), """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(Path.Combine(root.Path, "Pages", "Open.cshtml"), "@page \"/open\"\n@attribute [Authorize(\n<p>Roles = \"NotARole\"</p>\n");

        var slice = Dosai.GetMethodsSlice(root.Path);

        var endpoint = Assert.Single(slice.ApiEndpoints, endpoint => endpoint.Path == "/open");
        Assert.DoesNotContain("NotARole", endpoint.Roles);
        Assert.Equal("[]", JsonSerializer.Serialize(endpoint.Roles));
    }

    [Fact]
    public void ChainOfEmptyCalls_OnOneDeclarationLine_ScansLinearly()
    {
        // "public ()()()...": every call's callee is the chain before it, so any per-call use of
        // the callee's Span, rendered text or bound operation is quadratic in the chain. 200 KB
        // took about 30 seconds in a Release build of dataflows that way (the regex-literal scan
        // bound every call), and about 3 now; the bound leaves room for a Debug build on a busy runner.
        using var root = new TempDir();
        File.WriteAllText(Path.Combine(root.Path, "App.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(Path.Combine(root.Path, "Hostile.cs"), "public " + string.Concat(Enumerable.Repeat("()", 100_000)) + "x\n");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        DataFlowAnalyzer.Analyze(root.Path);
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"dataflows took {watch.Elapsed.TotalSeconds:F1}s on a chain of empty calls");
    }
}
