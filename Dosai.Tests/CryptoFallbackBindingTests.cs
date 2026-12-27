using Depscan;
using Depscan.Crypto;
using Depscan.Source;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #182: the crypto line fallback reads words, so on a tree with a syntax tree it
///     judges each word where it stands. A namespace outside the crypto framework, a source
///     type or member, a word in a sentence inside a string and a <c>nameof</c> operand are not
///     uses. A literal that is exactly an algorithm name, a name that binds to nothing and text
///     in an inactive <c>#if</c> block are.
/// </summary>
public sealed class CryptoFallbackBindingTests
{
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Library</OutputType>
            <TargetFramework>net11.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    private static (CryptoAnalysisResult Result, string[] Lines) Analyze(string source, bool vb = false)
    {
        using var fixture = new TempTree("issue182-fallback");
        File.WriteAllText(Path.Combine(fixture.Root, vb ? "Program.vb" : "Program.cs"), source);
        File.WriteAllText(Path.Combine(fixture.Root, vb ? "App.vbproj" : "App.csproj"), Project);
        return (CryptoAnalyzer.Analyze(fixture.Root), source.ReplaceLineEndings("\n").Split('\n'));
    }

    /// <summary>The text of every line that has an operation or a finding.</summary>
    private static List<string> Reported((CryptoAnalysisResult Result, string[] Lines) analysis) => analysis.Result.Operations
        .Select(operation => operation.Location.LineNumber)
        .Concat(analysis.Result.Findings.Select(finding => finding.Location.LineNumber))
        .Distinct()
        .Order()
        .Select(line => analysis.Lines[line - 1].Trim())
        .ToList();

    private const string CSharpNotUses = """
        using System;
        using System.Collections.Generic;
        using Contoso.Random;
        using Contoso.MD5;
        using Alias = Contoso.MD5.Thing;
        using Short = Contoso.MD5;
        using DES = Contoso.MD5.Thing;

        namespace Contoso.Random { public class Dice { } }
        namespace Contoso.MD5
        {
            public class Thing { public static int Value; }
        }
        namespace Contoso
        {
            public enum Algo { None, MD5, SHA1, DES, Random }
            public class SHA1<T> { }
            public class Holder { public string MD5 { get; set; } = ""; public static void RSA<T>() { } }

            public static class Program
            {
                public static void Main()
                {
                    Console.WriteLine("use Random order, MD5 or DES");
                    Console.WriteLine("Random");
                    Console.WriteLine("Content-MD5");
                    Console.WriteLine("Random-DES");
                    Console.WriteLine("DES/index.html");
                    Console.WriteLine("DES/ECB/readme");
                    Console.WriteLine("DES/ECB/PKCS7Padding/x");
                    Console.WriteLine("docs/DES/ECB");
                    Console.WriteLine("DES-index");
                    Console.WriteLine("DES/ECB/PKCS7Padding is weak");
                    Console.WriteLine("SELECT id FROM users WHERE hash = MD5(@password)");
                    var g = new SHA1<int>();
                    Holder.RSA<int>();
                    var t = typeof(Contoso.MD5.Thing);
                    var v = DES.Value;
                    var a = 1;
                    Console.WriteLine($"{a} DES");
                    Console.WriteLine($"MD5 {a} SHA1");
                    Console.WriteLine($"{a:DES}");
                    Console.WriteLine(@"
                        MD5
                        ");
                    Console.WriteLine(nameof(System.Security.Cryptography.MD5));
                    Console.WriteLine(nameof(System.Security.Cryptography.MD5.Create));
                    Console.WriteLine(nameof(Random));
                    Console.WriteLine(nameof(Random.Next) + nameof(Algo.DES));
        #region MD5 helpers
        #endregion
                    Named(MD5: 4);
                    var anonymous = new { MD5 = 1, SHA1 = 2 }; Console.WriteLine(anonymous.MD5 + anonymous.SHA1);
                    (int SHA1, int DES) pair = (SHA1: 1, DES: 2); Console.WriteLine(pair.SHA1 + pair.DES);
                    var holder = new Holder { MD5 = null }; Console.WriteLine(holder.MD5 + holder.MD5);
                    if (holder is { MD5: null }) { Console.WriteLine(Algo.MD5 + " " + Algo.MD5); }
                }

                private static void Named(int MD5) { }
            }
        }
        """;

