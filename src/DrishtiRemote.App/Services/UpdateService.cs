using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DrishtiRemote.App.Services;

/// <summary>Abstraction for in-app update checks, verified staging, and installer launch.</summary>
public interface IUpdateService
{
    /// <summary>Version of the currently running application, e.g. "0.1.0-preview.2".</summary>
    string CurrentVersion { get; }

    /// <summary>Root folder used for downloaded/staged update packages.</summary>
    string UpdatesDirectory { get; }

    Task<UpdateCheckResult> CheckForUpdatesAsync(bool includePrereleases, CancellationToken cancellationToken = default);

    Task<UpdateStageResult> DownloadAndStageAsync(
        UpdateRelease release,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken = default);

    UpdateInstallResult LaunchInstaller(UpdateRelease release, UpdateStageResult staged);

    /// <summary>Best-effort removal of update packages that are not newer than the running version.</summary>
    void CleanupOldUpdates();
}

/// <summary>Inert updater used by unit tests or builds without updater wiring.</summary>
public sealed class UnavailableUpdateService : IUpdateService
{
    public UnavailableUpdateService(string currentVersion)
    {
        CurrentVersion = string.IsNullOrWhiteSpace(currentVersion) ? "0.1.0" : currentVersion.Trim();
    }

    public string CurrentVersion { get; }

    public string UpdatesDirectory => string.Empty;

    public Task<UpdateCheckResult> CheckForUpdatesAsync(bool includePrereleases, CancellationToken cancellationToken = default) =>
        Task.FromResult(UpdateCheckResult.Failed("In-app updates are not available in this build."));

    public Task<UpdateStageResult> DownloadAndStageAsync(
        UpdateRelease release,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(UpdateStageResult.Fail("In-app updates are not available in this build."));

    public UpdateInstallResult LaunchInstaller(UpdateRelease release, UpdateStageResult staged) =>
        UpdateInstallResult.Fail("In-app updates are not available in this build.");

    public void CleanupOldUpdates()
    {
    }
}

/// <summary>
/// Checks GitHub Releases for a newer Windows package, verifies its SHA-256 checksum,
/// extracts it to a staging folder, and launches a detached PowerShell helper that waits
/// for this process to exit, copies the staged payload over the app folder, and restarts it.
/// </summary>
public sealed class GitHubUpdateService : IUpdateService
{
    private const int MaxZipEntries = 50_000;
    private const int MaxChecksumChars = 512;
    private const int MaxReleasesApiBytes = 16 * 1024 * 1024;

    private const string ApplyUpdateScript = """
        param(
            [Parameter(Mandatory = $true)][int]$ProcessId,
            [Parameter(Mandatory = $true)][string]$Source,
            [Parameter(Mandatory = $true)][string]$Destination,
            [Parameter(Mandatory = $true)][string]$LogPath
        )

        function Write-Log([string]$Message) {
            try {
                $directory = Split-Path -Parent $LogPath
                if ($directory -and -not (Test-Path -LiteralPath $directory)) {
                    New-Item -ItemType Directory -Force -Path $directory | Out-Null
                }
                Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format o), $Message)
            } catch {
            }
        }

        Write-Log ("Waiting for process {0} to exit before installing the update." -f $ProcessId)
        try {
            $process = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
            if ($process) {
                $process.WaitForExit(30000) | Out-Null
            }
        } catch {
        }

        for ($attempt = 0; $attempt -lt 20; $attempt++) {
            if (-not (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) { break }
            Start-Sleep -Milliseconds 250
        }

        Start-Sleep -Milliseconds 500
        $copied = $false
        for ($attempt = 0; $attempt -lt 10; $attempt++) {
            & robocopy $Source $Destination /E /IS /IT /R:3 /W:1 /NFL /NDL /NP /NJH /NJS | Out-Null
            if ($LASTEXITCODE -lt 8) {
                $copied = $true
                break
            }
            Start-Sleep -Seconds 1
        }

        Write-Log ("Update copy completed: {0}" -f $copied)
        $executable = Join-Path $Destination 'DrishtiRemote.exe'
        if (Test-Path -LiteralPath $executable) {
            Start-Process -FilePath $executable -WorkingDirectory $Destination
        }
        """;

    private readonly HttpClient _http;
    private readonly Func<ProcessStartInfo, Process?> _processStarter;
    private readonly string _updatesRoot;
    private readonly string _appBaseDirectory;

