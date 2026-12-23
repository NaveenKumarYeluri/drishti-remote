using System.Security.Cryptography;
using System.Text;
using DrishtiRemote.Core.Platform;

namespace DrishtiRemote.Core.Protocol;

/// <summary>A snapshot of local clipboard content selected for sync: files, image, or text.</summary>
public sealed record ClipboardContent(string Signature, string? Text, byte[]? ImagePng, string[] Files);

/// <summary>
/// Limits and validation for clipboard sync beyond plain text. Images travel as PNG bytes
/// (max <see cref="MaxImageBytes"/>) and copied files are copied through the ordinary encrypted
/// file-transfer path only when the whole batch fits the clipboard limits.
/// </summary>
public static class ClipboardRules
{
    public const int MaxImageBytes = 12 * 1024 * 1024;
    public const int MaxFiles = 8;
    public const long MaxFileBytes = 16L * 1024 * 1024;
    public const long MaxFilesTotalBytes = 32L * 1024 * 1024;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>True when the bytes start with the standard 8-byte PNG signature.</summary>
    public static bool IsPng(ReadOnlySpan<byte> data) =>
        data.Length >= PngSignature.Length && data[..PngSignature.Length].SequenceEqual(PngSignature);

    /// <summary>Validates a clipboard image payload: PNG signature and size limit.</summary>
    public static bool IsValidImage(byte[]? png) =>
        png is { Length: > 0 } && png.Length <= MaxImageBytes && IsPng(png);

    /// <summary>
    /// Filters a copied clipboard file list down to existing regular files and enforces the
    /// clipboard batch limits (count, per-file, total). Returns false when nothing should be
    /// synced; <paramref name="error"/> is set only when a limit was exceeded.
    /// </summary>
    public static bool TryValidateFiles(IReadOnlyList<string>? paths, out string[] files, out string? error)
    {
        files = [];
        error = null;
        if (paths is null || paths.Count == 0)
        {
            return false;
        }

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string full;
            try
            {
                full = Path.GetFullPath(path);
                if (!File.Exists(full))
                {
                    continue;
                }
            }
            catch
            {
                continue;
            }

            if (seen.Add(full))
            {
                list.Add(full);
            }
        }

        if (list.Count == 0)
        {
            return false;
        }

        if (list.Count > MaxFiles)
        {
            error = $"Clipboard sync supports at most {MaxFiles} files at a time.";
            return false;
        }

        long total = 0;
        foreach (var file in list)
        {
            long size;
            try
            {
                size = new FileInfo(file).Length;
            }
            catch
            {
                error = "One of the copied files could not be read.";
                return false;
            }

            if (size > MaxFileBytes)
            {
                error = $"Clipboard sync skips files larger than {MaxFileBytes / (1024 * 1024)} MB.";
                return false;
            }

            total += size;
            if (total > MaxFilesTotalBytes)
            {
                error = $"Clipboard sync skips more than {MaxFilesTotalBytes / (1024 * 1024)} MB of files at a time.";
                return false;
            }
        }

        files = list.ToArray();
        return true;
    }

    public static string TextSignature(string text) => "t:" + Hash(Encoding.UTF8.GetBytes(text));

    public static string ImageSignature(byte[] png) => "i:" + Hash(png);

    public static string FilesSignature(IEnumerable<string> files) =>
        "f:" + Hash(Encoding.UTF8.GetBytes(string.Join('\0', files)));

    /// <summary>
    /// Reads the clipboard with a single selected content type (files, then image, then text) and
    /// a signature used for echo suppression. Returns null when the clipboard is empty, unreadable,
    /// or only holds content outside the sync limits.
    /// </summary>
    public static ClipboardContent? Read(IClipboardAccess clipboard)
    {
        ArgumentNullException.ThrowIfNull(clipboard);

        try
        {
            var files = clipboard.GetFiles();
            if (files is { Count: > 0 } && TryValidateFiles(files, out var valid, out _))
            {
                return new ClipboardContent(FilesSignature(valid), null, null, valid);
            }
        }
        catch
        {
            // Clipboard contention or unsupported file list; try the other formats.
        }

        try
        {
            var png = clipboard.GetImagePng();
            if (png is not null && IsValidImage(png))
            {
                return new ClipboardContent(ImageSignature(png), null, png, []);
            }
        }
        catch
        {
            // Ignore clipboard image read failures.
        }

        try
        {
            var text = clipboard.GetText();
            if (!string.IsNullOrEmpty(text))
            {
                return new ClipboardContent(TextSignature(text), text, null, []);
            }
        }
        catch
        {
            // Ignore clipboard text read failures.
        }

        return null;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
