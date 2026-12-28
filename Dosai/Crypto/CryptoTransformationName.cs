namespace Depscan.Crypto;

/// <summary>
///     An algorithm a string names: the word the crypto classifier knows it by, the part of the
///     string that names it, and where to look for that part in a list of names.
/// </summary>
internal readonly record struct CryptoNamePart(string Word, string Spelling, int Start = 0);

/// <summary>
///     Reads a string whose whole value names an algorithm, and gives every algorithm it names.
///     The vocabulary is that of BouncyCastle's <c>CipherUtilities</c>, <c>SignerUtilities</c> and
///     <c>DigestUtilities</c> (<c>DES/CBC/WithCTS</c>, <c>SHA-256withRSAandMGF1</c>), of OpenSSL's
///     cipher, digest and suite names (<c>DES-CBC3-SHA</c>), of the IANA TLS suites
///     (<c>TLS_RSA_WITH_RC4_128_MD5</c>), of JOSE (<c>RSA-OAEP-256</c>, <c>HS256</c>) and of .NET
///     (<c>TripleDES</c>, <c>HMACSHA1</c>), with the names of <see cref="CryptoFrameworkNames" />
///     and the lists of <see cref="CryptoCipherList" />. Every part must be a word of it, which is
///     what tells such a name from a path (<c>DES/index.html</c>), a namespace or a sentence.
/// </summary>
internal static class CryptoTransformationName
{
    /// <summary>The longest value that is read as one name.</summary>
    private const int MaxNameLength = 128;

    /// <summary>The longest value that is read as a cipher list.</summary>
    private const int MaxListLength = 4096;

    private const string PaddingSuffix = "Padding";

    /// <summary>Spellings of one algorithm each. A word with no spelling here has no classification.</summary>
    private static readonly Dictionary<string, string> Algorithms = Spellings(
        ("MD5", "MD5 ssl3-md5"), ("SHA1", "SHA1 SHA-1 ssl3-sha1"),
        ("SHA256", "SHA256 SHA-256 SHA2-256 SHA2-256/192 SHA-256/192 SHA256-192"),
        ("SHA384", "SHA384 SHA-384 SHA2-384"),
        ("SHA512", "SHA512 SHA-512 SHA2-512 SHA-512/224 SHA-512/256 SHA512/224 SHA512/256 SHA512-224 SHA512-256 "
            + "SHA2-512/224 SHA2-512/256 SHA-512(224) SHA-512(256)"),
        ("SHA3_256", "SHA3_256 SHA3-256"), ("SHA3_384", "SHA3_384 SHA3-384"), ("SHA3_512", "SHA3_512 SHA3-512"),
        ("Shake128", "SHAKE128 SHAKE-128 SHAKE128-256"), ("Shake256", "SHAKE256 SHAKE-256 SHAKE256-512"),
        ("Kmac128", "KMAC128 KMAC-128"), ("Kmac256", "KMAC256 KMAC-256"),
        ("KmacXof128", "KmacXof128"), ("KmacXof256", "KmacXof256"),
        ("HMACMD5", "HMACMD5"), ("HMACSHA1", "HMACSHA1"), ("HMACSHA256", "HMACSHA256"),
        ("HMACSHA384", "HMACSHA384"), ("HMACSHA512", "HMACSHA512"),
        ("HMACSHA3_256", "HMACSHA3_256 HMACSHA3-256"), ("HMACSHA3_384", "HMACSHA3_384 HMACSHA3-384"),
        ("HMACSHA3_512", "HMACSHA3_512 HMACSHA3-512"), ("HKDF", "HKDF"),
        ("DES", "DES"), ("TripleDES", "TripleDES 3DES DES3 DESede TDEA"), ("RC2", "RC2"), ("RC4", "RC4 ARC4 ARCFOUR"),
        ("Aes", "Aes AES128 AES192 AES256"), ("AesGcm", "AesGcm"), ("AesCcm", "AesCcm"),
        ("Rijndael", "Rijndael"), ("RijndaelManaged", "RijndaelManaged"),
        ("ChaCha20Poly1305", "ChaCha20Poly1305 ChaCha20-Poly1305 ChaCha20_Poly1305"),
        ("RSA", "RSA RSAES RSASSA"), ("DSA", "DSA"), ("DSACryptoServiceProvider", "DSACryptoServiceProvider"),
        ("ECDsa", "ECDSA"), ("ECDiffieHellman", "ECDiffieHellman ECDH ECDHE"),
        ("X25519", "X25519"), ("X25519DiffieHellman", "X25519DiffieHellman"),
        ("MLKem", "MLKem ML-KEM"), ("MLDsa", "MLDsa ML-DSA"), ("SlhDsa", "SlhDsa SLH-DSA"),
        ("CompositeMLKem", "CompositeMLKem"), ("CompositeMLDsa", "CompositeMLDsa"), ("Hpke", "Hpke"));

