using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Storage;
using static DrishtiRemote.Tests.App.ViewModelTestHarness;

namespace DrishtiRemote.Tests.App;

public class UpdateVersionTests
{
    [Theory]
    [InlineData("1.2.3", "1.2.3", false)]
    [InlineData("v1.2.3", "1.2.3", false)]
    [InlineData("V0.1.0-preview.2", "0.1.0-preview.2", true)]
    [InlineData("v1.2.3+build.5", "1.2.3", false)]
    [InlineData("v1.2.3-rc.1+abc123", "1.2.3-rc.1", true)]
    [InlineData("  v0.2.0  ", "0.2.0", false)]
    public void TryParse_AcceptsTagsAndPlainVersions(string input, string expected, bool prerelease)
    {
        Assert.True(UpdateVersion.TryParse(input, out var version));
        Assert.Equal(expected, version.Normalized);
        Assert.Equal(expected, version.ToString());
        Assert.Equal(prerelease, version.IsPrerelease);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("v")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("1.x.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-.1")]
    [InlineData("1.2.3-a..b")]
    [InlineData("1.2.3+")]
    [InlineData("1.2.3+a_b")]
    [InlineData("1.2.3-rc_1")]
    public void TryParse_RejectsInvalidVersions(string? input)
    {
        Assert.False(UpdateVersion.TryParse(input, out _));
    }

    [Fact]
    public void Compare_OrdersStablePreviewAndNumericIdentifiers()
    {
        var ordered = new[]
        {
            "0.1.0-dev",
            "0.1.0-preview.1",
            "0.1.0-preview.2",
            "0.1.0-preview.10",
            "0.1.0-rc.1",
            "0.1.0",
            "0.1.1-preview.1",
            "0.1.1",
            "0.2.0-preview.1",
            "0.2.0",
            "1.0.0",
        };

        for (var i = 0; i < ordered.Length; i++)
        {
            Assert.True(UpdateVersion.TryParse(ordered[i], out var left));
            for (var j = 0; j < ordered.Length; j++)
            {
                Assert.True(UpdateVersion.TryParse(ordered[j], out var right));
                var expected = i.CompareTo(j);
                Assert.Equal(expected, Math.Sign(left.CompareTo(right)));
            }
        }
    }

    [Fact]
    public void Compare_SemVerPrereleasePrecedenceExamples()
    {
        var ordered = new[]
        {
            "1.0.0-1",
            "1.0.0-2",
            "1.0.0-10",
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-rc.1",
            "1.0.0",
        };

        for (var i = 0; i + 1 < ordered.Length; i++)
        {
            Assert.True(UpdateVersion.TryParse(ordered[i], out var left));
            Assert.True(UpdateVersion.TryParse(ordered[i + 1], out var right));
            Assert.True(left.CompareTo(right) < 0, $"Expected {left} < {right}");
        }
    }

    [Fact]
    public void Compare_IgnoresBuildMetadata()
    {
        Assert.True(UpdateVersion.TryParse("1.0.0+build1", out var left));
        Assert.True(UpdateVersion.TryParse("1.0.0+build2", out var right));
        Assert.Equal(0, left.CompareTo(right));
        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
        Assert.Equal("1.0.0", left.Normalized);
    }
}

public class UpdateRulesTests
{
    [Theory]
    [InlineData(AppSettings.UpdateFrequencyDaily, 14, 1)]
    [InlineData(AppSettings.UpdateFrequencyWeekly, 14, 7)]
    [InlineData(AppSettings.UpdateFrequencyMonthly, 14, 30)]
    [InlineData(AppSettings.UpdateFrequencyCustomDays, 21, 21)]
    [InlineData(AppSettings.UpdateFrequencyCustomDays, 0, 1)]
    [InlineData(AppSettings.UpdateFrequencyCustomDays, 999, 365)]
    [InlineData("Unknown", 14, 7)]
    public void GetInterval_MapsFrequenciesAndClampsCustomDays(string frequency, int customDays, int expectedDays)
    {
        Assert.Equal(TimeSpan.FromDays(expectedDays), UpdateRules.GetInterval(frequency, customDays));
    }

    [Fact]
    public void IsDue_HandlesNeverCheckedBoundariesAndCustomDays()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

