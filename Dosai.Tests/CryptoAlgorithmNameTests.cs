using Depscan.Crypto;
using Depscan;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     What <c>crypto</c> reports for a string literal, by the algorithm names of BouncyCastle,
///     OpenSSL, the IANA TLS suites, JOSE and .NET (issue #182, review of pull request #190).
///     A literal counts when its whole value is a name. The names share one tree per language, so
///     a name that must give nothing stands beside names that do.
/// </summary>
public sealed class CryptoAlgorithmNameTests
{
    /// <summary>Name, the assets it gives, and the weak-algorithm findings without their prefix.</summary>
    public static TheoryData<string, string, string> AlgorithmNames => new()
    {
        { "DES/CBC/PKCS7Padding", "DES/RC2/RC4", "CIPHER/High" },
        { "DES/CBC/WithCTS", "DES/RC2/RC4", "CIPHER/High" },
        { "DES-CBC3-SHA", "3DES, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "RC4-MD5", "DES/RC2/RC4, MD5", "CIPHER/High, HASH-MD5/High" },
        { "RSA-OAEP", "RSA", "" },
        { "RSA-OAEP-256", "RSA", "" },
        { "RSA-PSS", "RSA", "" },
        { "RSA//PKCS1Padding", "RSA", "" },
        { "RSA/ECB/OAEPWithSHA-256AndMGF1Padding", "RSA", "" },
        { "RSA//OAEPPadding", "RSA", "" },
        { "DESede/CBC/WithCTS", "3DES", "CIPHER/High" },
        { "DESede", "3DES", "CIPHER/High" },
        { "SHA1withRSA", "RSA, SHA-1", "HASH-SHA1/Medium" },
        { "SHA-256withRSAandMGF1", "RSA, SHA-2", "" },
        { "RC4", "DES/RC2/RC4", "CIPHER/High" },
        { "ARCFOUR", "DES/RC2/RC4", "CIPHER/High" },
        { "DES/CFB8/NoPadding", "DES/RC2/RC4", "CIPHER/High" },
        { "AES/CBC/PKCS7Padding", "AES", "" },
        { "AES/GCM/NoPadding", "AES-GCM", "" },
        { "AES//PKCS5", "AES", "" },
        { "PSSwithRSA", "RSA", "" },
        { "RSASSA-PSS", "RSA", "" },
        { "SHA1WITHRSA/PSS", "RSA, SHA-1", "HASH-SHA1/Medium" },
        { "MD5WITHRSA/ISO9796-2", "MD5, RSA", "HASH-MD5/High" },
        { "SHA1/DSA", "DSA, SHA-1", "HASH-SHA1/Medium, SIGNATURE/Medium" },
        { "SHA-1/ECDSA", "ECDSA, SHA-1", "HASH-SHA1/Medium" },
        { "DSAWITHSHA1", "DSA, SHA-1", "HASH-SHA1/Medium, SIGNATURE/Medium" },
        { "NONEwithRSA", "RSA", "" },
        { "SHA256WithRSAEncryption", "RSA, SHA-2", "" },
        { "ecdsa-with-SHA256", "ECDSA, SHA-2", "" },
        { "id-rsassa-pkcs1-v1_5-with-sha3-256", "RSA, SHA-3", "" },
        { "PBEWithMD5AndDES", "DES/RC2/RC4, MD5", "CIPHER/High, HASH-MD5/High" },
        { "PBEWITHSHAAND3-KEYTRIPLEDES-CBC", "3DES, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "PBEWITHSHAAND128BITRC4", "DES/RC2/RC4, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "HmacSHA1", "HMAC-SHA1", "" },
        { "HMAC-SHA1", "HMAC-SHA1", "" },
        { "HMAC-SHA-1", "HMAC-SHA1", "" },
        { "HMAC-SHA", "HMAC-SHA1", "" },
        { "HMAC-MD5", "HMAC-MD5", "" },
        { "HMAC-SHA256", "HMAC", "" },
        { "HMAC-SHA-256", "HMAC", "" },
        { "hmac-md5", "HMAC-MD5", "" },
        { "hmac-md5-96", "HMAC-MD5", "" },
        { "hmac-sha1", "HMAC-SHA1", "" },
        { "hmac-sha2-256", "HMAC", "" },
        { "hmac-sha3-256", "HMAC-SHA3", "" },
        { "TLS_RSA_WITH_RC4_128_MD5", "DES/RC2/RC4, MD5, RSA", "CIPHER/High, HASH-MD5/High" },
        { "TLS_RSA_WITH_3DES_EDE_CBC_SHA", "3DES, RSA, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "SSL_RSA_WITH_DES_CBC_SHA", "DES/RC2/RC4, RSA, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "TLS_RSA_EXPORT_WITH_RC4_40_MD5", "DES/RC2/RC4, MD5, RSA", "CIPHER/High, HASH-MD5/High" },
        { "TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256", "AES-GCM, ECDH, RSA, SHA-2", "" },
        { "TLS_CHACHA20_POLY1305_SHA256", "ChaCha20-Poly1305, SHA-2", "" },
        { "TLS_AES_128_CCM_8_SHA256", "AES-CCM, SHA-2", "" },
        { "TLS_DHE_DSS_WITH_AES_256_CBC_SHA", "AES, DSA, SHA-1", "HASH-SHA1/Medium, SIGNATURE/Medium" },
        { "DES-EDE3-CBC", "3DES", "CIPHER/High" },
        { "DES-EDE-CBC", "3DES", "CIPHER/High" },
        { "DES-CBC", "DES/RC2/RC4", "CIPHER/High" },
        { "des-cbc", "DES/RC2/RC4", "CIPHER/High" },
        { "des-ede3-cbc", "3DES", "CIPHER/High" },
        { "des3-wrap", "3DES", "CIPHER/High" },
        { "rc2-40-cbc", "DES/RC2/RC4", "CIPHER/High" },
        { "RC4-HMAC-MD5", "DES/RC2/RC4, HMAC-MD5", "CIPHER/High" },
        { "RC4-SHA", "DES/RC2/RC4, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "MD5-SHA1", "MD5, SHA-1", "HASH-MD5/High, HASH-SHA1/Medium" },
        { "aes-128-cbc-hmac-sha1", "AES, HMAC-SHA1", "" },
        { "aes-128-cbc-hmac-sha256", "AES, HMAC", "" },
        { "id-aes256-wrap-pad", "AES", "" },
        { "AES-256-GCM", "AES-GCM", "" },
        { "AES-256-XTS", "AES", "" },
        { "ECDHE-RSA-AES256-GCM-SHA384", "AES-GCM, ECDH, RSA, SHA-2", "" },
        { "ECDHE-ECDSA-CHACHA20-POLY1305", "ChaCha20-Poly1305, ECDH, ECDSA", "" },
        { "ECDHE-RSA-DES-CBC3-SHA", "3DES, ECDH, RSA, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "EXP-RC2-CBC-MD5", "DES/RC2/RC4, MD5", "CIPHER/High, HASH-MD5/High" },
        { "DHE-DSS-CAMELLIA128-SHA", "DSA, SHA-1", "HASH-SHA1/Medium, SIGNATURE/Medium" },
        { "RSA-PSK-AES128-CBC-SHA256", "AES, RSA, SHA-2", "" },
        { "RSA-SHA1", "RSA, SHA-1", "HASH-SHA1/Medium" },
        { "RSA-SHA1-2", "RSA, SHA-1", "HASH-SHA1/Medium" },
        { "RSA-SHA256", "RSA, SHA-2", "" },
        { "RSA-MD5", "MD5, RSA", "HASH-MD5/High" },
        { "RSA-SHA512/224", "RSA, SHA-512", "" },
        { "sha1WithRSAEncryption", "RSA, SHA-1", "HASH-SHA1/Medium" },
        { "ssl3-md5", "MD5", "HASH-MD5/High" },
        { "SHA2-256", "SHA-2", "" },
        { "SHA-1", "SHA-1", "HASH-SHA1/Medium" },
        { "SHA-256", "SHA-2", "" },
        { "SHA-512/256", "SHA-512", "" },
        { "SHA3-256", "SHA-3", "" },
        { "SHAKE128", "SHAKE", "" },
        { "SHA1", "SHA-1", "HASH-SHA1/Medium" },
        { "MD5", "MD5", "HASH-MD5/High" },
        { "3DES", "3DES", "CIPHER/High" },
        { "TripleDES", "3DES", "CIPHER/High" },
        { "DES3", "3DES", "CIPHER/High" },
        { "DES", "DES/RC2/RC4", "CIPHER/High" },
        { "DES/ECB", "DES/RC2/RC4", "CIPHER/High" },
        { "RC2", "DES/RC2/RC4", "CIPHER/High" },
        { "RSA", "RSA", "" },
        { "DSA", "DSA", "SIGNATURE/Medium" },
        { "ECDSA", "ECDSA", "" },
        { "ECDH", "ECDH", "" },
        { "HMACSHA1", "HMAC-SHA1", "" },
        { "HMACMD5", "HMAC-MD5", "" },
        { "HMACSHA256", "HMAC", "" },
        { "HS256", "HMAC", "" },
        { "RS256", "RSA", "" },
        { "ES256", "ECDSA", "" },
        { "A256GCM", "AES-GCM", "" },
        { "A128CBC-HS256", "AES", "" },
        { "ECDH-ES+A128KW", "AES, ECDH", "" },
        { "RSA1_5", "RSA", "" },
        { "RSA-2048", "RSA", "" },
        { "AES-256", "AES", "" },
        { "ECDSA-P256", "ECDSA", "" },
        { "ChaCha20-Poly1305", "ChaCha20-Poly1305", "" },
        { "ML-KEM-768", "ML-KEM", "" },
        { "ML-DSA-65", "ML-DSA", "" },
        { "SLH-DSA", "SLH-DSA", "" },
        { "SLH-DSA-SHA2-128s", "SLH-DSA", "" },
        { "System.Security.Cryptography.MD5", "MD5", "HASH-MD5/High" },
        { "System.Security.Cryptography.RijndaelManaged", "AES", "" },
        { "SLH-DSA-SHAKE-256f", "SLH-DSA", "" },
        { "AES", "AES", "" },
        { "Aes", "AES", "" },
        { "ECDsa", "ECDSA", "" },
        { "AesGcm", "AES-GCM", "" },
        { "HmacSHA256", "HMAC", "" },
        { "DESEDE", "3DES", "CIPHER/High" },
        { "Rijndael", "AES", "" },
        { "System.Security.Cryptography.SHA1CryptoServiceProvider", "SHA-1", "HASH-SHA1/Medium" },
        { "SHA1CryptoServiceProvider", "SHA-1", "HASH-SHA1/Medium" },
        { "SHA1Managed", "SHA-1", "HASH-SHA1/Medium" },
        { "System.Security.Cryptography.SHA1Cng", "SHA-1", "HASH-SHA1/Medium" },
        { "MD5CryptoServiceProvider", "MD5", "HASH-MD5/High" },
        { "TripleDESCryptoServiceProvider", "3DES", "CIPHER/High" },
        { "DESCryptoServiceProvider", "DES/RC2/RC4", "CIPHER/High" },
        { "RC2CryptoServiceProvider", "DES/RC2/RC4", "CIPHER/High" },
        { "Triple DES", "3DES", "CIPHER/High" },
        { "AesManaged", "AES", "" },
        { "SHA256Managed", "SHA-2", "" },
        { "System.Security.Cryptography.HashAlgorithm", "SHA-1", "HASH-SHA1/Medium" },
        { "System.Security.Cryptography.SymmetricAlgorithm", "AES", "" },
        { "System.Security.Cryptography.HMAC", "HMAC-SHA1", "" },
        { "http://www.w3.org/2000/09/xmldsig#rsa-sha1", "RSA, SHA-1", "HASH-SHA1/Medium" },
        { "http://www.w3.org/2000/09/xmldsig#sha1", "SHA-1", "HASH-SHA1/Medium" },
        { "http://www.w3.org/2001/04/xmldsig-more#md5", "MD5", "HASH-MD5/High" },
        { "http://www.w3.org/2001/04/xmlenc#tripledes-cbc", "3DES", "CIPHER/High" },
        { "http://www.w3.org/2001/04/xmlenc#aes256-cbc", "AES", "" },
        { "PBKDF2WithHmacSHA1", "HMAC-SHA1, PBKDF2", "" },
        { "PBKDF2WithHmacSHA256AndUTF8", "HMAC, PBKDF2", "" },
        { "PBKDF2WithHmacSHA224", "PBKDF2", "" },
        { "AES128", "AES", "" },
        { "AES256", "AES", "" },
        { "AES_256_GCM", "AES-GCM", "" },
        { "DES_EDE3_CBC", "3DES", "CIPHER/High" },
        { "arcfour", "DES/RC2/RC4", "CIPHER/High" },
        { "arcfour256", "DES/RC2/RC4", "CIPHER/High" },
        { "ecdsa-sha2-nistp384", "ECDSA, SHA-2", "" },
        { "TLS_ECCPWD_WITH_AES_128_GCM_SHA256", "AES-GCM, SHA-2", "" },
        { "ECDHE-RSA-AES128-SHA:DES-CBC3-SHA", "3DES, AES, ECDH, RSA, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "HIGH:!aNULL:RC4", "DES/RC2/RC4", "CIPHER/High" },
        { "ECDHE+AESGCM:DHE+AESGCM", "AES-GCM, ECDH", "" },
        { "RC4-MD5 DES-CBC3-SHA", "3DES, DES/RC2/RC4, MD5, SHA-1", "CIPHER/High, HASH-MD5/High, HASH-SHA1/Medium" },
        { "DEFAULT:!RC4-MD5:AES128-SHA", "AES, SHA-1", "HASH-SHA1/Medium" },
        { "RC4-MD5:AES128-SHA256:!MD5", "AES, SHA-2", "" },
        { "!RC4:AES128-SHA256:RC4-SHA", "AES, SHA-2", "" },
        { "DES-CBC3-SHA:AES128-SHA256:-3DES", "AES, SHA-2", "" },
        { "-RC4:RC4-SHA", "DES/RC2/RC4, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "AES128-SHA256:!ECDHE+SHA1:@STRENGTH", "AES, SHA-2", "" },
        { "MD5:SHA1", "MD5, SHA-1", "HASH-MD5/High, HASH-SHA1/Medium" },
        { "RC4-MD5:!EXP-RC4-MD5", "DES/RC2/RC4, MD5", "CIPHER/High, HASH-MD5/High" },
        { "RC4-MD5:RC4-SHA:!RC4-MD5", "DES/RC2/RC4, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "rc4-md5:RC4-SHA:!RC4-MD5", "DES/RC2/RC4, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "AES256-SHA:!AES128", "AES, SHA-1", "HASH-SHA1/Medium" },
        { "AES128-SHA:DES-CBC3-SHA:!AES128", "3DES, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "TLS_RSA_WITH_AES_128_CBC_SHA:DES-CBC3-SHA:!AES128", "3DES, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "AES128-GCM-SHA256:DES-CBC3-SHA:!AES", "3DES, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
        { "AES:!AES128", "AES", "" },
        { "ECDHE+AESGCM:!AES128:!SHA1", "AES-GCM, ECDH", "" },
        { "ECDHE-RSA-AES128-SHA:!ECDHE-RSA-AES256-SHA", "AES, ECDH, RSA, SHA-1", "HASH-SHA1/Medium" },
        { "AES128-SHA256:!AESCCM8:AES128-CCM", "AES, AES-CCM, SHA-2", "" },
        { "AES128-CCM8:AES128-SHA256:!AESCCM8", "AES, SHA-2", "" },
        { "AES128-GCM-SHA256:!SHA256", "AES-GCM, SHA-2", "" },
        { "AES128-SHA256:AES128-SHA:!SHA256", "AES, SHA-1", "HASH-SHA1/Medium" },
        { "AES128-SHA:+RC4", "AES, SHA-1", "HASH-SHA1/Medium" },
        { "RC4-SHA:AES128-SHA:+RC4", "AES, DES/RC2/RC4, SHA-1", "CIPHER/High, HASH-SHA1/Medium" },
    };

    /// <summary>
    ///     Paths, sentences, namespaces, header and product names, words with no classification, and
    ///     single words in a case that names a key, a property or a file extension.
    /// </summary>
    public static TheoryData<string> OtherStrings =>
    [
        "DES/index.html",
        "docs/DES/ECB",
        "DES/ECB/readme",
        "DES/ECB/PKCS7Padding/x",
        "RSA/SHA",
        "RSA/Keys",
        "DSA/Algorithms",
        "AES/RSA",
        "/etc/ssl/RSA",
        "DES-index",
        "Content-MD5",
        "Random-DES",
        "MD5-checksum",
        "x-amz-content-sha256",
        "sha512-abc123",
        "MD5.Create",
        "Contoso.MD5",
        "System.Security.Cryptography.Foo",
        "Use MD5",
        "MD5 SHA1",
        "SHA256SUMS",
        "md5sum",
        "des",
        "Des",
        "SHA",
        "sha",
        "SHA-2",
        "AES256Managed",
        "DES Moines",
        "SSL_CTX_new",
        "SSL_VERIFY_PEER",
        "TLS_EMPTY_RENEGOTIATION_INFO_SCSV",
        "128-MD5",
        "CBC-DES",
        "with",
        "withRSA",
        "startswith",
        "MD5withFoo",
        "FooWithRSA",
        "RSAwithRSA",
        "PBEWithFooAndBar",
        "HMAC",
        "HMAC-RIPEMD160",
        "HMAC-SHA224",
        "NONE",
        "ECB",
        "DES/RC2/RC4",
        "RSA/",
        "/MD5",
        "MD5/",
        "-MD5",
        "MD5-",
        "DES:",
        "hs256",
        "Blowfish/CBC",
        "CAMELLIA-128-CBC",
        "SHA224",
        "DESX-CBC",
        "AES-ML",
        "RSA/x/y",
        "md5",
        "sha1",
        "rsa",
        "aes",
        "dsa",
        "rc4",
        "des3",
        "3des",
        "sha-1",
        "sha-256",
        "sha-512/256",
        "sha3_256",
        "desede",
        "tripledes",
        "ecdsa",
        "Md5",
        "Rsa",
        "Dsa",
        "System.Security.Cryptography",
        "System.Security.Cryptography.SHA1Provider",
        "System.Security.Cryptography.HashAlgorithmName",
        "HashAlgorithm",
        "sha1managed",
        "SHA1Provider",
        "http://www.w3.org/2000/09/xmldsig#base64",
        "http://www.w3.org/2000/09/XMLDSIG#RSA-SHA1",
        "PBKDF2WithFoo",
        "PBKDF2With",
        "!RC4",
        "-MD5:!SHA1",
        "!aNULL:!MD5",
        "HIGH:!aNULL",
        "HIGH, MD5",
        "MD5,SHA1",
        "AES128, AES256",
        "md5:sha1",
        "Jwt:RS256",
        "rsa:2048",
        "DES:AB:CD",
        "RC4-MD5 failed",
        "SHA1-ID",
        "ID-DES",
        "PAD-DES",
        "MAC-DES",
        "with-DES",
        "CBC3-SHA",
        "PSS/DSA",
        "des_cbc",
        "MD5_SUM",
        "RC4-SHA:",
    ];

    private static readonly Lazy<CryptoAnalysisResult> CSharp =
        new(() => Analyze("Names.cs", CSharpSource(Literals())));

    private static readonly Lazy<CryptoAnalysisResult> VisualBasic =
        new(() => Analyze("Names.vb", VisualBasicSource(Literals())));

    private static List<string> Literals()
    {
        IEnumerable<object?[]> named = AlgorithmNames;
        IEnumerable<object?[]> others = OtherStrings;
        return [.. named.Concat(others).Select(row => (string)row[0]!)];
    }

    private static string CSharpSource(IEnumerable<string> names) =>
        "public class Settings { public string Algorithm { get; set; } }\n"
        + "public static class Names { public static void Use(Settings settings) {\n"
        + string.Concat(names.Select(name => $"settings.Algorithm = \"{name}\";\n")) + "} }\n";

    private static string VisualBasicSource(IEnumerable<string> names) =>
        "Public Class Settings : Public Property Algorithm As String : End Class\n"
        + "Public Module Names : Public Sub Use(settings As Settings)\n"
        + string.Concat(names.Select(name => $"settings.Algorithm = \"{name}\"\n")) + "End Sub : End Module\n";

    private static CryptoAnalysisResult Analyze(string file, string source)
    {
        using var tree = new TempTree("crypto-names");
        File.WriteAllText(Path.Combine(tree.Root, file), source);
        return CryptoAnalyzer.Analyze(tree.Root);
    }

    // The first two lines of each source are its declarations.
    private static int LineOf(string name) => Literals().IndexOf(name) + 3;

    private static void AssertReported(CryptoAnalysisResult result, string name, string assets, string findings)
    {
        var line = LineOf(name);
        var reported = result.Assets.Where(asset => asset.Location.LineNumber == line).Select(asset => asset.Name);
        Assert.Equal(assets, Joined(reported));
        Assert.Equal(findings, Joined(result.Findings.Where(finding => finding.Location.LineNumber == line)
            .Select(finding => $"{finding.RuleId.Replace("DOSAI-CRYPTO-WEAK-", "")}/{finding.Severity}")));
    }

    private static string Joined(IEnumerable<string> values) => string.Join(", ", values.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(AlgorithmNames))]
    public void CSharp_AlgorithmName_GivesItsAlgorithms(string name, string assets, string findings) =>
        AssertReported(CSharp.Value, name, assets, findings);

    [Theory]
    [MemberData(nameof(AlgorithmNames))]
    public void VisualBasic_AlgorithmName_GivesItsAlgorithms(string name, string assets, string findings) =>
        AssertReported(VisualBasic.Value, name, assets, findings);

    [Theory]
    [MemberData(nameof(OtherStrings))]
    public void CSharp_OtherString_GivesNothing(string value) => AssertReported(CSharp.Value, value, "", "");

    [Theory]
    [MemberData(nameof(OtherStrings))]
    public void VisualBasic_OtherString_GivesNothing(string value) => AssertReported(VisualBasic.Value, value, "", "");

    // A concatenation of constants is one string. In any other one each literal is read by itself.
    [Theory]
    [InlineData("Use(\"DES-\" + \"CBC3-SHA\");", "Use(\"DES-\" & \"CBC3-SHA\")", "TripleDES SHA1")]
    [InlineData("Use((\"DES-\" + \"CBC3\") + \"-SHA\");", "Use((\"DES-\" & \"CBC3\") & \"-SHA\")", "TripleDES SHA1")]
    [InlineData("Use(Prefix + \"-CBC\");", "Use(Prefix & \"-CBC\")", "DES")]
    [InlineData("Use(\"RC4\" + args);", "Use(\"RC4\" & args)", "RC4")]
    [InlineData("Use(args + \"DES-CBC\" + \"-SHA\");", "Use(args & \"DES-CBC\" & \"-SHA\")", "DES")]
    [InlineData("Use(\"DES\" + \"/\" + args);", "Use(\"DES\" & \"/\" & args)", "DES")]
    [InlineData("args += \"MD5\";", "args &= \"MD5\"", "MD5")]
    public void Concatenation_IsReadAsAWhole(string csharp, string visualBasic, string expected)
    {
        var first = Analyze("Program.cs",
            "public static class Program { const string Prefix = \"DES\"; static void Use(string s) { }\n"
            + $"public static void Run(string args) {{\n{csharp}\n}} }}\n");
        var second = Analyze("Program.vb",
            "Public Module Program : Private Const Prefix As String = \"DES\"\nSub Use(s As String) : End Sub\n"
            + $"Sub Run(args As String)\n{visualBasic}\nEnd Sub : End Module\n");

        // The constant's own declaration is line 1 (C#) and line 1 (Visual Basic).
        foreach (var result in (CryptoAnalysisResult[])[first, second])
        {
            Assert.Equal(expected, string.Join(" ", result.Operations
                .Where(operation => operation.Location.LineNumber > 1).Select(operation => operation.Symbol)));
        }
    }

    [Theory]
    [InlineData("\"DES-\"u8 + \"CBC3-SHA\"u8", "TripleDES SHA1")]
    [InlineData("\"DES\"u8 + \"de-ch\"u8", "")]
    public void CSharp_Utf8Concatenation_IsReadAsAWhole(string value, string expected)
    {
        var result = Analyze("Program.cs",
            $"public static class Program {{ static System.ReadOnlySpan<byte> Name => {value}; }}\n");

        Assert.Equal(expected, string.Join(" ", result.Operations.Select(operation => operation.Symbol)));
    }

    // A declared operator takes the literal as an argument, so the literal is whole.
    [Fact]
    public void CSharp_LiteralGivenToADeclaredOperator_IsAUse()
    {
        var result = Analyze("Program.cs",
            "public sealed class Key { public static Key operator +(Key key, string name) => key;\n"
            + " public static Key Make(Key key) => key + \"MD5\"; }\n");

        Assert.Equal("MD5", Assert.Single(result.Operations).Symbol);
    }

    [Theory]
    [InlineData("static void Run() => Use(\"DES-ECB\");")]
    [InlineData("static void Run() { Use(\"DES-ECB\"); }")]
    [InlineData("static void Run() { System.Action a = () => Use(\"DES-ECB\"); a(); }")]
    public void CSharp_LiteralOnADeclarationLine_IsAUse(string member)
    {
        var result = Analyze("Program.cs",
            $"public static class Program {{ static void Use(string s) {{ }}\n{member}\n}}\n");

        Assert.Equal("DES", Assert.Single(result.Operations).Symbol);
    }

    [Theory]
    [InlineData("Use(\"RC4-MD5\");", "3:6 RC4, 3:10 MD5")]
    [InlineData("Use(@\"DES-CBC3-SHA\");", "3:7 TripleDES, 3:16 SHA1")]
    [InlineData("Use(\"MD5\"u8.ToString());", "3:6 MD5")]
    [InlineData("Use(\"\"\"\n    RC4-MD5\n    \"\"\");", "4:5 RC4, 4:9 MD5")]
    // A value written with an escape is placed where the literal starts.
    [InlineData("Use(\"\\u004DD5\");", "3:5 MD5")]
    // One name is one use per line, in code or in a string.
    // An excluded item is not where a name is used.
    [InlineData("Use(\"!RC4-SHA:RC4-MD5\");", "3:15 RC4, 3:19 MD5")]
    [InlineData("Use(\"MD5\"); Use(MD5.Create().ToString()); Use(\"MD5\");", "3:6 MD5")]
    [InlineData("Use($\"{1}RC4\");", "")]
    public void CSharp_LiteralUse_IsPlacedAtTheName(string statement, string expected)
    {
        var result = Analyze("Program.cs",
            "public static class Program { static void Use(string s) { }\n"
            + $" public static void Main() {{\n{statement}\n}} }}\n");

        Assert.Equal(expected, string.Join(", ", result.Operations
            .Select(operation =>
                $"{operation.Location.LineNumber}:{operation.Location.ColumnNumber} {operation.Symbol}")));
    }
}
