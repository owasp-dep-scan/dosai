using Depscan;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Commit 4638268 (issue #182) made a bound crypto symbol classify only when its containing
///     type is a crypto framework surface. That also dropped two kinds of use v5.1.0 reported: a
///     native import (<c>[DllImport]</c> or <c>[LibraryImport]</c>), whose name is the native
///     function's, and a member from outside the tree whose signature takes or returns a crypto
///     type such as <c>X509Certificate2</c>. Both are classified again. A plain outside member
///     whose name merely carries a crypto word still is not.
/// </summary>
public sealed class CryptoNativeAndOutsideMemberTests
{
    private const string Vendor = """
        using System.Security.Cryptography.X509Certificates;

        namespace Vendor
        {
            public static class Certs
            {
                public static object Load(string path, X509Certificate2 certificate) => null;
            }

            public static class Sampler
            {
                public static int RandomMode(int mode) => mode;
            }
        }
        """;

    private const string Program = """
        using System;
        using System.Runtime.InteropServices;
        using System.Security.Cryptography.X509Certificates;

        namespace Contoso
        {
            public static class Imported
            {
                [DllImport("libcrypto")]
                public static extern IntPtr EVP_md5();
            }

            public static partial class Generated
            {
                [LibraryImport("libcrypto")]
                public static partial IntPtr EVP_md5();
            }

            public static class Program
            {
                public static void Main()
                {
                    Console.WriteLine(Imported.EVP_md5());
                    Console.WriteLine(Generated.EVP_md5());
                    var cert = new X509Certificate2("server.pfx");
                    Console.WriteLine(Vendor.Certs.Load("keys", cert));
                    Console.WriteLine(Vendor.Sampler.RandomMode(3));
                }
            }
        }
        """;

    private static CryptoAnalysisResult Analyze()
    {
        using var fixture = new TempTree("cryptonative");
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), Program);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
              </PropertyGroup>
            </Project>
            """);
        var lib = Path.Combine(fixture.Root, "lib");
        Directory.CreateDirectory(lib);
        EmitFixture.Emit(lib, "Vendor", Vendor, "Vendor.cs");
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
    public void Crypto_NativeImports_AreClassifiedByTheirName()
    {
        var result = Analyze();

        var md5Lines = result.Findings
            .Where(finding => finding.RuleId == "DOSAI-CRYPTO-WEAK-HASH-MD5")
            .Select(finding => finding.Location.LineNumber)
            .ToList();
        Assert.Contains(LineOf("Imported.EVP_md5());"), md5Lines);
        Assert.Contains(LineOf("Generated.EVP_md5());"), md5Lines);
        Assert.Contains(result.Operations, operation => operation.Symbol == "Contoso.Imported.EVP_md5()");
        Assert.Contains(result.Operations, operation => operation.Symbol == "Contoso.Generated.EVP_md5()");
    }

    [Fact]
    public void Crypto_OutsideMemberTakingACryptoType_IsAnOperation()
    {
        var result = Analyze();

        Assert.Contains(result.Operations, operation =>
            (operation.Symbol ?? "").StartsWith("Vendor.Certs.Load(", StringComparison.Ordinal) &&
            operation.Location.LineNumber == LineOf("Vendor.Certs.Load"));
    }

    [Fact]
    public void Crypto_OutsideMemberNamedRandomWithoutACryptoType_IsStillNoCryptoUse()
    {
        var result = Analyze();

        Assert.DoesNotContain(result.Operations, operation => (operation.Symbol ?? "").Contains("RandomMode", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-INSECURE-RNG" &&
            finding.Location.LineNumber == LineOf("Vendor.Sampler.RandomMode"));
    }
}
