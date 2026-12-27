using Depscan.Crypto;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #182: <c>crypto</c> reported DOSAI-CRYPTO-INSECURE-RNG (and the weak-hash rules)
///     for names that merely carry crypto words: an enum member called <c>Random</c> or
///     <c>MD5</c> on its declaration and read lines, a source class called <c>Random</c>, a
///     call into a <c>Rand.Core</c> namespace, and a method whose parameter type mentions
///     <c>System.Security.Cryptography</c>. The Roslyn walk classified the rendered symbol
///     text through token prefixes, and the line fallback repeated the declarations the walk
///     had judged. A bound symbol is now judged by what it binds to: only a crypto framework
///     surface classifies, and on a compiled tree the fallback skips candidates the binding
///     proves are enum members or source types. The genuine <c>System.Random</c> uses beside
///     them keep their findings.
/// </summary>
public sealed class Issue182CryptoBoundSymbolTests
{
    private const string Program = """
        using System;

        namespace Contoso
        {
            public enum Order { Sorted, Random }

            public enum HashKind { MD5, SHA1 }

            public class Random { public int Next(int max) => 0; }

            public static class Padding
            {
                public static int PickRandomMode(System.Security.Cryptography.PaddingMode mode) => 0;
            }

            public static class Program
            {
                public static void Main()
                {
                    var order = Order.Random;
                    var hash = HashKind.MD5;
                    var shuffle = new System.Random();
                    var seat = shuffle.Next(10);
                    var mine = new Contoso.Random();
                    var mode = Padding.PickRandomMode(System.Security.Cryptography.PaddingMode.PKCS7);
                    Console.WriteLine(seat + (int)order + (int)hash + mine.Next(3) + mode);
                }
            }
        }
        """;

    private static CryptoAnalysisResult Analyze(string source)
    {
        using var fixture = new TempTree("issue182");
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), source);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        return CryptoAnalyzer.Analyze(fixture.Root);
    }

    private static int LineOf(string marker)
    {
        var lines = Program.Split('\n');
        var index = Array.FindIndex(lines, line => line.Contains(marker, StringComparison.Ordinal));
        Assert.True(index >= 0, $"marker {marker} not found");
        return index + 1;
    }

    [Fact]
    public void Crypto_EnumMembersNamedRandomAndMD5_GetNoFindings()
    {
        var result = Analyze(Program);

        var declaration = LineOf("enum Order");
        var read = LineOf("= Order.Random");
        Assert.DoesNotContain(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-INSECURE-RNG" &&
            (finding.Location.LineNumber == declaration || finding.Location.LineNumber == read));
        Assert.DoesNotContain(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-WEAK-HASH-MD5");
        Assert.DoesNotContain(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-WEAK-HASH-SHA1");
        Assert.DoesNotContain(result.Operations, operation => (operation.Symbol ?? "").Contains("Order.Random", StringComparison.Ordinal));
    }

    [Fact]
    public void Crypto_SourceClassNamedRandomAndItsNext_GetNoFindings()
    {
        var result = Analyze(Program);

        var randomLines = result.Findings
            .Where(finding => finding.RuleId == "DOSAI-CRYPTO-INSECURE-RNG")
            .Select(finding => finding.Location.LineNumber)
            .ToList();
        Assert.DoesNotContain(randomLines, line => line == LineOf("public class Random"));
        Assert.DoesNotContain(randomLines, line => line == LineOf("new Contoso.Random()"));
        Assert.DoesNotContain(randomLines, line => line == LineOf("mine.Next(3)"));
    }

    [Fact]
    public void Crypto_MethodWhoseParameterMentionsCryptography_GetNoInsecureRngFinding()
    {
        var result = Analyze(Program);

        Assert.DoesNotContain(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-INSECURE-RNG" &&
            finding.Location.LineNumber == LineOf("PickRandomMode(System.Security.Cryptography.PaddingMode.PKCS7)"));
        Assert.DoesNotContain(result.Operations, operation => (operation.Symbol ?? "").Contains("PickRandomMode", StringComparison.Ordinal));
    }

    // The legacy WIF surface is a crypto framework type too: a SecurityAlgorithms.None
    // read through a System.IdentityModel type keeps its JWT-none finding instead of
    // being gated out as a bound non-crypto symbol (the review's allowlist gap).
    private const string IdentityModelProgram = """
        using System;

        namespace System.IdentityModel.Tokens
        {
            public static class SecurityAlgorithms
            {
                public const string None = "none";
            }
        }

        namespace Contoso
        {
            public static class Program
            {
                public static void Main()
                {
                    Console.WriteLine(System.IdentityModel.Tokens.SecurityAlgorithms.None);
                }
            }
        }
        """;

    [Fact]
    public void Crypto_SecurityAlgorithmsNoneThroughIdentityModel_KeepsItsFinding()
    {
        var result = Analyze(IdentityModelProgram);

        Assert.Contains(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-JWT-NONE");
    }

    [Fact]
    public void Crypto_GenuineSystemRandomUses_KeepTheirFindings()
    {
        var result = Analyze(Program);

        var randomLines = result.Findings
            .Where(finding => finding.RuleId == "DOSAI-CRYPTO-INSECURE-RNG")
            .Select(finding => finding.Location.LineNumber)
            .ToList();
        Assert.Contains(LineOf("new System.Random()"), randomLines);
        Assert.Contains(LineOf("shuffle.Next(10)"), randomLines);
        Assert.All(result.Findings.Where(finding => finding.RuleId == "DOSAI-CRYPTO-INSECURE-RNG"),
            finding =>
            {
                Assert.Equal("Low", finding.Severity);
                Assert.DoesNotContain("near security analysis context", finding.Summary, StringComparison.Ordinal);
            });
    }
}