        Assert.True(UpdateRules.IsDue(null, AppSettings.UpdateFrequencyWeekly, 14, now));
        Assert.False(UpdateRules.IsDue(now.AddDays(-6), AppSettings.UpdateFrequencyWeekly, 14, now));
        Assert.True(UpdateRules.IsDue(now.AddDays(-7), AppSettings.UpdateFrequencyWeekly, 14, now));
        Assert.False(UpdateRules.IsDue(now.AddHours(-23), AppSettings.UpdateFrequencyDaily, 14, now));
        Assert.True(UpdateRules.IsDue(now.AddHours(-24), AppSettings.UpdateFrequencyDaily, 14, now));
        Assert.False(UpdateRules.IsDue(now.AddDays(-29), AppSettings.UpdateFrequencyMonthly, 14, now));
        Assert.True(UpdateRules.IsDue(now.AddDays(-30), AppSettings.UpdateFrequencyMonthly, 14, now));
        Assert.True(UpdateRules.IsDue(now.AddDays(-3), AppSettings.UpdateFrequencyCustomDays, 3, now));
        Assert.False(UpdateRules.IsDue(now.AddDays(-2), AppSettings.UpdateFrequencyCustomDays, 3, now));
    }

    [Fact]
    public void FormatLastChecked_FormatsNeverAndLocalTime()
    {
        Assert.Equal("Never checked", UpdateRules.FormatLastChecked(null));
        var checkedAt = new DateTimeOffset(2026, 12, 25, 10, 30, 0, TimeSpan.Zero);
        var expected = "Last checked " + checkedAt.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
        Assert.Equal(expected, UpdateRules.FormatLastChecked(checkedAt));
    }
}

public class GitHubUpdateServiceTests
{
    private const string RepoDownload = "https://github.com/NaveenKumarYeluri/drishti-remote/releases/download";
    private const string ReleasePage = "https://github.com/NaveenKumarYeluri/drishti-remote/releases/tag/v0.2.0";

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            : this((request, _) => Task.FromResult(handler(request)))
        {
        }

