using Depscan.Crypto;
using Xunit;

namespace Dosai.Tests;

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

    [Fact]
    public void Crypto_OutsideMemberReturningACryptoType_IsClassifiedByThatType()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Keys
                {
                    public static RSA Load(string name) => null;

                    public static X509Certificate2[] Find(string subject) => null;
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Keys.Load("signing"));
                Console.WriteLine(Vendor.Keys.Find("CN=server").Length);
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Keys.Load(string)" && operation.Algorithm == "RSA");
        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Keys.Find(string)" && operation.Algorithm == "X.509");
    }

    [Fact]
    public void Crypto_OutsideMemberReturningTripleDes_IsLabelled3Des()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Factory
                {
                    public static TripleDES CreateCipher() => null;
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Factory.CreateCipher());
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Factory.CreateCipher()" && operation.Algorithm == "3DES");
    }

    [Fact]
    public void Crypto_OutsideMemberReturningSha512_IsLabelledSha512()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Factory
                {
                    public static SHA512 CreateDigest() => null;
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Factory.CreateDigest());
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Factory.CreateDigest()" && operation.Algorithm == "SHA-512");
    }

    [Fact]
    public void Crypto_OutsideGenericMethodReturningItsCryptoTypeArgument_IsClassifiedByThatArgument()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Keys
                {
                    public static T Read<T>(X509Certificate2 certificate) where T : class => null;
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Keys.Read<System.Security.Cryptography.RSA>(new X509Certificate2("server.pfx")));
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Keys.Read(System.Security.Cryptography.X509Certificates.X509Certificate2)"
            && operation.Algorithm == "RSA");
    }

    [Fact]
    public void Crypto_OutsideGenericMethodConstrainedToACryptoType_IsClassifiedByItsTypeArgument()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Signer
                {
                    public static byte[] Sign<TKey>(byte[] data, TKey key) where TKey : AsymmetricAlgorithm => data;

                    public static T Read<T>(string name) where T : AsymmetricAlgorithm => null;
                }
                """
            , mainStatements: """
                System.Security.Cryptography.RSA key = null;
                Console.WriteLine(Vendor.Signer.Sign(new byte[1], key));
                Console.WriteLine(Vendor.Signer.Read<System.Security.Cryptography.RSA>("signing"));
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Signer.Sign(byte[],System.Security.Cryptography.RSA)" && operation.Algorithm == "RSA");
        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Signer.Read(string)" && operation.Algorithm == "RSA");
    }

    [Fact]
    public void Crypto_OutsideGenericMethodConstrainedToACryptoTypeThroughAnotherTypeParameter_IsClassifiedByItsTypeArgument()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Digests
                {
                    public static void Chained<T, U>(T value) where T : U where U : HashAlgorithm { }
                }

                public static class Box<U> where U : HashAlgorithm
                {
                    public static void Put<T>(T value) where T : U { }
                }
                """
            , mainStatements: """
                System.Security.Cryptography.SHA256 sha = null;
                Vendor.Digests.Chained<System.Security.Cryptography.SHA256, System.Security.Cryptography.HashAlgorithm>(sha);
                Vendor.Box<System.Security.Cryptography.HashAlgorithm>.Put(sha);
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Digests.Chained(System.Security.Cryptography.SHA256)" && operation.Algorithm == "SHA-2");
        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Box<System.Security.Cryptography.HashAlgorithm>.Put(System.Security.Cryptography.SHA256)"
            && operation.Algorithm == "SHA-2");
    }

    [Fact]
    public void Crypto_OutsideGenericMethodConstrainedToACollectionOfCryptoTypes_IsClassifiedByItsTypeArgument()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Certificates
                {
                    public static int Count<T>(T certificates) where T : IEnumerable<X509Certificate2> => 0;
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Certificates.Count(new System.Collections.Generic.List<X509Certificate2>()));
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Certificates.Count(System.Collections.Generic.List<System.Security.Cryptography.X509Certificates.X509Certificate2>)"
            && operation.Algorithm == "X.509");
    }

    [Fact]
    public void Crypto_OutsideExtensionMemberOnACryptoReceiver_IsClassifiedByTheReceiver()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class CertificateExtensions
                {
                    extension(X509Certificate2 certificate)
                    {
                        public string Thumb() => null;
                    }
                }
                """
            , mainStatements: """
                var certificate = new X509Certificate2("server.pfx");
                Console.WriteLine(certificate.Thumb());
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.CertificateExtensions.extension(System.Security.Cryptography.X509Certificates.X509Certificate2).Thumb()"
            && operation.Algorithm == "X.509");
    }

    [Fact]
    public void Crypto_OutsideGenericMethodWithASelfReferencingConstraint_IsNoOperation()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Ordering
                {
                    public static T Max<T>(T left, T right) where T : System.IComparable<T> => left;
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Ordering.Max(3, 4));
                """
        );

        Assert.DoesNotContain(result.Operations, operation =>
            (operation.Symbol ?? "").StartsWith("Vendor.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Crypto_OutsideGenericMethodWithConstraintsNamingTheTypeParameterBelowTwice_IsNoOperation()
    {
        const int Levels = 30;
        var pairs = Enumerable
            .Range(1, Levels)
            .Select(level => $"public sealed class P{level} : IPair<P{level - 1}, P{level - 1}> {{ }}");
        var constraints = Enumerable
            .Range(1, Levels)
            .Select(level => $"where T{level} : IPair<T{level - 1}, T{level - 1}>");
        var typeParameters = Enumerable.Range(0, Levels + 1).Select(level => $"T{level}");
        var typeArguments = Enumerable.Range(0, Levels + 1).Select(level => $"P{level}");
        var analysis = Task.Run(
            () => OutsideLibraryTree.AnalyzeCrypto(
                libraryTypes: $$"""
                    public interface IPair<TFirst, TSecond> { }
                    public sealed class P0 { }
                    {{string.Join("\n", pairs)}}
                    public static class Chain
                    {
                        public static void Use<{{string.Join(", ", typeParameters)}}>(T{{Levels}} value)
                            {{string.Join("\n", constraints)}}
                        {
                        }
                    }
                    """
                , mainStatements: $"Vendor.Chain.Use<{string.Join(", ", typeArguments)}>(null);"
            )
        );

        var result = await analysis.WaitAsync(TimeSpan.FromSeconds(120));

        Assert.DoesNotContain(result.Operations, operation =>
            (operation.Symbol ?? "").StartsWith("Vendor.", StringComparison.Ordinal));
    }

    [Fact]
    public void Crypto_OutsideCipherNamedTripleDesTakingACryptoType_IsAWeakCipher()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public sealed class TripleDesCipher
                {
                    public TripleDesCipher(byte[] key, CipherMode mode)
                    {
                    }
                }
                """
            , mainStatements: """
                Console.WriteLine(new Vendor.TripleDesCipher(new byte[24], System.Security.Cryptography.CipherMode.CBC));
                """
        );

        Assert.Contains(result.Findings, finding => finding.RuleId == "DOSAI-CRYPTO-WEAK-CIPHER");
    }

    [Fact]
    public void Crypto_OutsideMemberWithACryptoTypeInsideAGeneric_IsClassifiedByThatType()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Keys
                {
                    public static Task<X509Certificate2> FetchAsync(string name) => null;

                    public static void Trust(IEnumerable<X509Certificate2> roots)
                    {
                    }
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Keys.FetchAsync("signing").Result);
                Vendor.Keys.Trust(new[] { new X509Certificate2("root.cer") });
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Keys.FetchAsync(string)" && operation.Algorithm == "X.509");
        Assert.Contains(result.Operations, operation =>
            (operation.Symbol ?? "").StartsWith("Vendor.Keys.Trust(", StringComparison.Ordinal)
            && operation.Algorithm == "X.509");
    }

    [Fact]
    public void Crypto_OutsideMemberReturningANestedTypeOfAGenericOverACryptoType_IsClassifiedByThatType()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Store
                {
                    public static Dictionary<string, X509Certificate2>.ValueCollection All() => null;
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Store.All());
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Store.All()" && operation.Algorithm == "X.509");
    }

    [Fact]
    public void Crypto_OutsideMemberTakingAFunctionPointerOverACryptoType_IsClassifiedByThatType()
    {
        var result = OutsideLibraryTree.AnalyzeCryptoWithUnsafeLibrary(
            libraryTypes: """
                public static unsafe class Callbacks
                {
                    public static void Use(delegate*<RSA, void> callback)
                    {
                    }

                    public static void Produce(delegate*<Aes> factory)
                    {
                    }
                }
                """
            , mainStatements: """
                unsafe
                {
                    Vendor.Callbacks.Use(null);
                    Vendor.Callbacks.Produce(null);
                }
                """
        );

        Assert.Contains(result.Operations, operation =>
            (operation.Symbol ?? "").StartsWith("Vendor.Callbacks.Use(", StringComparison.Ordinal)
            && operation.Algorithm == "RSA");
        Assert.Contains(result.Operations, operation =>
            (operation.Symbol ?? "").StartsWith("Vendor.Callbacks.Produce(", StringComparison.Ordinal)
            && operation.Algorithm == "AES");
    }

    [Fact]
    public void Crypto_OutsideMemberCalledWithTheCallersOwnTypes_IsClassifiedByItsCryptoTypeOnly()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Store
                {
                    public static X509Certificate2 Find<TKey>(IEnumerable<TKey> keys) => null;

                    public static Dictionary<TKey, X509Certificate2> Index<TKey>(IEnumerable<TKey> keys) => null;
                }
                """
            , programTypes: """
                public sealed class Random
                {
                }

                public sealed class Md5Key
                {
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Store.Find(new System.Collections.Generic.List<Random>()));
                Console.WriteLine(Vendor.Store.Find(new System.Collections.Generic.List<Md5Key>()));
                Console.WriteLine(Vendor.Store.Index(new System.Collections.Generic.List<Md5Key>()));
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Store.Find(System.Collections.Generic.IEnumerable<Contoso.Random>)" && operation.Algorithm == "X.509");
        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Store.Find(System.Collections.Generic.IEnumerable<Contoso.Md5Key>)" && operation.Algorithm == "X.509");
        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Store.Index(System.Collections.Generic.IEnumerable<Contoso.Md5Key>)" && operation.Algorithm == "X.509");
        Assert.DoesNotContain(result.Findings, finding =>
            finding.RuleId is "DOSAI-CRYPTO-INSECURE-RNG" or "DOSAI-CRYPTO-WEAK-HASH-MD5");
    }

    [Fact]
    public void Crypto_OutsideMemberWithNamedTupleElements_IsClassifiedByItsCryptoTypeOnly()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Vault
                {
                    public static (X509Certificate2 Certificate, string Md5) LoadWithDigest(string path) => default;

                    public static Task<(X509Certificate2 Certificate, string Sha1Thumbprint)> LoadAsync(string path) => null;

                    public static void Keep((X509Certificate2 Certificate, string Md5) entry)
                    {
                    }
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Vault.LoadWithDigest("vault.pfx").Certificate);
                Console.WriteLine(Vendor.Vault.LoadAsync("vault.pfx").Result.Certificate);
                Vendor.Vault.Keep(default);
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Vault.LoadWithDigest(string)" && operation.Algorithm == "X.509");
        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Vault.LoadAsync(string)" && operation.Algorithm == "X.509");
        Assert.Contains(result.Operations, operation =>
            (operation.Symbol ?? "").StartsWith("Vendor.Vault.Keep(", StringComparison.Ordinal) && operation.Algorithm == "X.509");
        Assert.DoesNotContain(result.Findings, finding =>
            finding.RuleId is "DOSAI-CRYPTO-WEAK-HASH-MD5" or "DOSAI-CRYPTO-WEAK-HASH-SHA1");
    }

    [Fact]
    public void Crypto_OutsideGenericExtensionMemberOnAConstrainedReceiver_IsClassifiedByTheReceiversType()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class KeyExtensions
                {
                    extension<TKey>(TKey key) where TKey : AsymmetricAlgorithm
                    {
                        public int Bits() => 0;
                    }
                }
                """
            , mainStatements: """
                System.Security.Cryptography.RSA key = null;
                Console.WriteLine(key.Bits());
                """
        );

        Assert.Contains(result.Operations, operation =>
            (operation.Symbol ?? "").StartsWith("Vendor.KeyExtensions.", StringComparison.Ordinal)
            && (operation.Symbol ?? "").EndsWith(".Bits()", StringComparison.Ordinal)
            && operation.Algorithm == "RSA");
    }

    [Fact]
    public void Crypto_OutsideMemberReturningACryptoTypeWithoutALabel_IsClassifiedByItsName()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public static class Ciphers
                {
                    public static SymmetricAlgorithm CreateAesKey() => null;
                }
                """
            , mainStatements: """
                Console.WriteLine(Vendor.Ciphers.CreateAesKey());
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Ciphers.CreateAesKey()" && operation.Algorithm == "AES");
    }

    [Fact]
    public void Crypto_OutsideMemberTakingACryptoType_KeepsTheCryptoTypeArgumentOfItsContainingType()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            libraryTypes: """
                public sealed class Wrapper<TAlgorithm>
                {
                    public byte[] Encrypt(byte[] data, ICryptoTransform transform) => data;
                }
                """
            , mainStatements: """
                var wrapper = new Vendor.Wrapper<System.Security.Cryptography.TripleDES>();
                Console.WriteLine(wrapper.Encrypt(new byte[1], null).Length);
                """
        );

        Assert.Contains(result.Operations, operation =>
            operation.Symbol == "Vendor.Wrapper<System.Security.Cryptography.TripleDES>.Encrypt(byte[],System.Security.Cryptography.ICryptoTransform)"
            && operation.Algorithm == "3DES");
    }

    [Fact]
    public void Crypto_FrameworkGenericMethodCalledWithACryptoType_IsNoOperation()
    {
        var result = OutsideLibraryTree.AnalyzeCrypto(
            mainStatements: """
                var certs = new[] { new X509Certificate2("server.pfx") };
                Console.WriteLine(System.Linq.Enumerable.ToArray(certs).Length);
                Console.WriteLine(System.Linq.Enumerable.Any(certs, certificate => certificate.HasPrivateKey));
                """
        );

        Assert.Contains(result.Operations, operation =>
            (operation.Symbol ?? "").StartsWith("System.Security.Cryptography.X509Certificates.X509Certificate2..ctor(", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Operations, operation =>
            (operation.Symbol ?? "").StartsWith("System.Linq.", StringComparison.Ordinal));
    }
}
