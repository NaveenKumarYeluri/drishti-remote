using System.Text;

namespace DrishtiRemote.Core.Protocol;

/// <summary>Limits and naming rules shared by file senders and receivers.</summary>
public static class FileTransferRules
{
    /// <summary>Payload bytes per chunk packet. Keeps each encrypted frame well below relay/transport limits.</summary>
    public const int ChunkSize = 64 * 1024;

    /// <summary>Maximum size of a single transferred file (2 GiB).</summary>
    public const long MaxFileSize = 2L * 1024 * 1024 * 1024;

    public const int MaxFileNameLength = 120;

    private static readonly char[] InvalidFileNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    /// <summary>Strips directories, invalid characters, trailing dots/spaces, and reserved device names from a peer-supplied file name.</summary>
    public static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        // Treat both slash styles as separators so a Windows path can never escape the receive folder.
        var normalized = name.Replace('\\', '/');
        var separator = normalized.LastIndexOf('/');
        if (separator >= 0)
        {
            normalized = normalized[(separator + 1)..];
        }

        normalized = normalized.Trim();
        if (normalized is "." or "..")
        {
            return string.Empty;
        }

        var builder = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            builder.Append(c < 32 || Array.IndexOf(InvalidFileNameChars, c) >= 0 ? '_' : c);
        }

        var sanitized = builder.ToString().Trim().TrimEnd(' ', '.');
        if (sanitized.Length == 0 || sanitized is "." or "..")
        {
            return string.Empty;
        }

        if (IsReservedDeviceName(sanitized))
        {
            sanitized = "_" + sanitized;
        }

        if (sanitized.Length > MaxFileNameLength)
        {
            var extension = Path.GetExtension(sanitized);
            if (extension.Length > 16)
            {
                extension = string.Empty;
            }

            var stem = Path.GetFileNameWithoutExtension(sanitized);
            var maxStem = Math.Max(1, MaxFileNameLength - extension.Length);
            sanitized = stem[..Math.Min(stem.Length, maxStem)] + extension;
        }

        return sanitized;
    }

    /// <summary>Creates a new, collision-free file under <paramref name="directory"/> for a received transfer.</summary>
    public static (FileStream Stream, string FileName, string Path) CreateUniqueReceiveFile(string directory, string fileName)
    {
        Directory.CreateDirectory(directory);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);

        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var candidateName = attempt == 0 ? fileName : $"{stem} ({attempt}){extension}";
            var candidatePath = Path.Combine(directory, candidateName);
            try
            {
                var stream = new FileStream(
                    candidatePath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    ChunkSize,
                    FileOptions.Asynchronous);
                return (stream, candidateName, candidatePath);
            }
            catch (IOException) when (File.Exists(candidatePath))
            {
                // Name collision: try the next suffix.
            }
        }

        throw new IOException("Could not allocate a unique file name.");
    }

    /// <summary>Default host folder for received files: %USERPROFILE%\Downloads\DrishtiRemote.</summary>
    public static string GetDefaultReceiveDirectory()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            return Path.Combine(profile, "Downloads", "DrishtiRemote");
        }

        var fallback = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(fallback))
        {
            fallback = Path.GetTempPath();
        }

        return Path.Combine(fallback, "DrishtiRemote", "Received");
    }

    private static bool IsReservedDeviceName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName).Trim();
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is >= '1' and <= '9')
        {
            return true;
        }

        return false;
    }
}

public sealed record FileTransferProgress(string FileName, long BytesTransferred, long TotalBytes)
{
    public double Percent => TotalBytes <= 0
        ? 100
        : Math.Clamp((double)BytesTransferred / TotalBytes * 100.0, 0, 100);
}

public sealed record FileTransferResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public string? SavedFileName { get; init; }

    public static FileTransferResult Ok(string? savedFileName = null) =>
        new() { Success = true, SavedFileName = savedFileName };

    public static FileTransferResult Fail(string errorMessage) =>
        new() { Success = false, ErrorMessage = errorMessage };
}