        public FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Urls)
            {
                Urls.Add(request.RequestUri?.AbsoluteUri ?? string.Empty);
            }

            return _handler(request, cancellationToken);
        }
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage TextResponse(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, "text/plain") };

    private static HttpResponseMessage BytesResponse(byte[] bytes, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new ByteArrayContent(bytes) };

    private static (string Name, string Url, long Size) ZipAsset(string tag, long size = 2048) =>
        (UpdateConstants.WindowsAssetName, $"{RepoDownload}/{tag}/{UpdateConstants.WindowsAssetName}", size);

    private static (string Name, string Url, long Size) ChecksumAsset(string tag) =>
        (UpdateConstants.ChecksumAssetName, $"{RepoDownload}/{tag}/{UpdateConstants.ChecksumAssetName}", 80);

    private static string ReleasesJson(params object[] releases) => JsonSerializer.Serialize(releases);

    private static object Release(
        string tag,
        bool draft = false,
        bool prerelease = false,
        string body = "Release notes",
        string? publishedAt = "2026-12-25T10:00:00Z",
        string htmlUrl = ReleasePage,
        params (string Name, string Url, long Size)[] assets) => new
    {
        tag_name = tag,
        name = "Drishti Remote " + tag,
        draft,
        prerelease,
        body,
        published_at = publishedAt,
        html_url = htmlUrl,
        assets = assets.Select(a => new
        {
            name = a.Name,
            browser_download_url = a.Url,
            size = a.Size,
        }).ToArray(),
    };

    private static byte[] BuildZip(params (string Path, byte[] Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
                using var entryStream = entry.Open();
                entryStream.Write(content);
                entryStream.Flush();
            }
        }

        return stream.ToArray();
    }

    private static byte[] ValidPackage() => BuildZip(
        (UpdateConstants.ExecutableName, Encoding.UTF8.GetBytes("exe")),
        ("DrishtiRemote.dll", Encoding.UTF8.GetBytes("dll")),
        ("relay/DrishtiRemote.Server.dll", Encoding.UTF8.GetBytes("relay")));

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static UpdateRelease ReleaseFor(
        string version = "0.2.0",
        string? downloadUrl = null,
        string? checksumUrl = null,
        long size = 2048) => new()
    {
        Version = version,
        TagName = "v" + version,
        ReleaseName = "Drishti Remote " + version,
        Notes = "Important fixes",
        ReleaseUrl = ReleasePage,
        PublishedAtUtc = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero),
        IsPrerelease = version.Contains('-'),
        SizeBytes = size,
        DownloadUrl = downloadUrl ?? $"{RepoDownload}/v{version}/{UpdateConstants.WindowsAssetName}",
        ChecksumUrl = checksumUrl ?? $"{RepoDownload}/v{version}/{UpdateConstants.ChecksumAssetName}",
    };

    private static (string Root, string Updates, string App) NewDirectories(string prefix)
    {
        var root = NewTempDir(prefix);
        var updates = Path.Combine(root, "updates");
        var app = Path.Combine(root, "app");
        Directory.CreateDirectory(app);
        return (root, updates, app);
    }

    [Fact]
    public async Task CheckForUpdates_PicksHighestStableWithPackageAndChecksum()
    {
        var (root, updates, app) = NewDirectories("update-check");
        try
        {
            string? userAgent = null;
            string? accept = null;
            var json = ReleasesJson(
                Release("v0.1.1-preview.1", prerelease: true, assets: [ZipAsset("v0.1.1-preview.1"), ChecksumAsset("v0.1.1-preview.1")]),
                Release("v0.1.1", body: "Important fixes", assets: [ZipAsset("v0.1.1", 2048), ChecksumAsset("v0.1.1")]),
                Release("v0.2.0", draft: true, assets: [ZipAsset("v0.2.0"), ChecksumAsset("v0.2.0")]),
                Release("v0.1.0", assets: [ZipAsset("v0.1.0"), ChecksumAsset("v0.1.0")]));
            var handler = new FakeHttpHandler(request =>
            {
                userAgent = request.Headers.UserAgent.ToString();
                accept = string.Join(",", request.Headers.Accept.Select(a => a.MediaType));
                return JsonResponse(json);
            });
            var service = new GitHubUpdateService("0.1.0", updates, app, handler);

            var stable = await service.CheckForUpdatesAsync(includePrereleases: false);

            Assert.Equal(UpdateCheckStatus.UpdateAvailable, stable.Status);
            Assert.NotNull(stable.Release);
            Assert.Equal("0.1.1", stable.Release!.Version);
            Assert.False(stable.Release.IsPrerelease);
            Assert.Equal(2048, stable.Release.SizeBytes);
            Assert.Equal("Important fixes", stable.Release.Notes);
            Assert.Equal(ReleasePage, stable.Release.ReleaseUrl);
            Assert.Equal(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero), stable.Release.PublishedAtUtc);
            Assert.Equal($"{RepoDownload}/v0.1.1/{UpdateConstants.WindowsAssetName}", stable.Release.DownloadUrl);
            Assert.Equal($"{RepoDownload}/v0.1.1/{UpdateConstants.ChecksumAssetName}", stable.Release.ChecksumUrl);
            Assert.Equal(UpdateConstants.ReleasesApiUrl, Assert.Single(handler.Urls));
            Assert.StartsWith("DrishtiRemote-Windows/0.1.0", userAgent);
            Assert.Contains("application/vnd.github+json", accept);

            // Beta channel accepts prereleases and still picks the highest semantic version.
            var betaJson = ReleasesJson(
                Release("v0.2.0", assets: [ZipAsset("v0.2.0"), ChecksumAsset("v0.2.0")]),
                Release("v0.3.0-preview.1", prerelease: true, assets: [ZipAsset("v0.3.0-preview.1"), ChecksumAsset("v0.3.0-preview.1")]));
            var betaService = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => JsonResponse(betaJson)));
            var beta = await betaService.CheckForUpdatesAsync(includePrereleases: true);
            Assert.Equal(UpdateCheckStatus.UpdateAvailable, beta.Status);
            Assert.Equal("0.3.0-preview.1", beta.Release!.Version);
            Assert.True(beta.Release.IsPrerelease);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task CheckForUpdates_SkipsUnverifiedOrInvalidReleases()
    {
        var (root, updates, app) = NewDirectories("update-unverified");
        try
        {
            var json = ReleasesJson(
                Release("v0.9.0", assets: [ZipAsset("v0.9.0")]), // missing checksum
                Release("v0.8.0", assets: [ChecksumAsset("v0.8.0")]), // missing zip
                Release("v0.7.0", assets: [ZipAsset("v0.7.0", UpdateConstants.MaxUpdatePackageBytes + 1), ChecksumAsset("v0.7.0")]),
                Release("v0.6.0", assets:
                [
                    (UpdateConstants.WindowsAssetName, "http://github.com/NaveenKumarYeluri/drishti-remote/releases/download/v0.6.0/DrishtiRemote-win-x64.zip", 2048),
                    ChecksumAsset("v0.6.0"),
                ]),
                Release("v0.5.0", assets:
                [
                    (UpdateConstants.WindowsAssetName, "https://example.com/DrishtiRemote-win-x64.zip", 2048),
                    ChecksumAsset("v0.5.0"),
                ]),
                Release("not-a-version", assets: [ZipAsset("bad"), ChecksumAsset("bad")]),
                Release("v0.4.0", prerelease: true, assets: [ZipAsset("v0.4.0"), ChecksumAsset("v0.4.0")]));
            var service = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => JsonResponse(json)));

            var result = await service.CheckForUpdatesAsync(includePrereleases: false);

            Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
            Assert.Null(result.Release);
            Assert.Contains("No verified Windows update package", result.Message);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task CheckForUpdates_UpToDateWhenNoNewerRelease()
    {
        var (root, updates, app) = NewDirectories("update-current");
        try
        {
            var json = ReleasesJson(
                Release("v0.1.0", assets: [ZipAsset("v0.1.0"), ChecksumAsset("v0.1.0")]),
                Release("v0.1.0-preview.2", prerelease: true, assets: [ZipAsset("v0.1.0-preview.2"), ChecksumAsset("v0.1.0-preview.2")]));
            var handler = new FakeHttpHandler(_ => JsonResponse(json));
            var service = new GitHubUpdateService("0.1.0", updates, app, handler);

            var result = await service.CheckForUpdatesAsync(includePrereleases: true);

            Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
            Assert.Null(result.Release);
            Assert.Equal("Drishti Remote 0.1.0 is up to date.", result.Message);
            Assert.Single(handler.Urls);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task CheckForUpdates_MapsRateLimitHttpNetworkAndParseErrors()
    {
        var (root, updates, app) = NewDirectories("update-errors");
        try
        {
            var rateLimited = new HttpResponseMessage(HttpStatusCode.Forbidden);
            rateLimited.Headers.Add("x-ratelimit-remaining", "0");
            var service = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => rateLimited));
            var result = await service.CheckForUpdatesAsync(false);
            Assert.Equal(UpdateCheckStatus.Failed, result.Status);
            Assert.True(result.IsError);
            Assert.Contains("rate-limiting", result.Message);

            var forbidden = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)));
            var refused = await forbidden.CheckForUpdatesAsync(false);
            Assert.Equal(UpdateCheckStatus.Failed, refused.Status);
            Assert.Contains("refused", refused.Message);

            var serverError = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
            var httpError = await serverError.CheckForUpdatesAsync(false);
            Assert.Equal(UpdateCheckStatus.Failed, httpError.Status);
            Assert.Contains("HTTP 500", httpError.Message);

            var offline = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler((_, _) => throw new HttpRequestException("offline")));
            var network = await offline.CheckForUpdatesAsync(false);
            Assert.Equal(UpdateCheckStatus.Failed, network.Status);
            Assert.Contains("Could not reach GitHub", network.Message);

            var invalidJson = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => TextResponse("{ not json")));
            var parse = await invalidJson.CheckForUpdatesAsync(false);
            Assert.Equal(UpdateCheckStatus.Failed, parse.Status);
            Assert.Contains("unexpected update response", parse.Message);

            var notArray = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => JsonResponse("{\"message\":\"nope\"}")));
            var shape = await notArray.CheckForUpdatesAsync(false);
            Assert.Equal(UpdateCheckStatus.Failed, shape.Status);
            Assert.Contains("unexpected update response", shape.Message);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var canceled = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler((_, _) => throw new OperationCanceledException()));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.CheckForUpdatesAsync(false, cts.Token));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DownloadAndStage_VerifiesChecksumExtractsAndReusesStagedPackage()
    {
        var (root, updates, app) = NewDirectories("update-stage");
        try
        {
            var zipBytes = ValidPackage();
            var hash = Sha256Hex(zipBytes);
            var release = ReleaseFor(size: zipBytes.Length);
            var handler = new FakeHttpHandler(request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url == release.ChecksumUrl)
                {
                    return TextResponse($"{hash}  {UpdateConstants.WindowsAssetName}\n");
                }

                if (url == release.DownloadUrl)
                {
                    return BytesResponse(zipBytes);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            var service = new GitHubUpdateService("0.1.0", updates, app, handler);
            var progress = new List<UpdateDownloadProgress>();

            var result = await service.DownloadAndStageAsync(release, new SyncProgress<UpdateDownloadProgress>(progress.Add));

            Assert.True(result.Success, result.ErrorMessage);
            Assert.False(result.Canceled);
            Assert.Equal("0.2.0", result.Version);
            Assert.Equal(hash, result.Sha256);
            Assert.True(File.Exists(result.ZipPath));
            Assert.Equal(zipBytes, await File.ReadAllBytesAsync(result.ZipPath));
            Assert.True(File.Exists(Path.Combine(result.PayloadDirectory, UpdateConstants.ExecutableName)));
            Assert.Equal("exe", await File.ReadAllTextAsync(Path.Combine(result.PayloadDirectory, UpdateConstants.ExecutableName)));
            Assert.Equal("dll", await File.ReadAllTextAsync(Path.Combine(result.PayloadDirectory, "DrishtiRemote.dll")));
            Assert.Equal("relay", await File.ReadAllTextAsync(Path.Combine(result.PayloadDirectory, "relay", "DrishtiRemote.Server.dll")));
            Assert.NotEmpty(progress);
            Assert.Equal(0, progress[0].BytesReceived);
            Assert.Equal(zipBytes.Length, progress[^1].BytesReceived);
            Assert.Equal(100, progress[^1].Percent);
            Assert.Equal(2, handler.Urls.Count);

            // A second request for the same version reuses the verified staging folder.
            var second = await service.DownloadAndStageAsync(release, null);
            Assert.True(second.Success, second.ErrorMessage);
            Assert.Equal(result.PayloadDirectory, second.PayloadDirectory);
            Assert.Equal(hash, second.Sha256);
            Assert.Equal(2, handler.Urls.Count);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DownloadAndStage_ChecksumMismatchDiscardsDownload()
    {
        var (root, updates, app) = NewDirectories("update-mismatch");
        try
        {
            var zipBytes = ValidPackage();
            var wrongHash = new string('0', 64);
            var release = ReleaseFor(size: zipBytes.Length);
            var handler = new FakeHttpHandler(request =>
                request.RequestUri!.AbsoluteUri == release.ChecksumUrl
                    ? TextResponse(wrongHash)
                    : BytesResponse(zipBytes));
            var service = new GitHubUpdateService("0.1.0", updates, app, handler);

            var result = await service.DownloadAndStageAsync(release, null);

            Assert.False(result.Success);
            Assert.Contains("SHA-256", result.ErrorMessage);
            Assert.False(File.Exists(Path.Combine(updates, "0.2.0", UpdateConstants.WindowsAssetName)));
            Assert.Empty(Directory.GetFiles(updates, "*.part", SearchOption.AllDirectories));
            Assert.False(Directory.Exists(Path.Combine(updates, "0.2.0", "payload")));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DownloadAndStage_RejectsInvalidChecksumPackageAndAddress()
    {
        var (root, updates, app) = NewDirectories("update-invalid");
        try
        {
            var release = ReleaseFor();
            var badChecksum = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => TextResponse("not-a-checksum")));
            var badChecksumResult = await badChecksum.DownloadAndStageAsync(release, null);
            Assert.False(badChecksumResult.Success);
            Assert.Contains("checksum file is not valid", badChecksumResult.ErrorMessage);

            var missingChecksum = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
            var missingChecksumResult = await missingChecksum.DownloadAndStageAsync(release, null);
            Assert.False(missingChecksumResult.Success);
            Assert.Contains("HTTP 404", missingChecksumResult.ErrorMessage);

            var noExeZip = BuildZip(("readme.txt", Encoding.UTF8.GetBytes("no app")));
            var noExeHash = Sha256Hex(noExeZip);
            var noExeService = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(request =>
                request.RequestUri!.AbsoluteUri == release.ChecksumUrl ? TextResponse(noExeHash) : BytesResponse(noExeZip)));
            var noExeResult = await noExeService.DownloadAndStageAsync(release, null);
            Assert.False(noExeResult.Success);
            Assert.Contains("does not contain a valid", noExeResult.ErrorMessage);
            Assert.False(File.Exists(Path.Combine(updates, "0.2.0", UpdateConstants.WindowsAssetName)));

            var traversalZip = BuildZip(("../evil.txt", Encoding.UTF8.GetBytes("evil")), (UpdateConstants.ExecutableName, Encoding.UTF8.GetBytes("exe")));
            var traversalHash = Sha256Hex(traversalZip);
            var traversalService = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(request =>
                request.RequestUri!.AbsoluteUri == release.ChecksumUrl ? TextResponse(traversalHash) : BytesResponse(traversalZip)));
            var traversalResult = await traversalService.DownloadAndStageAsync(release, null);
            Assert.False(traversalResult.Success);
            Assert.Contains("could not be extracted", traversalResult.ErrorMessage);
            Assert.False(File.Exists(Path.Combine(updates, "0.2.0", "evil.txt")));
            Assert.False(File.Exists(Path.Combine(root, "evil.txt")));

            var downloadNotFound = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(request =>
                request.RequestUri!.AbsoluteUri == release.ChecksumUrl
                    ? TextResponse(new string('a', 64))
                    : new HttpResponseMessage(HttpStatusCode.NotFound)));
            var notFoundResult = await downloadNotFound.DownloadAndStageAsync(release, null);
            Assert.False(notFoundResult.Success);
            Assert.Contains("HTTP 404", notFoundResult.ErrorMessage);

            var handler = new FakeHttpHandler(_ => throw new InvalidOperationException("Must not download disallowed URLs."));
            var disallowedService = new GitHubUpdateService("0.1.0", updates, app, handler);
            var disallowed = await disallowedService.DownloadAndStageAsync(
                ReleaseFor(downloadUrl: "https://example.com/update.zip"),
                null);
            Assert.False(disallowed.Success);
            Assert.Contains("download address is not valid", disallowed.ErrorMessage);
            Assert.Empty(handler.Urls);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var cancelService = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler((_, _) => throw new OperationCanceledException()));
            var canceled = await cancelService.DownloadAndStageAsync(release, null, cts.Token);
            Assert.True(canceled.Canceled);
            Assert.False(canceled.Success);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void CleanupOldUpdates_RemovesCurrentAndOlderDirectoriesAndStaleParts()
    {
        var (root, updates, app) = NewDirectories("update-cleanup");
        try
        {
            Directory.CreateDirectory(Path.Combine(updates, "0.1.0"));
            Directory.CreateDirectory(Path.Combine(updates, "0.2.0"));
            Directory.CreateDirectory(Path.Combine(updates, "custom-folder"));
            File.WriteAllText(Path.Combine(updates, "0.1.0", "old.txt"), "old");
            File.WriteAllText(Path.Combine(updates, "0.2.0", "new.txt"), "new");
            File.WriteAllText(Path.Combine(updates, "0.2.0", "stale.part"), "partial");
            var service = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));

            service.CleanupOldUpdates();

            Assert.False(Directory.Exists(Path.Combine(updates, "0.1.0")));
            Assert.True(Directory.Exists(Path.Combine(updates, "0.2.0")));
            Assert.True(File.Exists(Path.Combine(updates, "0.2.0", "new.txt")));
            Assert.False(File.Exists(Path.Combine(updates, "0.2.0", "stale.part")));
            Assert.True(Directory.Exists(Path.Combine(updates, "custom-folder")));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void LaunchInstaller_WritesHiddenPowerShellScriptWithExpectedArguments()
    {
        var (root, updates, app) = NewDirectories("update-install");
        try
        {
            File.WriteAllText(Path.Combine(app, UpdateConstants.ExecutableName), "exe");
            var payload = Path.Combine(updates, "0.2.0", "payload");
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(payload, UpdateConstants.ExecutableName), "new exe");
            var release = ReleaseFor();
            var staged = UpdateStageResult.Ok("0.2.0", Path.Combine(updates, "0.2.0", UpdateConstants.WindowsAssetName), payload, new string('a', 64));
            ProcessStartInfo? captured = null;
            var service = new GitHubUpdateService(
                "0.1.0",
                updates,
                app,
                new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
                info =>
                {
                    captured = info;
                    return null;
                });

            var result = service.LaunchInstaller(release, staged);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.NotNull(captured);
            Assert.Equal("powershell.exe", captured!.FileName);
            Assert.False(captured.UseShellExecute);
            Assert.True(captured.CreateNoWindow);
            var scriptPath = Path.Combine(updates, "0.2.0", "apply-update.ps1");
            Assert.True(File.Exists(scriptPath));
            var script = File.ReadAllText(scriptPath);
            Assert.Contains("robocopy", script);
            Assert.Contains(UpdateConstants.ExecutableName, script);
            var args = captured.ArgumentList.ToArray();
            Assert.Contains("-NoProfile", args);
            Assert.Contains("-ExecutionPolicy", args);
            Assert.Contains("Bypass", args);
            Assert.Contains("-File", args);
            Assert.Contains(scriptPath, args);
            Assert.Contains("-ProcessId", args);
            Assert.Contains(Environment.ProcessId.ToString(CultureInfo.InvariantCulture), args);
            Assert.Contains("-Source", args);
            Assert.Contains(Path.GetFullPath(payload), args);
            Assert.Contains("-Destination", args);
            Assert.Contains(Path.GetFullPath(app).TrimEnd(Path.DirectorySeparatorChar), args);
            Assert.Contains("-LogPath", args);
            Assert.Contains(Path.Combine(updates, "apply-update.log"), args);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void LaunchInstaller_ReportsInvalidStagingAndFolderErrors()
    {
        var (root, updates, app) = NewDirectories("update-install-errors");
        try
        {
            var service = new GitHubUpdateService("0.1.0", updates, app, new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
            var release = ReleaseFor();

            var notDownloaded = service.LaunchInstaller(release, UpdateStageResult.Fail("no"));
            Assert.False(notDownloaded.Success);
            Assert.Contains("not been downloaded", notDownloaded.ErrorMessage);

            var payload = Path.Combine(updates, "0.2.0", "payload");
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(payload, UpdateConstants.ExecutableName), "exe");
            var staged = UpdateStageResult.Ok("0.2.0", Path.Combine(updates, "0.2.0", UpdateConstants.WindowsAssetName), payload, new string('a', 64));

            var mismatch = service.LaunchInstaller(ReleaseFor(version: "0.2.1"), staged);
            Assert.False(mismatch.Success);
            Assert.Contains("does not match", mismatch.ErrorMessage);

            // The app folder has no DrishtiRemote.exe (for example an unpacked source build).
            var noExe = service.LaunchInstaller(release, staged);
            Assert.False(noExe.Success);
            Assert.Contains("cannot update itself", noExe.ErrorMessage);

            File.WriteAllText(Path.Combine(app, UpdateConstants.ExecutableName), "exe");
            var missingPayloadExe = Path.Combine(updates, "0.3.0", "payload");
            Directory.CreateDirectory(missingPayloadExe);
            var missingPayload = service.LaunchInstaller(
                ReleaseFor(version: "0.3.0"),
                UpdateStageResult.Ok("0.3.0", Path.Combine(updates, "0.3.0", UpdateConstants.WindowsAssetName), missingPayloadExe, new string('a', 64)));
            Assert.False(missingPayload.Success);
            Assert.Contains("missing", missingPayload.ErrorMessage);

            var throwing = new GitHubUpdateService(
                "0.1.0",
                updates,
                app,
                new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
                _ => throw new Win32Exception("cannot start"));
            var failedStart = throwing.LaunchInstaller(release, staged);
            Assert.False(failedStart.Success);
            Assert.Contains("Could not start the update installer", failedStart.ErrorMessage);
        }
        finally
        {
            TryDelete(root);
        }
    }
}