    public GitHubUpdateService(
        string currentVersion,
        string? updatesDirectory = null,
        string? appBaseDirectory = null,
        HttpMessageHandler? httpMessageHandler = null,
        Func<ProcessStartInfo, Process?>? processStarter = null)
    {
        CurrentVersion = string.IsNullOrWhiteSpace(currentVersion) ? "0.1.0" : currentVersion.Trim();
        _updatesRoot = Path.GetFullPath(updatesDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DrishtiRemote",
            "updates"));
        _appBaseDirectory = appBaseDirectory ?? AppContext.BaseDirectory;
        _processStarter = processStarter ?? (static info => Process.Start(info));
        _http = new HttpClient(httpMessageHandler ?? new SocketsHttpHandler(), disposeHandler: httpMessageHandler is null)
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"DrishtiRemote-Windows/{CurrentVersion}");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    public string CurrentVersion { get; }

    public string UpdatesDirectory => _updatesRoot;

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool includePrereleases, CancellationToken cancellationToken = default)
    {
        if (!UpdateVersion.TryParse(CurrentVersion, out var current))
        {
            current = UpdateVersion.TryParse("0.0.0", out var zero) ? zero : throw new InvalidOperationException("Zero version failed to parse.");
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
            using var request = new HttpRequestMessage(HttpMethod.Get, UpdateConstants.ReleasesApiUrl);
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                if (statusCode is 403 or 429 && IsRateLimited(response))
                {
                    return UpdateCheckResult.Failed("GitHub is rate-limiting update checks. Try again later.");
                }

                if (statusCode is 403 or 429)
                {
                    return UpdateCheckResult.Failed("GitHub refused the update check. Try again later.");
                }

                return UpdateCheckResult.Failed($"GitHub returned HTTP {statusCode} while checking for updates.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var bounded = new MemoryStream();
            var jsonBuffer = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(jsonBuffer, timeoutCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (bounded.Length + read > MaxReleasesApiBytes)
                {
                    return UpdateCheckResult.Failed("GitHub returned an unexpectedly large update response.");
                }

                bounded.Write(jsonBuffer, 0, read);
            }

            bounded.Position = 0;
            using var document = await JsonDocument
                .ParseAsync(bounded, cancellationToken: timeoutCts.Token)
                .ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return UpdateCheckResult.Failed("GitHub returned an unexpected update response.");
            }

            UpdateRelease? best = null;
            UpdateVersion? bestVersion = null;
            var sawNewerRelease = false;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (GetBool(item, "draft"))
                {
                    continue;
                }

                var prerelease = GetBool(item, "prerelease");
                if (prerelease && !includePrereleases)
                {
                    continue;
                }

                var tag = GetString(item, "tag_name");
                if (!UpdateVersion.TryParse(tag, out var version) || version.CompareTo(current) <= 0)
                {
                    continue;
                }

                sawNewerRelease = true;
                var assets = ReadAssets(item);
                if (assets is null)
                {
                    continue;
                }

                var zipAsset = assets.FirstOrDefault(a =>
                    string.Equals(a.Name, UpdateConstants.WindowsAssetName, StringComparison.OrdinalIgnoreCase));
                var checksumAsset = assets.FirstOrDefault(a =>
                    string.Equals(a.Name, UpdateConstants.ChecksumAssetName, StringComparison.OrdinalIgnoreCase));
                if (zipAsset is null || checksumAsset is null)
                {
                    continue;
                }

                if (zipAsset.Size <= 0 || zipAsset.Size > UpdateConstants.MaxUpdatePackageBytes)
                {
                    continue;
                }

                if (!IsAllowedAssetUrl(zipAsset.Url) || !IsAllowedAssetUrl(checksumAsset.Url))
                {
                    continue;
                }

                if (bestVersion is not null && version.CompareTo(bestVersion) <= 0)
                {
                    continue;
                }

                var notes = GetString(item, "body") ?? string.Empty;
                if (notes.Length > UpdateConstants.MaxReleaseNotesChars)
                {
                    notes = notes[..UpdateConstants.MaxReleaseNotesChars].TrimEnd() + "\u2026";
                }

                DateTimeOffset? publishedAt = null;
                if (DateTimeOffset.TryParse(
                        GetString(item, "published_at"),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var published))
                {
                    publishedAt = published;
                }

                best = new UpdateRelease
                {
                    Version = version.Normalized,
                    TagName = (tag ?? version.Normalized).Trim(),
                    ReleaseName = (GetString(item, "name") ?? string.Empty).Trim(),
                    Notes = notes.Trim(),
                    ReleaseUrl = (GetString(item, "html_url") ?? string.Empty).Trim(),
                    PublishedAtUtc = publishedAt,
                    IsPrerelease = prerelease,
                    SizeBytes = zipAsset.Size,
                    DownloadUrl = zipAsset.Url,
                    ChecksumUrl = checksumAsset.Url,
                };
                bestVersion = version;
            }

            if (best is null)
            {
                return UpdateCheckResult.UpToDate(sawNewerRelease
                    ? "No verified Windows update package is available yet."
                    : $"Drishti Remote {CurrentVersion} is up to date.");
            }

            return UpdateCheckResult.UpdateAvailable(best, $"Version {best.Version} is available.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return UpdateCheckResult.Failed("The update check timed out. Try again later.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (JsonException)
        {
            return UpdateCheckResult.Failed("GitHub returned an unexpected update response.");
        }
        catch (HttpRequestException)
        {
            return UpdateCheckResult.Failed("Could not reach GitHub to check for updates. Check your internet connection.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or FormatException)
        {
            return UpdateCheckResult.Failed("Could not check for updates right now.");
        }
    }

    public async Task<UpdateStageResult> DownloadAndStageAsync(
        UpdateRelease release,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!UpdateVersion.TryParse(release.Version, out var version))
        {
            return UpdateStageResult.Fail("The update version is not valid.");
        }

        if (!IsAllowedAssetUrl(release.DownloadUrl) || !IsAllowedAssetUrl(release.ChecksumUrl))
        {
            return UpdateStageResult.Fail("The update download address is not valid.");
        }

        var versionDirectory = Path.Combine(_updatesRoot, version.Normalized);
        var zipPath = Path.Combine(versionDirectory, UpdateConstants.WindowsAssetName);
        var payloadDirectory = Path.Combine(versionDirectory, "payload");
        var markerPath = Path.Combine(versionDirectory, "ready.txt");
        var partPath = zipPath + ".part";

        try
        {
            if (File.Exists(markerPath) &&
                Directory.Exists(payloadDirectory) &&
                File.Exists(Path.Combine(payloadDirectory, UpdateConstants.ExecutableName)))
            {
                var markerLines = (await File.ReadAllTextAsync(markerPath, cancellationToken).ConfigureAwait(false))
                    .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (markerLines.Length >= 1 && string.Equals(markerLines[0], release.Version, StringComparison.Ordinal))
                {
                    return UpdateStageResult.Ok(
                        release.Version,
                        zipPath,
                        payloadDirectory,
                        markerLines.Length >= 2 ? markerLines[1] : string.Empty);
                }
            }

            Directory.CreateDirectory(versionDirectory);
            TryDeleteFile(partPath);
            var (checksum, checksumError) = await FetchChecksumAsync(release.ChecksumUrl, cancellationToken).ConfigureAwait(false);
            if (checksum is null)
            {
                return UpdateStageResult.Fail(checksumError ?? "The release checksum could not be downloaded.");
            }

            using var response = await _http
                .GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return UpdateStageResult.Fail($"The update download failed (HTTP {(int)response.StatusCode}).");
            }

            var totalBytes = response.Content.Headers.ContentLength ?? release.SizeBytes;
            if (totalBytes > UpdateConstants.MaxUpdatePackageBytes)
            {
                return UpdateStageResult.Fail("The update package is larger than expected.");
            }

            progress?.Report(new UpdateDownloadProgress
            {
                FileName = UpdateConstants.WindowsAssetName,
                BytesReceived = 0,
                TotalBytes = Math.Max(0, totalBytes),
            });

            long received = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var destination = new FileStream(
                             partPath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             81920,
                             FileOptions.Asynchronous))
            {
                var buffer = new byte[65536];
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    received += read;
                    if (received > UpdateConstants.MaxUpdatePackageBytes)
                    {
                        TryDeleteFile(partPath);
                        return UpdateStageResult.Fail("The update package is larger than expected.");
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    progress?.Report(new UpdateDownloadProgress
                    {
                        FileName = UpdateConstants.WindowsAssetName,
                        BytesReceived = received,
                        TotalBytes = Math.Max(received, totalBytes),
                    });
                }
            }

            var actualHash = await ComputeSha256Async(partPath, cancellationToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(actualHash.ToLowerInvariant()),
                    Encoding.ASCII.GetBytes(checksum.ToLowerInvariant())))
            {
                TryDeleteFile(partPath);
                return UpdateStageResult.Fail("The downloaded update failed its SHA-256 checksum and was discarded.");
            }

            File.Move(partPath, zipPath, overwrite: true);
            var temporaryPayload = payloadDirectory + ".tmp";
            TryDeleteDirectory(temporaryPayload);
            TryDeleteDirectory(payloadDirectory);
            try
            {
                ExtractZipSafely(zipPath, temporaryPayload);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                TryDeleteDirectory(temporaryPayload);
                TryDeleteFile(zipPath);
                return UpdateStageResult.Fail("The update package could not be extracted.");
            }

            if (!File.Exists(Path.Combine(temporaryPayload, UpdateConstants.ExecutableName)))
            {
                TryDeleteDirectory(temporaryPayload);
                TryDeleteFile(zipPath);
                return UpdateStageResult.Fail("The update package does not contain a valid Drishti Remote application.");
            }

            Directory.Move(temporaryPayload, payloadDirectory);
            await File
                .WriteAllTextAsync(markerPath, release.Version + "\n" + checksum + "\n", cancellationToken)
                .ConfigureAwait(false);
            return UpdateStageResult.Ok(release.Version, zipPath, payloadDirectory, checksum);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(partPath);
            return UpdateStageResult.CanceledResult();
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            return UpdateStageResult.Fail("The update download timed out.");
        }
        catch (HttpRequestException)
        {
            TryDeleteFile(partPath);
            return UpdateStageResult.Fail("Could not download the update. Check your internet connection.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            TryDeleteFile(partPath);
            return UpdateStageResult.Fail("The update could not be saved to disk.");
        }
    }

    public UpdateInstallResult LaunchInstaller(UpdateRelease release, UpdateStageResult staged)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(staged);
        if (!staged.Success ||
            string.IsNullOrWhiteSpace(staged.PayloadDirectory) ||
            string.IsNullOrWhiteSpace(staged.Version))
        {
            return UpdateInstallResult.Fail("The update has not been downloaded yet.");
        }

        if (!string.Equals(staged.Version, release.Version, StringComparison.Ordinal))
        {
            return UpdateInstallResult.Fail("The downloaded update does not match the available version.");
        }

        string appDirectory;
        try
        {
            appDirectory = Path.GetFullPath(_appBaseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return UpdateInstallResult.Fail("The app folder path is not valid.");
        }

        if (!File.Exists(Path.Combine(appDirectory, UpdateConstants.ExecutableName)))
        {
            return UpdateInstallResult.Fail("This build cannot update itself. Download the latest release from GitHub manually.");
        }

        var payloadPath = Path.GetFullPath(staged.PayloadDirectory);
        var updatesRootPrefix = _updatesRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!payloadPath.StartsWith(updatesRootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return UpdateInstallResult.Fail("The staged update location is not valid.");
        }

        if (!Directory.Exists(payloadPath) ||
            !File.Exists(Path.Combine(payloadPath, UpdateConstants.ExecutableName)))
        {
            return UpdateInstallResult.Fail("The downloaded update files are missing. Download the update again.");
        }

        if (string.Equals(
                payloadPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                appDirectory,
                StringComparison.OrdinalIgnoreCase))
        {
            return UpdateInstallResult.Fail("The update source and destination are the same folder.");
        }

        if (!IsDirectoryWritable(appDirectory))
        {
            return UpdateInstallResult.Fail(
                "The Drishti Remote folder is not writable. Move the app to a folder you can write to, or download the update manually.");
        }

        string scriptPath;
        try
        {
            var updateDirectory = Path.GetDirectoryName(payloadPath) ?? _updatesRoot;
            Directory.CreateDirectory(updateDirectory);
            Directory.CreateDirectory(_updatesRoot);
            scriptPath = Path.Combine(updateDirectory, "apply-update.ps1");
            File.WriteAllText(scriptPath, ApplyUpdateScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return UpdateInstallResult.Fail("Could not prepare the update installer.");
        }

        var logPath = Path.Combine(_updatesRoot, "apply-update.log");
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = _updatesRoot,
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-WindowStyle");
        startInfo.ArgumentList.Add("Hidden");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.ArgumentList.Add("-ProcessId");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-Source");
        startInfo.ArgumentList.Add(payloadPath);
        startInfo.ArgumentList.Add("-Destination");
        startInfo.ArgumentList.Add(appDirectory);
        startInfo.ArgumentList.Add("-LogPath");
        startInfo.ArgumentList.Add(logPath);

        try
        {
            _processStarter(startInfo);
            return UpdateInstallResult.Ok();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return UpdateInstallResult.Fail("Could not start the update installer.");
        }
    }

    public void CleanupOldUpdates()
    {
        try
        {
            if (!Directory.Exists(_updatesRoot))
            {
                return;
            }

            UpdateVersion? current = UpdateVersion.TryParse(CurrentVersion, out var parsed) ? parsed : null;
            if (current is not null)
            {
                foreach (var directory in Directory.GetDirectories(_updatesRoot))
                {
                    var name = Path.GetFileName(directory);
                    if (UpdateVersion.TryParse(name, out var version) &&
                        version.CompareTo(current) <= 0)
                    {
                        TryDeleteDirectory(directory);
                    }
                }
            }

            foreach (var part in Directory.GetFiles(_updatesRoot, "*.part", SearchOption.AllDirectories))
            {
                TryDeleteFile(part);
            }
        }
        catch
        {
            // Best-effort cleanup; never block startup because of stale files.
        }
    }

    private async Task<(string? Checksum, string? Error)> FetchChecksumAsync(string url, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (null, $"The release checksum could not be downloaded (HTTP {(int)response.StatusCode}).");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[MaxChecksumChars];
            var read = await reader.ReadBlockAsync(buffer.AsMemory(0, buffer.Length), timeoutCts.Token).ConfigureAwait(false);
            var text = new string(buffer, 0, read);
            var token = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (token is null || token.Length != 64 || !token.All(Uri.IsHexDigit))
            {
                return (null, "The release checksum file is not valid.");
            }

            return (token.ToLowerInvariant(), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "The release checksum download timed out.");
        }
        catch (HttpRequestException)
        {
            return (null, "Could not download the release checksum. Check your internet connection.");
        }
        catch (IOException)
        {
            return (null, "Could not download the release checksum.");
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ExtractZipSafely(string zipPath, string destinationDirectory)
    {
        var root = Path.GetFullPath(destinationDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxZipEntries)
        {
            throw new InvalidDataException("The update package contains too many files.");
        }

        long totalBytes = 0;
        foreach (var entry in archive.Entries)
        {
            var relative = entry.FullName.Replace('\\', '/');
            if (relative.Length == 0 || relative.EndsWith('/'))
            {
                continue;
            }

            if (relative.StartsWith('/') || relative.Contains(':'))
            {
                throw new InvalidDataException("The update package contains an invalid path.");
            }

            foreach (var segment in relative.Split('/'))
            {
                if (segment.Length == 0 || segment == "." || segment == "..")
                {
                    throw new InvalidDataException("The update package contains an invalid path.");
                }
            }

            if (entry.Length < 0)
            {
                throw new InvalidDataException("The update package contains an invalid entry.");
            }

            // Reject Unix symlink entries (S_IFLNK = 0xA000).
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
            {
                throw new InvalidDataException("The update package contains an unsupported link entry.");
            }

            var targetPath = Path.GetFullPath(
                Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The update package contains an invalid path.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var entryStream = entry.Open();
            using var outputStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
            var copyBuffer = new byte[81920];
            int read;
            while ((read = entryStream.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
            {
                totalBytes += read;
                if (totalBytes > UpdateConstants.MaxExtractedBytes)
                {
                    throw new InvalidDataException("The update package is too large.");
                }

                outputStream.Write(copyBuffer, 0, read);
            }
        }
    }

    private static bool IsAllowedAssetUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0)
        {
            return false;
        }

        var host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRateLimited(HttpResponseMessage response)
    {
        if (response.Headers.Contains("Retry-After"))
        {
            return true;
        }

        if (response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining))
        {
            return remaining.Any(value => string.Equals(value.Trim(), "0", StringComparison.Ordinal));
        }

        return false;
    }

    private static List<ReleaseAsset>? ReadAssets(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assetsElement) || assetsElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var assets = new List<ReleaseAsset>();
        foreach (var asset in assetsElement.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = GetString(asset, "name");
            var url = GetString(asset, "browser_download_url");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            assets.Add(new ReleaseAsset(name!, url!, GetLong(asset, "size")));
        }

        return assets;
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.True;

    private static long GetLong(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number)
            ? number
            : 0;

    private static bool IsDirectoryWritable(string directory)
    {
        var probe = Path.Combine(directory, ".drishti-update-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch
        {
            TryDeleteFile(probe);
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private sealed record ReleaseAsset(string Name, string Url, long Size);
}
