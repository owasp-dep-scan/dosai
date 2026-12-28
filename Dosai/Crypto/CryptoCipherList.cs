namespace Depscan.Crypto;

/// <summary>
///     Reads an OpenSSL cipher list such as <c>HIGH:!aNULL:RC4-MD5</c>: the algorithms of the
///     items it keeps. An item after <c>!</c> or <c>-</c> is left out, and takes with it the
///     items before it that it matches; after <c>!</c> the later ones too. An item after <c>+</c>
///     moves suites that the list already holds, so it adds none.
/// </summary>
internal static class CryptoCipherList
{
    private static readonly char[] Separators = [':', ',', ' '];

    /// <summary>OpenSSL's cipher and digest keywords and the word each names.</summary>
    private static readonly Dictionary<string, string> Ciphers = new(StringComparer.Ordinal)
    {
        ["AES"] = "Aes", ["AES128"] = "Aes", ["AES256"] = "Aes", ["AESGCM"] = "AesGcm", ["AESCCM"] = "AesCcm",
        ["AESCCM8"] = "AesCcm", ["CHACHA20"] = "ChaCha20Poly1305", ["3DES"] = "TripleDES", ["DES"] = "DES",
        ["RC2"] = "RC2", ["RC4"] = "RC4", ["MD5"] = "MD5", ["SHA"] = "SHA1", ["SHA1"] = "SHA1",
        ["SHA256"] = "SHA256", ["SHA384"] = "SHA384"
    };

    /// <summary>The keywords of key exchange and authentication, which no cipher exclusion matches.</summary>
    private static readonly Dictionary<string, string> Keys = new(StringComparer.Ordinal)
    {
        ["RSA"] = "RSA", ["kRSA"] = "RSA", ["aRSA"] = "RSA", ["DSS"] = "DSA", ["aDSS"] = "DSA", ["ECDSA"] = "ECDsa",
        ["aECDSA"] = "ECDsa", ["ECDH"] = "ECDiffieHellman", ["ECDHE"] = "ECDiffieHellman",
        ["EECDH"] = "ECDiffieHellman", ["kECDHE"] = "ECDiffieHellman", ["kEECDH"] = "ECDiffieHellman",
        ["AECDH"] = "ECDiffieHellman"
    };

    /// <summary>The keywords that name no algorithm with a classification.</summary>
    private static readonly HashSet<string> Others = new(
        ("DEFAULT COMPLEMENTOFDEFAULT ALL COMPLEMENTOFALL HIGH MEDIUM LOW EXP EXPORT NULL eNULL aNULL DH DHE EDH "
         + "ADH kDHE kEDH aDH PSK kPSK aPSK kECDHEPSK kDHEPSK kRSAPSK SRP kSRP aSRP TLSv1 TLSv1.0 TLSv1.2 SSLv3 "
         + "SUITEB128 SUITEB128ONLY SUITEB192 CBC CAMELLIA CAMELLIA128 CAMELLIA256 ARIA ARIA128 ARIA256 ARIAGCM "
         + "SEED IDEA").Split(' '), StringComparer.Ordinal);

    private sealed record Item(string Name, List<CryptoNamePart> Parts, HashSet<string> CipherAndMacKeywords)
    {
        public bool IsOneSuite { get; set; }

        public bool HasOtherKeyword { get; set; }

        public bool Excludes(Item kept) =>
            IsOneSuite ? string.Equals(kept.Name, Name, StringComparison.OrdinalIgnoreCase)
                : !HasOtherKeyword && CipherAndMacKeywords.Count > 0 &&
                  CipherAndMacKeywords.IsSubsetOf(kept.CipherAndMacKeywords);
    }

    /// <summary>
    ///     The algorithms of the list, null when the value is no list. A list whose separators are
    ///     spaces or commas needs a suite name, a <c>!</c> or an <c>@</c> item, as words with
    ///     spaces between them are also a sentence.
    /// </summary>
    public static List<CryptoNamePart>? Read(string value)
    {
        if (value.Length == 0 || Separators.Contains(value[0]) || Separators.Contains(value[^1]))
        {
            return null;
        }

        var texts = value.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var marked = value.Contains(':');
        var kept = new List<Item>();
        var banned = new List<Item>();
        var start = 0;
        foreach (var text in texts)
        {
            start = value.IndexOf(text, start, StringComparison.Ordinal);
            if (!ReadItem(text, start, out var item, ref marked))
            {
                return null;
            }

            Apply(item, text[0], kept, banned);
            start += text.Length;
        }

        var single = texts.Length == 1 && !texts[0].Contains('+');
        return marked && !single ? kept.SelectMany(item => item.Parts).ToList() : null;
    }