    /// <summary>The spellings of .NET, Java and BouncyCastle that are not all upper case.</summary>
    private static readonly HashSet<string> MixedCaseSpellings = new(StringComparer.Ordinal)
    {
        "Aes", "AesGcm", "AesCcm", "TripleDES", "DESede", "Rijndael", "RijndaelManaged", "ChaCha20Poly1305", "ECDsa",
        "ECDiffieHellman", "X25519DiffieHellman", "DSACryptoServiceProvider", "HmacMD5", "HmacSHA1", "HmacSHA256",
        "HmacSHA384", "HmacSHA512", "Kmac128", "Kmac256", "KmacXof128", "KmacXof256", "Shake128", "Shake256", "MLKem",
        "MLDsa", "SlhDsa", "CompositeMLKem", "CompositeMLDsa", "Hpke"
    };

    /// <summary>JOSE's "alg" and "enc" values (RFC 7518), which are case-sensitive.</summary>
    private static readonly Dictionary<string, string[]> Jose = new(StringComparer.Ordinal)
    {
        ["HS256"] = ["HMACSHA256"], ["HS384"] = ["HMACSHA384"], ["HS512"] = ["HMACSHA512"],
        ["RS256"] = ["RSA"], ["RS384"] = ["RSA"], ["RS512"] = ["RSA"],
        ["PS256"] = ["RSA"], ["PS384"] = ["RSA"], ["PS512"] = ["RSA"], ["RSA1_5"] = ["RSA"],
        ["ES256"] = ["ECDsa"], ["ES256K"] = ["ECDsa"], ["ES384"] = ["ECDsa"], ["ES512"] = ["ECDsa"],
        ["A128KW"] = ["Aes"], ["A192KW"] = ["Aes"], ["A256KW"] = ["Aes"],
        ["A128GCM"] = ["AesGcm"], ["A192GCM"] = ["AesGcm"], ["A256GCM"] = ["AesGcm"],
        ["A128GCMKW"] = ["AesGcm"], ["A192GCMKW"] = ["AesGcm"], ["A256GCMKW"] = ["AesGcm"],
        ["A128CBC-HS256"] = ["Aes"], ["A192CBC-HS384"] = ["Aes"], ["A256CBC-HS512"] = ["Aes"],
        ["ECDH-ES"] = ["ECDiffieHellman"], ["ECDH-ES+A128KW"] = ["ECDiffieHellman", "Aes"],
        ["ECDH-ES+A192KW"] = ["ECDiffieHellman", "Aes"], ["ECDH-ES+A256KW"] = ["ECDiffieHellman", "Aes"]
    };

    private static readonly HashSet<string> Modes = Words(
        "ECB CBC CFB CFB1 CFB8 CFB64 CFB128 OFB OFB8 OFB64 OFB128 CTR CTS GCM CCM EAX OCB SIV XTS SIC GOFB "
        + "OPENPGPCFB WRAP NONE");

    private static readonly HashSet<string> Paddings = Words(
        "PKCS1 PKCS5 PKCS7 ISO10126 ISO10126D2 ISO10126-2 ISO7816-4 ISO9796-1 ISO9797-1 X923 X9.23 TBC ZEROBYTE "
        + "OAEP NONE NO");

    /// <summary>
    ///     What a joined name holds beside the algorithms read from it: modes, sizes, key exchanges and
    ///     the algorithms that have no classification.
    /// </summary>
    private static readonly HashSet<string> Qualifiers = Words(
        "EDE EDE2 EDE3 CBC3 CCM8 2 8 40 56 64 96 128 192 224 256 384 512 1024 2048 3072 4096 P256 P384 P521 "
        + "MAC WITH ANON PAD INV OAEP PSS PKCS1 V1_5 MGF1 ECCPWD "
        // The parameter sets of ML-KEM, ML-DSA and SLH-DSA.
        + "44 65 87 768 128S 128F 192S 192F 256S 256F SHAKE");