    [Fact]
    public void CSharp_NamesThatAreNotCryptoUses_GiveNothing()
    {
        Assert.Empty(Reported(Analyze(CSharpNotUses)));
    }

    [Theory]
    [InlineData("var x = System.Security.Cryptography.HashAlgorithm.Create(\"MD5\");", "MD5")]
    [InlineData("var x = System.Security.Cryptography.HashAlgorithm.Create(\"SHA1\");", "SHA-1")]
    [InlineData("var x = System.Security.Cryptography.CryptoConfig.CreateFromName(\"System.Security.Cryptography.MD5\");", "MD5")]
    [InlineData("settings.Algorithm = \"DES\";", "DES/RC2/RC4")]
    [InlineData("settings.Algorithm = \"HMAC-SHA1\";", "SHA-1")]
    [InlineData("settings.Algorithm = \"DES/ECB\";", "DES/RC2/RC4")]
    [InlineData("settings.Algorithm = \"DES/ECB/PKCS7Padding\";", "DES/RC2/RC4")]
    [InlineData("settings.Algorithm = \"RC2/CBC/PKCS5Padding\";", "DES/RC2/RC4")]
    [InlineData("settings.Algorithm = \"DES/CBC/NoPadding\";", "DES/RC2/RC4")]
    [InlineData("settings.Algorithm = \"DES-EDE3-CBC\";", "DES/RC2/RC4")]
    [InlineData("settings.Algorithm = \"RC2-40-CBC\";", "DES/RC2/RC4")]
    [InlineData("settings.Algorithm = \"RSA/ECB/OAEPWithSHA-256AndMGF1Padding\";", "RSA")]
    [InlineData("settings.Algorithm = @\"DES\";", "DES/RC2/RC4")]
    [InlineData("settings.Algorithm = $\"DES\";", "DES/RC2/RC4")]
    [InlineData("var x = System.Security.Cryptography.HashAlgorithmName.MD5;", "MD5")]
    [InlineData("var x = System.Net.SecurityProtocolType.Tls;", "TLS")]
    [InlineData("var x = System.Random.Shared;", "Non-cryptographic RNG")]
    [InlineData("var x = new Missing.MD5();", "MD5")]
    [InlineData("var x = MD5.Create();", "MD5")]
    [InlineData("var x = Order.MD5; var h = MD5.Create();", "MD5")]
    [InlineData("var x = OrderMD5(Order.DES, \"not MD5\"); var h = MD5.Create();", "MD5")]
    public void CSharp_CryptoUses_GiveOneOperation(string statement, string algorithm)
    {
        var analysis = Analyze($$"""
            public static class Order { public const int MD5 = 1, DES = 2; }
            public class Settings { public string Algorithm { get; set; } }
            public static class Program
            {
                private static int OrderMD5(int a, string b) => a;
                public static void Main(Settings settings)
                {
                    {{statement}}
                }
            }
            """);

        var operation = Assert.Single(analysis.Result.Operations);
        Assert.Equal(8, operation.Location.LineNumber);
        Assert.Equal(algorithm, operation.Algorithm);
    }

