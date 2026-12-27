using System.Security.Cryptography;
using System.Text;

namespace DrishtiRemote.Core.Security;

/// <summary>Generates and normalizes 8-character one-time codes (40 bits of entropy, unambiguous alphabet).</summary>
public static class OneTimeCode
{
    public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public const int Length = 8;

    public static string Generate()
    {
        var chars = new char[Length];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return Format(new string(chars));
    }

    /// <summary>Formats 8 normalized characters as XXXX-XXXX.</summary>
    public static string Format(string normalized)
    {
        if (normalized.Length != Length)
        {
            return normalized;
        }

        return string.Concat(normalized.AsSpan(0, 4), "-", normalized.AsSpan(4, 4));
    }

    /// <summary>Strips separators and uppercases so "abcd-efgh" and "ABCDEFGH" are equivalent.</summary>
    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(code.Length);
        foreach (var ch in code)
        {
            if (char.IsWhiteSpace(ch) || ch == '-')
            {
                continue;
            }

            builder.Append(char.ToUpperInvariant(ch));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Formats free-form input while the user types: keeps letters/digits, strips separators,
    /// uppercases, caps at eight characters, and inserts the XXXX-XXXX hyphen once the fifth
    /// character is present. Pasting an already formatted code ("abcd-2345") yields "ABCD-2345".
    /// </summary>
    public static string FormatInput(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Length);
        foreach (var ch in code)
        {
            if (char.IsWhiteSpace(ch) || ch == '-')
            {
                continue;
            }

            if (!char.IsAsciiLetterOrDigit(ch))
            {
                continue;
            }

            if (builder.Length >= Length)
            {
                break;
            }

            builder.Append(char.ToUpperInvariant(ch));
        }

        var normalized = builder.ToString();
        return normalized.Length <= 4
            ? normalized
            : string.Concat(normalized.AsSpan(0, 4), "-", normalized.AsSpan(4));
    }
}