    /// <summary>
    ///     The algorithms without a classification, and the key exchanges and export marks: the
    ///     words that, with the classified algorithms, a name outside a TLS suite may start with.
    /// </summary>
    private static readonly HashSet<string> OtherFirstWords = Words(
        "HMAC CMAC GMAC NULL SHA2 SHA3 SHA224 MD4 RIPEMD160 SM3 SM4 ARIA ARIA128 ARIA192 ARIA256 CAMELLIA "
        + "CAMELLIA128 CAMELLIA192 CAMELLIA256 SEED IDEA CAST CAST5 BF CHACHA20 RC5 EXP EXPORT EXPORT1024 DHE DH "
        + "EDH ADH PSK SRP KRB5");

    /// <summary>Words that name an algorithm only as a part of a longer name.</summary>
    private static readonly Dictionary<string, string> JoinedOnly = Spellings(
        ("SHA1", "SHA"), ("DSA", "DSS"), ("ECDiffieHellman", "AECDH"), ("DES", "DES40"));

    private static readonly Dictionary<string, string> SignatureKeys = Spellings(
        ("RSA", "RSA id-rsassa-pkcs1-v1_5"), ("DSA", "DSA"), ("ECDsa", "ECDSA CVC-ECDSA PLAIN-ECDSA"));

    /// <summary>What a signature name may hold that has no classification.</summary>
    private static readonly HashSet<string> OtherSignatureParts = Words(
        "NONE PSS MD2 MD4 SHA224 SHA-224 SHA3-224 RIPEMD128 RIPEMD160 RIPEMD256 SM3 GOST3411 ECNR SM2");

    /// <summary>The algorithms <paramref name="value" /> names, none when it is not such a name.</summary>
    public static IReadOnlyList<CryptoNamePart> Read(string value)
    {
        if (value.Length > MaxListLength)
        {
            return [];
        }

        var parts = (value.Length > MaxNameLength ? null : Name(value)) ?? CryptoCipherList.Read(value);
        return parts is null ? [] : parts.DistinctBy(part => part.Word).ToList();
    }

    private static List<CryptoNamePart>? Name(string value)
    {
        // A name that is read only as written is taken first: SSH's "arcfour" is in lower case.
        if (CryptoFrameworkNames.Read(value) is { } written)
        {
            return written;
        }

        // "md5", "aes" or "des" alone is a key, a property or a file extension as often as an algorithm.
        if (IsBareWord(value) && Algorithms.ContainsKey(value) && !IsCanonicalSpelling(value))
        {
            return [];
        }

        if (value.StartsWith(CryptoFrameworkNames.DotNetNamespace, StringComparison.Ordinal))
        {
            var type = value[CryptoFrameworkNames.DotNetNamespace.Length..];
            var own = Algorithms.TryGetValue(type, out var word) && word == type ? word : null;
            return (own ?? CryptoFrameworkNames.Qualified(type)) is { } named ? [new(named, type)] : [];
        }

        // Joined comes last and also reads a digest written with a slash: RSA-SHA512/224.
        return Single(value) ?? FromJose(value) ?? PasswordBased(value) ?? Signature(value)
            ?? (value.Contains('/') ? Transformation(value.Split('/')) : null) ?? Joined(value);
    }

    /// <summary>A cipher or suite name of several words, as an item of a cipher list.</summary>
    internal static List<CryptoNamePart>? Suite(string name) => Joined(name);

    /// <summary>One word, or a digest and its size (<c>sha-256</c>): not a name joined from parts.</summary>
    private static bool IsBareWord(string value)
    {
        var at = value.AsSpan().IndexOfAny("-_/(");
        return at < 0 || !value.AsSpan(at).ContainsAnyExcept("-_/()0123456789");
    }

    private static bool IsCanonicalSpelling(string value) =>
        MixedCaseSpellings.Contains(value) || !value.Any(char.IsLower);

    private static List<CryptoNamePart>? Single(string value) =>
        Algorithms.TryGetValue(value, out var word) ? [new(word, value)] : null;

    private static List<CryptoNamePart>? FromJose(string value) =>
        Jose.TryGetValue(value, out var words) ? words.Select(word => new CryptoNamePart(word, value)).ToList() : null;

    /// <summary>A PKCS#5 or PKCS#12 scheme such as <c>PBEWithMD5AndDES</c>: a digest and a cipher.</summary>
    private static List<CryptoNamePart>? PasswordBased(string value)
    {
        const string prefix = "PBEWith";
        var and = value.IndexOf("And", StringComparison.OrdinalIgnoreCase);
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || and <= prefix.Length)
        {
            return null;
        }

