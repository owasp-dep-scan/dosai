namespace Depscan.Crypto;

/// <summary>
///     The names that are read only as they are written: .NET's class names and the names and
///     URIs that <c>CryptoConfig</c> and <c>SignedXml</c> define, SSH's algorithm names, and
///     Java's <c>PBKDF2With...</c> key factories.
/// </summary>
internal static class CryptoFrameworkNames
{
    public const string DotNetNamespace = "System.Security.Cryptography.";

    private const string XmlDsig = "http://www.w3.org/2000/09/xmldsig#";
    private const string XmlDsigMore = "http://www.w3.org/2001/04/xmldsig-more#";
    private const string XmlEnc = "http://www.w3.org/2001/04/xmlenc#";

    /// <summary>Class names and <c>CryptoConfig</c> names, with or without the namespace.</summary>
    private static readonly Dictionary<string, string> Types = TypeNames(
        ("MD5", "MD5", "CryptoServiceProvider Managed Cng"),
        ("SHA1", "SHA1", "CryptoServiceProvider Managed Cng"),
        ("SHA256", "SHA256", "CryptoServiceProvider Managed Cng"),
        ("SHA384", "SHA384", "CryptoServiceProvider Managed Cng"),
        ("SHA512", "SHA512", "CryptoServiceProvider Managed Cng"),
        ("DES", "DES", "CryptoServiceProvider"), ("RC2", "RC2", "CryptoServiceProvider"),
        ("TripleDES", "TripleDES", "CryptoServiceProvider Cng"),
        ("Aes", "Aes", "CryptoServiceProvider Managed Cng"),
        ("RSA", "RSA", "CryptoServiceProvider Cng OpenSsl"), ("DSA", "DSA", "Cng OpenSsl"),
        ("ECDsa", "ECDsa", "Cng OpenSsl"), ("ECDiffieHellman", "ECDiffieHellman", "Cng OpenSsl"),
        ("RandomNumberGenerator", "RandomNumberGenerator", ""),
        ("RNGCryptoServiceProvider", "RNGCryptoServiceProvider", ""),
        ("TripleDES", "Triple DES", ""));

    /// <summary>The base classes <c>CryptoConfig</c> creates by their full names only.</summary>
    private static readonly Dictionary<string, string> BaseClasses = new(StringComparer.Ordinal)
    {
        ["HashAlgorithm"] = "SHA1", ["SymmetricAlgorithm"] = "Rijndael", ["AsymmetricAlgorithm"] = "RSA",
        ["HMAC"] = "HMACSHA1", ["KeyedHashAlgorithm"] = "HMACSHA1"
    };

    private static readonly Dictionary<string, string[]> Exact = new(StringComparer.Ordinal)
    {
        [XmlDsig + "sha1"] = ["SHA1"], [XmlEnc + "sha256"] = ["SHA256"], [XmlDsigMore + "sha384"] = ["SHA384"],
        [XmlEnc + "sha512"] = ["SHA512"], [XmlDsigMore + "md5"] = ["MD5"],
        [XmlDsig + "rsa-sha1"] = ["RSA", "SHA1"], [XmlDsigMore + "rsa-sha256"] = ["RSA", "SHA256"],
        [XmlDsigMore + "rsa-sha384"] = ["RSA", "SHA384"], [XmlDsigMore + "rsa-sha512"] = ["RSA", "SHA512"],
        [XmlDsig + "dsa-sha1"] = ["DSA", "SHA1"], [XmlDsig + "hmac-sha1"] = ["HMACSHA1"],
        [XmlDsigMore + "hmac-md5"] = ["HMACMD5"], [XmlDsigMore + "hmac-sha256"] = ["HMACSHA256"],
        [XmlDsigMore + "hmac-sha384"] = ["HMACSHA384"], [XmlDsigMore + "hmac-sha512"] = ["HMACSHA512"],
        [XmlEnc + "des-cbc"] = ["DES"], [XmlEnc + "tripledes-cbc"] = ["TripleDES"],
        [XmlEnc + "kw-tripledes"] = ["TripleDES"], [XmlEnc + "aes128-cbc"] = ["Aes"],
        [XmlEnc + "aes192-cbc"] = ["Aes"], [XmlEnc + "aes256-cbc"] = ["Aes"], [XmlEnc + "kw-aes128"] = ["Aes"],
        [XmlEnc + "kw-aes192"] = ["Aes"], [XmlEnc + "kw-aes256"] = ["Aes"], [XmlEnc + "rsa-1_5"] = ["RSA"],
        [XmlEnc + "rsa-oaep-mgf1p"] = ["RSA"],
        ["arcfour"] = ["RC4"], ["arcfour128"] = ["RC4"], ["arcfour256"] = ["RC4"],
        ["ecdsa-sha2-nistp256"] = ["ECDsa", "SHA256"], ["ecdsa-sha2-nistp384"] = ["ECDsa", "SHA384"],
        ["ecdsa-sha2-nistp521"] = ["ECDsa", "SHA512"]
    };

    /// <summary>The PRF digests of Java's key factories; one without a classification gives PBKDF2 alone.</summary>
    private static readonly Dictionary<string, string?> Pbkdf2Digests = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MD5"] = "HMACMD5", ["SHA1"] = "HMACSHA1", ["SHA224"] = null, ["SHA256"] = "HMACSHA256",
        ["SHA384"] = "HMACSHA384", ["SHA512"] = "HMACSHA512", ["SHA512/224"] = "HMACSHA512",
        ["SHA512/256"] = "HMACSHA512", ["SHA3-224"] = null, ["SHA3-256"] = "HMACSHA3_256",
        ["SHA3-384"] = "HMACSHA3_384", ["SHA3-512"] = "HMACSHA3_512"
    };

    /// <summary>The algorithms <paramref name="value" /> names, null when it is none of these names.</summary>
    public static List<CryptoNamePart>? Read(string value)
    {
        if (Exact.TryGetValue(value, out var words))
        {
            return words.Select(word => new CryptoNamePart(word, value)).ToList();
        }

        return Types.TryGetValue(value, out var type) ? [new(type, value)] : KeyFactory(value);
    }

    /// <summary>A name after <see cref="DotNetNamespace" />: a class that is an algorithm, or a base class.</summary>
    public static string? Qualified(string name) =>
        Types.GetValueOrDefault(name) ?? BaseClasses.GetValueOrDefault(name);

    private static List<CryptoNamePart>? KeyFactory(string value)
    {
        const string prefix = "PBKDF2With";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var digest = value[prefix.Length..];
        if (digest.StartsWith("Hmac", StringComparison.OrdinalIgnoreCase))
        {
            digest = digest[4..];
        }

        var encoding = digest.IndexOf("And", StringComparison.OrdinalIgnoreCase);
        digest = encoding < 0 ? digest : digest[..encoding];
        if (!Pbkdf2Digests.TryGetValue(digest, out var mac))
        {
            return null;
        }

        CryptoNamePart derivation = new("PBKDF2", value[..6]);
        return mac is null ? [derivation] : [derivation, new(mac, digest)];
    }

    private static Dictionary<string, string> TypeNames(params (string Word, string Name, string Suffixes)[] entries)
        => entries.SelectMany(entry => entry.Suffixes.Split(' ').Append(string.Empty).Distinct()
                .Select(suffix => (Name: entry.Name + suffix, entry.Word)))
            .ToDictionary(pair => pair.Name, pair => pair.Word, StringComparer.Ordinal);
}