    [Fact]
    public void CSharp_BoundCipherMode_KeepsItsFinding()
    {
        var analysis = Analyze("""
            public static class Program
            {
                public static object M() => System.Security.Cryptography.CipherMode.ECB;
            }
            """);

        Assert.Contains(analysis.Result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-ECB-MODE");
    }

    [Fact]
    public void CSharp_EachMatchIsJudgedWhereItStands()
    {
        // The first MD5 is the enum member and the second binds to nothing.
        const string statement = "        var x = Order.MD5; var h = MD5.Create();";
        var analysis = Analyze($$"""
            public enum Order { MD5 }
            public static class Program
            {
                public static void Main()
                {
            {{statement}}
                }
            }
            """);

        var operation = Assert.Single(analysis.Result.Operations);
        Assert.Equal(statement.IndexOf("MD5.Create", StringComparison.Ordinal) + 1, operation.Location.ColumnNumber);
    }

    [Fact]
    public void CSharp_NameInAMemberTooDeepToBind_KeepsTheTextJudgement()
    {
        const string source = """
            public enum Order { MD5 }
            public static class Program
            {
                public static object M() =>
                    ((((((((((((Order.MD5))))))))))));
            }
            """;
        Assert.Empty(Analyze(source).Result.Operations);

        using var shallow = OperationDepthGuard.OverrideMaxSyntaxDepth(8);

        Assert.Single(Analyze(source).Result.Operations);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void CSharp_TextInAnInactiveBlock_KeepsTheTextJudgement(string newLine)
    {
        var analysis = Analyze("""
            public static class Program
            {
                public static void Main()
                {
            #if NEVER
                    var x = new Random();
                    var y = MD5.Create();
            #endif
                }
            }
            """.ReplaceLineEndings(newLine));

        Assert.Equal(["var x = new Random();", "var y = MD5.Create();"], Reported(analysis));
    }

    [Fact]
    public void CSharp_NamesAfterAUnicodeLineSeparator_AreJudgedWhereTheyStand()
    {
        // U+2028 ends a line for the compiler and not for a line reader.
        var analysis = Analyze("public enum Order { MD5 }\n// a\u2028\npublic static class Program\n{\n    public static object M() => Order.MD5;\n}\n");

        Assert.Empty(analysis.Result.Operations);
    }

    private const string VisualBasicNotUses = """
        Imports System
        Imports Contoso.Random
        Imports Contoso.MD5
        Imports Aliased = Contoso.MD5.Thing
        Imports DES = Contoso.MD5.Thing

        Namespace Contoso.Random
            Public Class Dice
            End Class
        End Namespace

        Namespace Contoso.MD5
            Public Class Thing
                Public Shared Value As Integer
            End Class
        End Namespace

        Namespace Contoso
            Public Enum Algo
                None
                MD5
                SHA1
            End Enum

            Public Class SHA1(Of T)
            End Class

            Public Module Program
                Public Sub Main()
                    Console.WriteLine("use Random order, MD5 or DES")
                    Console.WriteLine("Random")
                    Dim g = New SHA1(Of Integer)()
                    Dim v = DES.Value
                    Dim a = 1
                    Console.WriteLine($"{a} DES")
                    Console.WriteLine(NameOf(System.Security.Cryptography.MD5))
                    Console.WriteLine(NameOf(System.Random))
                    Named(MD5:=4)
                    Dim anonymous = New With {.MD5 = 1} : Console.WriteLine(anonymous.MD5 + anonymous.MD5)
                    Console.WriteLine(Algo.MD5.ToString() & Algo.SHA1.ToString())
                End Sub

                Private Sub Named(MD5 As Integer)
                End Sub
            End Module
        End Namespace
        """;

    [Fact]
    public void VisualBasic_NamesThatAreNotCryptoUses_GiveNothing()
    {
        Assert.Empty(Reported(Analyze(VisualBasicNotUses, vb: true)));
    }

    [Theory]
    [InlineData("System.Console.WriteLine(System.Security.Cryptography.HashAlgorithm.Create(\"MD5\"))")]
    [InlineData("System.Console.WriteLine(System.Security.Cryptography.HashAlgorithmName.MD5)")]
    [InlineData("System.Console.WriteLine(New Missing.MD5())")]
    [InlineData("System.Console.WriteLine(Order.MD5) : System.Console.WriteLine(MD5.Create())")]
    public void VisualBasic_CryptoUses_GiveOneOperation(string statement)
    {
        var analysis = Analyze($"""
            Public Enum Order
                MD5
            End Enum
            Public Module Program
                Public Sub Main()
                    {statement}
                End Sub
            End Module
            """, vb: true);

        var operation = Assert.Single(analysis.Result.Operations);
        Assert.Equal("MD5", operation.Algorithm);
        Assert.Equal(6, operation.Location.LineNumber);
    }

    [Fact]
    public void VisualBasic_TextInAnInactiveBlock_KeepsTheTextJudgement()
    {
        var analysis = Analyze("""
            Public Module Program
                Public Sub Main()
            #If NEVER Then
                    System.Console.WriteLine(MD5.Create())
            #End If
                End Sub
            End Module
            """, vb: true);

        Assert.Equal(["System.Console.WriteLine(MD5.Create())"], Reported(analysis));
    }
}