        var digest = value[prefix.Length..and];
        var cipher = PasswordCipher(value[(and + 3)..]);
        var digestPart = digest.Equals("SHA", StringComparison.OrdinalIgnoreCase)
            ? [new("SHA1", digest)]
            : Single(digest);
        return digestPart is not null && Single(cipher) is { } cipherPart ? [.. digestPart, .. cipherPart] : null;
    }

    private static string PasswordCipher(string text)
    {
        foreach (var size in (string[])["40Bit", "128Bit", "192Bit", "256Bit", "2-Key", "3-Key", "3Key"])
        {
            if (text.StartsWith(size, StringComparison.OrdinalIgnoreCase))
            {
                text = text[size.Length..];
                break;
            }
        }

        var end = text.IndexOfAny(['-', '_']);
        return end < 0 ? text : text[..end];
    }

    /// <summary>A digest and a key: <c>SHA1withRSA</c>, <c>ecdsa-with-SHA256</c> or <c>SHA1/DSA</c>.</summary>
    private static List<CryptoNamePart>? Signature(string value)
    {
        var at = value.IndexOf("with", StringComparison.OrdinalIgnoreCase);
        var separator = at >= 0 ? 4 : 1;
        at = at >= 0 ? at : value.IndexOf('/');
        if (at <= 0 || at + separator >= value.Length)
        {
            return null;
        }

        var left = value[..at].TrimEnd('-');
        var right = WithoutSignatureSuffixes(value[(at + separator)..].TrimStart('-'));
        var leftIsKey = SignatureKeys.ContainsKey(left) || IsOtherKey(left);
        var rightIsKey = SignatureKeys.ContainsKey(right) || IsOtherKey(right);
        // Without "with", only BouncyCastle's digest/key order is a name: "RSA/SHA" is a path.
        // PSS is a padding, not the digest of a digest/key pair.
        var pssDigest = left.Equals("PSS", StringComparison.OrdinalIgnoreCase);
        if (leftIsKey == rightIsKey || separator == 1 && (!rightIsKey || pssDigest))
        {
            return null;
        }

        var first = SignaturePart(left, leftIsKey);
        var second = SignaturePart(right, rightIsKey);
        return first is null || second is null ? null : [.. first, .. second];
    }

    private static bool IsOtherKey(string word) =>
        word.Equals("ECNR", StringComparison.OrdinalIgnoreCase)
        || word.Equals("SM2", StringComparison.OrdinalIgnoreCase);

    /// <summary>One side of a signature name: what it names, empty for a word with no classification.</summary>
    private static List<CryptoNamePart>? SignaturePart(string word, bool isKey)
    {
        if (isKey && SignatureKeys.TryGetValue(word, out var key))
        {
            return [new(key, word)];
        }

        if (OtherSignatureParts.Contains(word))
        {
            return [];
        }

        return !isKey && Single(word) is { } digest && IsDigest(digest[0].Word) ? digest : null;
    }

    private static bool IsDigest(string word) =>
        word == "MD5" || word.StartsWith("SHA", StringComparison.Ordinal)
        || word.StartsWith("Shake", StringComparison.Ordinal);

    private static string WithoutSignatureSuffixes(string text)
    {
        foreach (var suffix in (string[])["/PSS", "/X9.31", "/ISO9796-2", "Encryption", "andMGF1", "SSA-PSS"])
        {
            if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[..^suffix.Length];
            }
        }

        return text;
    }

    /// <summary>A Java or BouncyCastle transformation: an algorithm, a mode and a padding.</summary>
    private static List<CryptoNamePart>? Transformation(string[] parts)
    {
        if (parts.Length is < 2 or > 3 || (Single(parts[0]) ?? Joined(parts[0])) is not { } algorithm)
        {
            return null;
        }

        // BouncyCastle leaves the mode empty before a padding: RSA//PKCS1Padding.
        var mode = parts[1];
        var isMode = Modes.Contains(mode) || mode.Length == 0 && parts.Length == 3;
        return isMode && (parts.Length < 3 || IsPadding(parts[2])) ? ForMode(algorithm, [mode]) : null;
    }

    private static bool IsPadding(string word)
    {
        if (Paddings.Contains(word) || word.Equals("Raw", StringComparison.OrdinalIgnoreCase)
            || word.Equals("WithCTS", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!word.EndsWith(PaddingSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var scheme = word[..^PaddingSuffix.Length];
        return Paddings.Contains(scheme)
            || scheme.StartsWith("OAEPWith", StringComparison.OrdinalIgnoreCase)
            && scheme.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');
    }

    /// <summary>
    ///     Words joined by hyphens, as OpenSSL and JOSE write them, by underscores in an all upper
    ///     case name (<c>AES_256_GCM</c>), or by underscores after <c>TLS_</c> or <c>SSL_</c>, as
    ///     IANA writes a suite. Outside a suite it starts with an algorithm, a key exchange or an
    ///     export mark; OpenSSL's <c>id-</c> before it is skipped.
    /// </summary>
    private static List<CryptoNamePart>? Joined(string value)
    {
        var isSuite = value.StartsWith("TLS_", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("SSL_", StringComparison.OrdinalIgnoreCase);
        var name = isSuite || value.StartsWith("id-", StringComparison.Ordinal)
            ? value[(value.IndexOfAny(['_', '-']) + 1)..]
            : value;
        var underscored = isSuite || name.Contains('_') && !name.Contains('-') && !name.Any(char.IsLower);
        var words = name.Split(underscored ? '_' : '-');
        if (words.Length < 2 && !isSuite)
        {
            return null;
        }

        var parts = new List<CryptoNamePart>();
        for (var index = 0; index < words.Length; index++)
        {
            var spelling = words[index];
            var first = index == 0;
            var word = Merged(words, ref index);
            if (Algorithms.TryGetValue(word, out var algorithm) || JoinedOnly.TryGetValue(word, out algorithm))
            {
                parts.Add(new(algorithm, spelling));
            }
            else if (first && !isSuite ? !OtherFirstWords.Contains(word) : !IsOtherWord(word))
            {
                return null;
            }
        }

        return parts.Count == 0 ? null : ForMode(parts, words);
    }

    private static bool IsOtherWord(string word) =>
        Modes.Contains(word) || Qualifiers.Contains(word) || OtherFirstWords.Contains(word);

    /// <summary>
    ///     The word at <paramref name="index" />, joined to the next ones that belong to it
    ///     (<c>SHA-256</c>, <c>DES-CBC3</c>, <c>CHACHA20-POLY1305</c>, <c>HMAC-SHA1</c>); the index is
    ///     left on the last one.
    /// </summary>
    private static string Merged(string[] words, ref int index)
    {
        var word = words[index];
        if (word.Equals("HMAC", StringComparison.OrdinalIgnoreCase) &&
            HmacOverNextDigest(words, ref index) is { } keyed)
        {
            return keyed;
        }

        while (index + 1 < words.Length)
        {
            var next = words[index + 1].ToUpperInvariant();
            var merged = (word.ToUpperInvariant(), next) switch
            {
                ("SHA", "1" or "2" or "3" or "224" or "256" or "384" or "512") => "SHA" + next,
                ("SHA2", "256" or "384" or "512") => "SHA" + next,
                ("SHA3", "256" or "384" or "512") => "SHA3_" + next,
                ("DES", "EDE" or "EDE2" or "EDE3" or "CBC3" or "3") => "TripleDES",
                ("CHACHA20", "POLY1305") => "ChaCha20Poly1305",
                ("ML", "KEM" or "DSA") => "ML-" + next,
                ("SLH", "DSA") => "SLH-DSA",
                _ => null
            };
            if (merged is null)
            {
                break;
            }

            word = merged;
            index++;
        }

        return word;
    }

    private static string? HmacOverNextDigest(string[] words, ref int index)
    {
        var last = index + 1;
        if (last == words.Length)
        {
            return null;
        }

        var digest = Merged(words, ref last);
        if (!Algorithms.TryGetValue(digest, out var word) && !JoinedOnly.TryGetValue(digest, out word)
            || !Algorithms.TryGetValue($"HMAC{word}", out var keyed))
        {
            return null;
        }

        index = last;
        return keyed;
    }

    /// <summary>AES in GCM or CCM mode is the authenticated cipher of that name.</summary>
    private static List<CryptoNamePart> ForMode(List<CryptoNamePart> parts, string[] words)
    {
        var mode = words.Contains("GCM", StringComparer.OrdinalIgnoreCase) ? "AesGcm"
            : words.Any(word => word.StartsWith("CCM", StringComparison.OrdinalIgnoreCase)) ? "AesCcm"
            : null;
        return mode is null
            ? parts
            : parts.Select(part => part.Word == "Aes" ? part with { Word = mode } : part).ToList();
    }

    private static HashSet<string> Words(string words) =>
        new(words.Split(' '), StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, string> Spellings(params (string Word, string Spellings)[] entries) =>
        entries.SelectMany(entry => entry.Spellings.Split(' ').Select(spelling => (spelling, entry.Word)))
            .ToDictionary(pair => pair.spelling, pair => pair.Word, StringComparer.OrdinalIgnoreCase);
}
