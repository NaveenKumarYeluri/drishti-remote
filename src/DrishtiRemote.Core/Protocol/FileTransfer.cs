using System.Security.Cryptography;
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
            var stemLength = Math.Min(stem.Length, maxStem);
            if (stemLength > 0 && char.IsHighSurrogate(stem[stemLength - 1]))
            {
                stemLength--;
            }

            var truncatedStem = stem[..stemLength].TrimEnd(' ', '.');
            if (truncatedStem.Length == 0)
            {
                truncatedStem = "_";
            }

            sanitized = truncatedStem + extension;
            if (IsReservedDeviceName(sanitized))
            {
                sanitized = "_" + sanitized;
            }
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

    /// <summary>Subfolder under the receive directory where interrupted transfers keep partial data.</summary>
    public const string PartialDirectoryName = ".drishti-partials";

    /// <summary>Unfinished partial files older than this are pruned when a new resume file is opened.</summary>
    public static readonly TimeSpan PartialRetention = TimeSpan.FromDays(14);

    /// <summary>Computes the content hash used to recognize the same file when resuming an interrupted transfer.</summary>
    public static async Task<string> ComputeResumeKeyAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            ChunkSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkSize];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>Verifies a completed file's SHA-256 content hash matches the expected resume key in constant time.</summary>
    public static async Task<bool> VerifyResumeKeyAsync(string path, string expectedResumeKey, CancellationToken cancellationToken = default)
    {
        if (!TryValidateResumeKey(expectedResumeKey, out var normalized))
        {
            return false;
        }

        var actual = await ComputeResumeKeyAsync(path, cancellationToken).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actual),
            Encoding.ASCII.GetBytes(normalized));
    }

    /// <summary>Validates a peer-supplied resume key (64 lowercase/uppercase hex characters) and normalizes it.</summary>
    public static bool TryValidateResumeKey(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length != 64)
        {
            return false;
        }

        Span<char> lower = stackalloc char[64];
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c is >= '0' and <= '9')
            {
                lower[i] = c;
            }
            else if (c is >= 'a' and <= 'f')
            {
                lower[i] = c;
            }
            else if (c is >= 'A' and <= 'F')
            {
                lower[i] = (char)(c + 32);
            }
            else
            {
                return false;
            }
        }

        normalized = new string(lower);
        return true;
    }

    /// <summary>Path of the staged partial file for a validated resume key.</summary>
    public static string GetPartialPath(string receiveDirectory, string resumeKey)
    {
        if (!TryValidateResumeKey(resumeKey, out var normalized))
        {
            throw new ArgumentException("The resume key is not valid.", nameof(resumeKey));
        }

        return Path.Combine(receiveDirectory, PartialDirectoryName, normalized + ".part");
    }

    /// <summary>Returns how many bytes of an existing staged partial are reusable for this file, or 0.</summary>
    public static long InspectResumableOffset(string receiveDirectory, string resumeKey, long expectedSize)
    {
        try
        {
            var partialPath = GetPartialPath(receiveDirectory, resumeKey);
            var info = new FileInfo(partialPath);
            if (!info.Exists || info.Length <= 0 || info.Length > expectedSize)
            {
                return 0;
            }

            return info.Length;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Opens (or creates) the staged partial for <paramref name="resumeKey"/> and positions it at the
    /// end so incoming chunks append. Returns the reusable offset. Invalid oversized partials are discarded.
    /// </summary>
    public static (FileStream Stream, long ResumeOffset) OpenResumablePartial(string receiveDirectory, string resumeKey, long expectedSize)
    {
        var partialPath = GetPartialPath(receiveDirectory, resumeKey);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        PruneStalePartials(receiveDirectory, DateTimeOffset.UtcNow);

        try
        {
            if (File.Exists(partialPath))
            {
                var length = new FileInfo(partialPath).Length;
                if (length > expectedSize)
                {
                    File.Delete(partialPath);
                }
            }

            var stream = new FileStream(
                partialPath,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.None,
                ChunkSize,
                FileOptions.Asynchronous);
            var offset = stream.Length;
            if (offset > expectedSize)
            {
                stream.SetLength(0);
                offset = 0;
            }

            stream.Seek(offset, SeekOrigin.Begin);
            return (stream, offset);
        }
        catch
        {
            throw;
        }
    }

    /// <summary>Moves a completed staged partial into the receive folder under a sanitized, unique name.</summary>
    public static (string FileName, string Path) FinalizeResumablePartial(string receiveDirectory, string resumeKey, string fileName)
    {
        var partialPath = GetPartialPath(receiveDirectory, resumeKey);
        if (!File.Exists(partialPath))
        {
            throw new FileNotFoundException("The partial transfer file is missing.", partialPath);
        }

        Directory.CreateDirectory(receiveDirectory);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);

        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var candidateName = attempt == 0 ? fileName : $"{stem} ({attempt}){extension}";
            var candidatePath = Path.Combine(receiveDirectory, candidateName);
            if (File.Exists(candidatePath) || Directory.Exists(candidatePath))
            {
                continue;
            }

            try
            {
                File.Move(partialPath, candidatePath, overwrite: false);
                return (candidateName, candidatePath);
            }
            catch (IOException) when (File.Exists(candidatePath) || Directory.Exists(candidatePath))
            {
                // Another file claimed the name; try the next suffix.
            }
        }

        throw new IOException("Could not allocate a unique file name.");
    }

    /// <summary>Deletes a staged partial (used for protocol errors or explicit discard).</summary>
    public static void DiscardResumablePartial(string receiveDirectory, string resumeKey)
    {
        try
        {
            var partialPath = GetPartialPath(receiveDirectory, resumeKey);
            if (File.Exists(partialPath))
            {
                File.Delete(partialPath);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    /// <summary>Deletes staged partial files older than <see cref="PartialRetention"/>; returns how many were removed.</summary>
    public static int PruneStalePartials(string receiveDirectory, DateTimeOffset nowUtc)
    {
        var removed = 0;
        try
        {
            var directory = Path.Combine(receiveDirectory, PartialDirectoryName);
            if (!Directory.Exists(directory))
            {
                return 0;
            }

            var cutoff = nowUtc - PartialRetention;
            foreach (var file in Directory.EnumerateFiles(directory, "*.part"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff.UtcDateTime)
                    {
                        File.Delete(file);
                        removed++;
                    }
                }
                catch
                {
                    // Ignore individual files that are in use or disappear concurrently.
                }
            }
        }
        catch
        {
            // Best effort cleanup.
        }

        return removed;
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
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is >= '0' and <= '9')
        {
            return true;
        }

        return false;
    }
}

public sealed record FileTransferProgress(string FileName, long BytesTransferred, long TotalBytes)
{
    /// <summary>True when the transfer continued from previously staged bytes instead of starting at 0.</summary>
    public bool Resumed { get; init; }

    /// <summary>True while an outgoing file send is paused by the user.</summary>
    public bool Paused { get; init; }

    public double Percent => TotalBytes <= 0
        ? 100
        : Math.Clamp((double)BytesTransferred / TotalBytes * 100.0, 0, 100);
}

public sealed record FileTransferResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public string? SavedFileName { get; init; }

    /// <summary>True when the transfer resumed from an interrupted partial instead of starting fresh.</summary>
    public bool Resumed { get; init; }

    public static FileTransferResult Ok(string? savedFileName = null, bool resumed = false) =>
        new() { Success = true, SavedFileName = savedFileName, Resumed = resumed };

    public static FileTransferResult Fail(string errorMessage) =>
        new() { Success = false, ErrorMessage = errorMessage };
}
