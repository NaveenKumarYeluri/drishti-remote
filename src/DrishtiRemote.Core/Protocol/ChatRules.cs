using System.Text;

namespace DrishtiRemote.Core.Protocol;

/// <summary>Validation and normalization rules shared by both chat peers.</summary>
public static class ChatRules
{
    /// <summary>Maximum characters accepted in one chat message.</summary>
    public const int MaxMessageChars = 2000;

    /// <summary>Maximum retained transcript entries per host session.</summary>
    public const int MaxHistoryEntries = 200;

    /// <summary>
    /// Normalizes line endings, strips control characters other than tab/newline, trims outer
    /// whitespace, and enforces <see cref="MaxMessageChars"/>.
    /// </summary>
    public static bool TryNormalize(string? raw, out string message, out string? error)
    {
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Enter a message to send.";
            return false;
        }

        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var builder = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (ch == '\n' || ch == '\t' || !char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        var cleaned = builder.ToString().Trim();
        if (cleaned.Length == 0)
        {
            error = "Enter a message to send.";
            return false;
        }

        if (cleaned.Length > MaxMessageChars)
        {
            error = $"Chat messages are limited to {MaxMessageChars} characters.";
            return false;
        }

        message = cleaned;
        error = null;
        return true;
    }
}
