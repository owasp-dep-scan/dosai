namespace Depscan.Crypto;

/// <summary>
///     Reads an OpenSSL cipher list such as <c>HIGH:!aNULL:RC4-MD5</c>: the algorithms of the
///     items it keeps. An item after <c>!</c> or <c>-</c> is left out, and takes with it the
///     items before it that it matches; after <c>!</c> the later ones too.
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

    private sealed record Item(List<CryptoNamePart> Parts, HashSet<string>? Excludes);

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
        var banned = new List<HashSet<string>>();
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

    private static void Apply(Item item, char prefix, List<Item> kept, List<HashSet<string>> banned)
    {
        if (prefix is '!' or '-')
        {
            if (item.Excludes is { } excluded)
            {
                kept.RemoveAll(earlier => Matches(earlier, excluded));
                if (prefix == '!')
                {
                    banned.Add(excluded);
                }
            }
        }
        else if (!banned.Any(excluded => Matches(item, excluded)))
        {
            kept.Add(item);
        }
    }

    private static bool Matches(Item item, HashSet<string> excluded) =>
        excluded.All(word => item.Parts.Any(part =>
            part.Word == word || word == "Aes" && part.Word is "AesGcm" or "AesCcm"));

    private static bool ReadItem(string text, int start, out Item item, ref bool marked)
    {
        item = new Item([], null);
        if (text is "@STRENGTH" || text.StartsWith("@SECLEVEL=", StringComparison.Ordinal))
        {
            marked = true;
            return true;
        }

        var prefix = text[0] is '!' or '-' or '+' ? 1 : 0;
        marked |= text[0] == '!';
        var parts = new List<CryptoNamePart>();
        HashSet<string>? excludes = [];
        var offset = start + prefix;
        foreach (var name in text[prefix..].Split('+'))
        {
            if (Ciphers.TryGetValue(name, out var cipher))
            {
                parts.Add(new(cipher, name, offset));
                excludes?.Add(cipher);
            }
            else if (CryptoTransformationName.Suite(name) is { } suite)
            {
                marked = true;
                parts.AddRange(suite.Select(part => part with { Start = offset }));
                suite.ForEach(part => excludes?.Add(part.Word));
            }
            else if (Keys.TryGetValue(name, out var key))
            {
                parts.Add(new(key, name, offset));
                excludes = null;
            }
            else if (Others.Contains(name))
            {
                excludes = null;
            }
            else
            {
                return false;
            }

            offset += name.Length + 1;
        }

        item = new Item(parts, excludes is { Count: > 0 } ? excludes : null);
        return true;
    }
}