    private static void Apply(Item item, char prefix, List<Item> kept, List<Item> banned)
    {
        if (prefix is '!' or '-')
        {
            kept.RemoveAll(item.Excludes);
            if (prefix == '!')
            {
                banned.Add(item);
            }
        }
        else if (prefix != '+' && !banned.Any(excluded => excluded.Excludes(item)))
        {
            kept.Add(item);
        }
    }

    private static bool ReadItem(string text, int start, out Item item, ref bool marked)
    {
        item = new Item(text, [], []);
        if (text is "@STRENGTH" || text.StartsWith("@SECLEVEL=", StringComparison.Ordinal))
        {
            marked = true;
            return true;
        }

        var prefix = text[0] is '!' or '-' or '+' ? 1 : 0;
        marked |= text[0] == '!';
        item = item with { Name = text[prefix..] };
        var offset = start + prefix;
        foreach (var name in text[prefix..].Split('+'))
        {
            if (Ciphers.TryGetValue(name, out var cipher))
            {
                item.Parts.Add(new(cipher, name, offset));
                item.CipherAndMacKeywords.UnionWith(WithWiderKeywords(name));
            }
            else if (CryptoTransformationName.Suite(name) is { } suite)
            {
                marked = true;
                item.IsOneSuite = true;
                item.Parts.AddRange(suite.Select(part => part with { Start = offset }));
                item.CipherAndMacKeywords.UnionWith(KeywordsOfSuite(name, suite));
            }
            else if (Keys.TryGetValue(name, out var key))
            {
                item.Parts.Add(new(key, name, offset));
                item.HasOtherKeyword = true;
            }
            else if (Others.Contains(name))
            {
                item.HasOtherKeyword = true;
            }
            else
            {
                return false;
            }

            offset += name.Length + 1;
        }

        return true;
    }

    private static string[] WithWiderKeywords(string keyword) => keyword switch
    {
        "SHA" => ["SHA1"],
        "AES128" or "AES256" or "AESGCM" or "AESCCM" => [keyword, "AES"],
        "AESCCM8" => [keyword, "AESCCM", "AES"],
        _ => [keyword]
    };

    private static IEnumerable<string> KeywordsOfSuite(string name, List<CryptoNamePart> parts)
    {
        // The digest in such a suite's name is that of the handshake. OpenSSL finds the suite by no MAC.
        var isAuthenticated = parts.Any(part => part.Word is "AesGcm" or "AesCcm" or "ChaCha20Poly1305");
        return parts.SelectMany(part => part.Word switch
        {
            "Aes" => KeySizeOfAes(name),
            "AesGcm" => [.. KeySizeOfAes(name), .. WithWiderKeywords("AESGCM")],
            "AesCcm" => [.. KeySizeOfAes(name), .. WithWiderKeywords(HasShortTag(name) ? "AESCCM8" : "AESCCM")],
            "ChaCha20Poly1305" => ["CHACHA20"],
            "TripleDES" => ["3DES"],
            "DES" or "RC2" or "RC4" => [part.Word],
            "MD5" or "SHA1" or "SHA256" or "SHA384" when !isAuthenticated => [part.Word],
            _ => (string[])[]
        });
    }

    private static string[] KeySizeOfAes(string name)
    {
        var plain = name.Replace("_", string.Empty).Replace("-", string.Empty);
        return plain.Contains("AES128", StringComparison.OrdinalIgnoreCase) ? WithWiderKeywords("AES128")
            : plain.Contains("AES256", StringComparison.OrdinalIgnoreCase) ? WithWiderKeywords("AES256")
            : ["AES"];
    }

    private static bool HasShortTag(string name) =>
        name.EndsWith("CCM8", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("CCM_8", StringComparison.OrdinalIgnoreCase);
}
