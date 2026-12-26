namespace Depscan.Crypto;

/// <summary>
///     Reads a string that names an algorithm with its key size, mode or padding, as
///     BouncyCastle (<c>DES/ECB/PKCS7Padding</c>) and OpenSSL (<c>DES-EDE3-CBC</c>) write it.
///     Every part must be a word of that vocabulary, which is what tells such a name from a
///     path (<c>DES/index.html</c>) or a sentence.
/// </summary>
internal static class CryptoTransformationName
{
    private static readonly HashSet<string> Modes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ECB", "CBC", "CFB", "CFB1", "CFB8", "CFB64", "CFB128", "OFB", "OFB8", "OFB64", "OFB128", "CTR", "CTS", "GCM", "CCM",
        "EAX", "OCB", "SIV", "XTS", "SIC", "GOFB", "OPENPGPCFB", "WRAP", "NONE"
    };

    /// <summary>What OpenSSL writes between a cipher and its mode: the keying of triple DES, or the key size.</summary>
    private static readonly HashSet<string> Variants = new(StringComparer.Ordinal)
    {
        "EDE", "EDE2", "EDE3", "40", "56", "64", "128", "192", "256"
    };

    private static readonly HashSet<string> Paddings = new(StringComparer.OrdinalIgnoreCase)
    {
        "PKCS1", "PKCS5", "PKCS7", "ISO10126", "ISO10126-2", "ISO7816-4", "ISO9797-1", "X923", "X9.23", "TBC", "ZEROBYTE", "OAEP", "NONE"
    };

    private const string PaddingSuffix = "Padding";

    /// <summary>Whether the whole of <paramref name="value" /> names an algorithm and holds <paramref name="name" />.</summary>
    public static bool Names(string value, string name, IReadOnlySet<string> algorithms)
    {
        var parts = value.Split('/');
        return parts.Length <= 3
            && NamesAlgorithm(parts[0].Split('-'), name, algorithms)
            && (parts.Length < 2 || Modes.Contains(parts[1]))
            && (parts.Length < 3 || IsPadding(parts[2]));
    }

    /// <summary>Algorithm names joined by hyphens (<c>HMAC-SHA1</c>), or one cipher with its variant and mode.</summary>
    private static bool NamesAlgorithm(string[] words, string name, IReadOnlySet<string> algorithms)
    {
        if (!words.Contains(name, StringComparer.Ordinal))
        {
            return false;
        }

        if (words.All(word => word == "HMAC" || algorithms.Contains(word)))
        {
            return true;
        }

        var rest = words.AsSpan(1);
        if (rest.Length > 0 && Variants.Contains(rest[0]))
        {
            rest = rest[1..];
        }

        return words[0] == name && (rest.IsEmpty || rest.Length == 1 && Modes.Contains(rest[0]));
    }

    private static bool IsPadding(string word) =>
        Paddings.Contains(word)
        || word.EndsWith(PaddingSuffix, StringComparison.OrdinalIgnoreCase)
        && word.AsSpan(0, word.Length - PaddingSuffix.Length) is var scheme
        && (scheme.Equals("No", StringComparison.OrdinalIgnoreCase)
            || Paddings.Contains(scheme.ToString())
            || scheme.StartsWith("OAEPWith", StringComparison.OrdinalIgnoreCase) && !scheme.ContainsAnyExcept(OaepCharacters));

    private static readonly System.Buffers.SearchValues<char> OaepCharacters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");
}
