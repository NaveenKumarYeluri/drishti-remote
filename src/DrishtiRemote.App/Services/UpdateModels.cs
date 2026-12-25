namespace DrishtiRemote.App.Services;

/// <summary>Constants for the in-app updater (public GitHub Releases, no credentials).</summary>
public static class UpdateConstants
{
    public const string Repository = "NaveenKumarYeluri/drishti-remote";
    public const string ReleasesApiUrl = "https://api.github.com/repos/" + Repository + "/releases?per_page=20";
    public const string WindowsAssetName = "DrishtiRemote-win-x64.zip";
    public const string ChecksumAssetName = WindowsAssetName + ".sha256";
    public const string ExecutableName = "DrishtiRemote.exe";
    public const long MaxUpdatePackageBytes = 512L * 1024 * 1024;
    public const long MaxExtractedBytes = 1024L * 1024 * 1024;
    public const int MaxReleaseNotesChars = 8000;
}

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed,
}

/// <summary>A newer GitHub release with a verified Windows package and checksum asset.</summary>
public sealed record UpdateRelease
{
    public required string Version { get; init; }
    public string TagName { get; init; } = string.Empty;
    public string ReleaseName { get; init; } = string.Empty;
    public string Notes { get; init; } = string.Empty;
    public string ReleaseUrl { get; init; } = string.Empty;
    public DateTimeOffset? PublishedAtUtc { get; init; }
    public bool IsPrerelease { get; init; }
    public long SizeBytes { get; init; }
    public required string DownloadUrl { get; init; }
    public required string ChecksumUrl { get; init; }
}

public sealed record UpdateCheckResult
{
    public UpdateCheckStatus Status { get; init; }
    public UpdateRelease? Release { get; init; }
    public string Message { get; init; } = string.Empty;

    public bool IsError => Status == UpdateCheckStatus.Failed;

    public static UpdateCheckResult UpToDate(string message) =>
        new() { Status = UpdateCheckStatus.UpToDate, Message = message };

    public static UpdateCheckResult UpdateAvailable(UpdateRelease release, string message) =>
        new() { Status = UpdateCheckStatus.UpdateAvailable, Release = release, Message = message };

    public static UpdateCheckResult Failed(string message) =>
        new() { Status = UpdateCheckStatus.Failed, Message = message };
}

public sealed record UpdateDownloadProgress
{
    public string FileName { get; init; } = string.Empty;
    public long BytesReceived { get; init; }
    public long TotalBytes { get; init; }
    public double Percent => TotalBytes > 0 ? Math.Clamp((double)BytesReceived / TotalBytes * 100.0, 0, 100) : 0;
}

public sealed record UpdateStageResult
{
    public bool Success { get; init; }
    public bool Canceled { get; init; }
    public string? ErrorMessage { get; init; }
    public string Version { get; init; } = string.Empty;
    public string ZipPath { get; init; } = string.Empty;
    public string PayloadDirectory { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;

    public static UpdateStageResult Ok(string version, string zipPath, string payloadDirectory, string sha256) =>
        new()
        {
            Success = true,
            Version = version,
            ZipPath = zipPath,
            PayloadDirectory = payloadDirectory,
            Sha256 = sha256,
        };

    public static UpdateStageResult Fail(string error) => new() { ErrorMessage = error };

    public static UpdateStageResult CanceledResult() => new() { Canceled = true };
}

public sealed record UpdateInstallResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }

    public static UpdateInstallResult Ok() => new() { Success = true };

    public static UpdateInstallResult Fail(string error) => new() { ErrorMessage = error };
}
