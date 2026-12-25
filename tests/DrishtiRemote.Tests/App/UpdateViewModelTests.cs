using System.ComponentModel;
using System.Net.Http;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Storage;
using static DrishtiRemote.Tests.App.ViewModelTestHarness;

namespace DrishtiRemote.Tests.App;

public class UpdateViewModelTests
{
    private sealed class FakeUpdateService : IUpdateService
    {
        public string CurrentVersion { get; set; } = "1.0.0";
        public string UpdatesDirectory => "C:\\fake-updates";
        public List<bool> CheckIncludePrereleases { get; } = [];
        public Queue<Func<CancellationToken, Task<UpdateCheckResult>>> CheckHandlers { get; } = new();
        public Func<UpdateRelease, IProgress<UpdateDownloadProgress>?, CancellationToken, Task<UpdateStageResult>>? DownloadHandler { get; set; }
        public Func<UpdateRelease, UpdateStageResult, UpdateInstallResult>? InstallHandler { get; set; }
        public int CleanupCalls { get; private set; }
        public int DownloadCalls { get; private set; }
        public int InstallCalls { get; private set; }
        public UpdateRelease? LastInstalledRelease { get; private set; }
        public UpdateStageResult? LastInstalledStage { get; private set; }

        public Task<UpdateCheckResult> CheckForUpdatesAsync(bool includePrereleases, CancellationToken cancellationToken = default)
        {
            CheckIncludePrereleases.Add(includePrereleases);
            var handler = CheckHandlers.Count > 0
                ? CheckHandlers.Dequeue()
                : (Func<CancellationToken, Task<UpdateCheckResult>>)(_ => Task.FromResult(
                    UpdateCheckResult.UpToDate($"Drishti Remote {CurrentVersion} is up to date.")));
            return handler(cancellationToken);
        }

        public Task<UpdateStageResult> DownloadAndStageAsync(
            UpdateRelease release,
            IProgress<UpdateDownloadProgress>? progress,
            CancellationToken cancellationToken = default)
        {
            DownloadCalls++;
            if (DownloadHandler is null)
            {
                return Task.FromResult(UpdateStageResult.Fail("No download handler configured."));
            }

            return DownloadHandler(release, progress, cancellationToken);
        }

        public UpdateInstallResult LaunchInstaller(UpdateRelease release, UpdateStageResult staged)
        {
            InstallCalls++;
            LastInstalledRelease = release;
            LastInstalledStage = staged;
            return InstallHandler is null ? UpdateInstallResult.Ok() : InstallHandler(release, staged);
        }

        public void CleanupOldUpdates() => CleanupCalls++;
    }

    private static UpdateRelease Release(string version = "2.0.0", string notes = "Fixes and improvements", long size = 2048) => new()
    {
        Version = version,
        TagName = "v" + version,
        ReleaseName = "Drishti Remote " + version,
        Notes = notes,
        ReleaseUrl = $"https://github.com/NaveenKumarYeluri/drishti-remote/releases/tag/v{version}",
        PublishedAtUtc = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero),
        IsPrerelease = version.Contains('-'),
        SizeBytes = size,
        DownloadUrl = $"https://github.com/NaveenKumarYeluri/drishti-remote/releases/download/v{version}/{UpdateConstants.WindowsAssetName}",
        ChecksumUrl = $"https://github.com/NaveenKumarYeluri/drishti-remote/releases/download/v{version}/{UpdateConstants.ChecksumAssetName}",
    };

    private static UpdateViewModel CreateViewModel(
        out AppSettings settings,
        out FakeUpdateService service,
        out Func<int> saveCount,
        Action? requestExit = null)
    {
        settings = AppSettings.CreateDefault();
        var localSettings = settings;
        var fake = new FakeUpdateService();
        service = fake;
        var saves = 0;
        saveCount = () => saves;
        return new UpdateViewModel(
            () => localSettings,
            () =>
            {
                saves++;
            },
            fake,
            requestExit);
    }

    private static void QueueAvailable(FakeUpdateService service, UpdateRelease release) =>
        service.CheckHandlers.Enqueue(_ => Task.FromResult(
            UpdateCheckResult.UpdateAvailable(release, $"Version {release.Version} is available.")));

    [Fact]
    public void Defaults_AutoCheckOffWeeklyStableAndIdleCommands()
    {
        TestUiDispatcher.WaitReady();
        using var vm = CreateViewModel(out var settings, out var service, out _);

        Assert.Equal("1.0.0", vm.CurrentVersion);
        Assert.Equal("Installed version: 1.0.0", vm.CurrentVersionText);
        Assert.Equal(new[] { "Daily", "Weekly", "Monthly", "Custom days" }, vm.Frequencies);
        Assert.False(vm.AutoCheckUpdates);
        Assert.Equal("Weekly", vm.SelectedFrequency);
        Assert.False(vm.IsCustomFrequency);
        Assert.Equal(14m, vm.CustomDays);
        Assert.False(vm.IncludePrereleaseUpdates);
        Assert.False(vm.AutoDownloadUpdates);
        Assert.Equal("Never checked", vm.LastCheckedText);
        Assert.False(vm.IsChecking);
        Assert.False(vm.IsDownloading);
        Assert.False(vm.IsBusy);
        Assert.False(vm.HasStatus);
        Assert.Equal(string.Empty, vm.StatusText);
        Assert.False(vm.HasAvailableUpdate);
        Assert.False(vm.HasStagedUpdate);
        Assert.True(vm.CanCheckNow);
        Assert.False(vm.CanDownloadUpdate);
        Assert.False(vm.CanCancelDownload);
        Assert.False(vm.CanRestartAndInstall);
        Assert.False(vm.CanSkipVersion);
        Assert.True(vm.CheckNowCommand.CanExecute(null));
        Assert.False(vm.DownloadUpdateCommand.CanExecute(null));
        Assert.False(vm.CancelDownloadCommand.CanExecute(null));
        Assert.False(vm.RestartAndInstallCommand.CanExecute(null));
        Assert.False(vm.SkipVersionCommand.CanExecute(null));
        Assert.False(settings.AutoCheckUpdates);
        Assert.Empty(service.CheckIncludePrereleases);
    }

    [Fact]
    public void Preferences_PersistToSettingsAndReloadFromSettings()
    {
        TestUiDispatcher.WaitReady();
        using var vm = CreateViewModel(out var settings, out var service, out var saveCount);
        var changed = new List<string>();
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName ?? string.Empty);

        vm.AutoCheckUpdates = true;
        Assert.True(settings.AutoCheckUpdates);
        Assert.Equal(1, saveCount());
        Assert.Contains(nameof(UpdateViewModel.AutoCheckUpdates), changed);
        Assert.Empty(service.CheckIncludePrereleases); // not started yet, so no immediate check

        vm.SelectedFrequency = "Custom days";
        Assert.True(vm.IsCustomFrequency);
        Assert.Equal("Custom days", settings.UpdateFrequency);
        Assert.Contains(nameof(UpdateViewModel.IsCustomFrequency), changed);

        vm.CustomDays = 21m;
        Assert.Equal(21, settings.UpdateCustomDays);
        vm.CustomDays = 0m;
        Assert.Equal(1, settings.UpdateCustomDays);
        Assert.Equal(1m, vm.CustomDays);
        vm.CustomDays = 999m;
        Assert.Equal(365, settings.UpdateCustomDays);

        vm.IncludePrereleaseUpdates = true;
        Assert.True(settings.UpdateIncludePrereleases);
        vm.AutoDownloadUpdates = true;
        Assert.True(settings.AutoDownloadUpdates);

        vm.SelectedFrequency = "Hourly";
        Assert.Equal("Weekly", vm.SelectedFrequency);
        Assert.Equal("Weekly", settings.UpdateFrequency);
        Assert.False(vm.IsCustomFrequency);

        // External changes become visible after ReloadFromSettings.
        settings.AutoCheckUpdates = false;
        settings.UpdateFrequency = "Monthly";
        settings.UpdateCustomDays = 7;
        settings.UpdateIncludePrereleases = false;
        settings.AutoDownloadUpdates = false;
        settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
        changed.Clear();
        vm.ReloadFromSettings();
        Assert.False(vm.AutoCheckUpdates);
        Assert.Equal("Monthly", vm.SelectedFrequency);
        Assert.Equal(7m, vm.CustomDays);
        Assert.False(vm.IncludePrereleaseUpdates);
        Assert.False(vm.AutoDownloadUpdates);
        Assert.NotEqual("Never checked", vm.LastCheckedText);
        Assert.Contains(nameof(UpdateViewModel.AutoCheckUpdates), changed);
        Assert.Contains(nameof(UpdateViewModel.SelectedFrequency), changed);
        Assert.Contains(nameof(UpdateViewModel.LastCheckedText), changed);
    }

    [Fact]
    public async Task CheckNow_UpdateAvailableShowsDetailsAndPersistsLastChecked()
    {
        TestUiDispatcher.WaitReady();
        using var vm = CreateViewModel(out var settings, out var service, out var saveCount);
        var release = Release(notes: "Line one\nLine two", size: 4096);
        QueueAvailable(service, release);

        await vm.CheckForUpdatesAsync();

        Assert.Equal(new[] { false }, service.CheckIncludePrereleases);
        Assert.Equal(1, saveCount());
        Assert.NotNull(settings.LastUpdateCheckUtc);
        Assert.NotEqual("Never checked", vm.LastCheckedText);
        Assert.StartsWith("Last checked ", vm.LastCheckedText);
        Assert.False(vm.IsChecking);
        Assert.False(vm.IsBusy);
        Assert.Equal("Version 2.0.0 is available.", vm.StatusText);
        Assert.True(vm.IsStatusSuccess);
        Assert.False(vm.IsStatusError);
        Assert.True(vm.HasStatus);
        Assert.True(vm.HasAvailableUpdate);
        Assert.Equal("2.0.0", vm.AvailableVersion);
        Assert.Equal("Version 2.0.0 is available", vm.AvailableTitle);
        Assert.Equal(SessionDiagnostics.FormatBytes(4096), vm.AvailableSizeText);
        Assert.Equal("Line one\nLine two", vm.AvailableNotes);
        Assert.True(vm.HasAvailableNotes);
        Assert.StartsWith("Released ", vm.AvailablePublishedText);
        Assert.True(vm.HasAvailablePublishedText);
        Assert.False(vm.HasStagedUpdate);
        Assert.True(vm.CanCheckNow);
        Assert.True(vm.CanDownloadUpdate);
        Assert.True(vm.CanSkipVersion);
        Assert.False(vm.CanRestartAndInstall);
        Assert.True(vm.CheckNowCommand.CanExecute(null));
        Assert.True(vm.DownloadUpdateCommand.CanExecute(null));
        Assert.True(vm.SkipVersionCommand.CanExecute(null));

        // The beta-channel preference is passed to the next check.
        vm.IncludePrereleaseUpdates = true;
        service.CheckHandlers.Enqueue(_ => Task.FromResult(UpdateCheckResult.UpToDate("Drishti Remote 1.0.0 is up to date.")));
        await vm.CheckForUpdatesAsync();
        Assert.Equal(new[] { false, true }, service.CheckIncludePrereleases);
        Assert.False(vm.HasAvailableUpdate);
    }

    [Fact]
    public async Task CheckNow_UpToDateFailureAndExceptionStatuses()
    {
        TestUiDispatcher.WaitReady();
        using var vm = CreateViewModel(out _, out var service, out _);

        QueueAvailable(service, Release());
        await vm.CheckForUpdatesAsync();
        Assert.True(vm.HasAvailableUpdate);

        service.CheckHandlers.Enqueue(_ => Task.FromResult(UpdateCheckResult.UpToDate("Drishti Remote 1.0.0 is up to date.")));
        await vm.CheckForUpdatesAsync();
        Assert.Equal("Drishti Remote 1.0.0 is up to date.", vm.StatusText);
        Assert.True(vm.IsStatusSuccess);
        Assert.False(vm.IsStatusError);
        Assert.False(vm.HasAvailableUpdate);
        Assert.False(vm.CanDownloadUpdate);
        Assert.False(vm.CanSkipVersion);

        service.CheckHandlers.Enqueue(_ => Task.FromResult(UpdateCheckResult.Failed("GitHub is rate-limiting update checks. Try again later.")));
        await vm.CheckForUpdatesAsync();
        Assert.Equal("GitHub is rate-limiting update checks. Try again later.", vm.StatusText);
        Assert.False(vm.IsStatusSuccess);
        Assert.True(vm.IsStatusError);
        Assert.False(vm.IsChecking);

        service.CheckHandlers.Enqueue(_ => Task.FromException<UpdateCheckResult>(new InvalidOperationException("boom")));
        await vm.CheckForUpdatesAsync();
        Assert.Equal("Could not check for updates. Try again later.", vm.StatusText);
        Assert.True(vm.IsStatusError);
        Assert.False(vm.IsChecking);
        Assert.False(vm.IsBusy);
        Assert.True(vm.CheckNowCommand.CanExecute(null));
    }

    [Fact]
    public async Task SkipVersion_HidesUpdateUntilNewerVersionArrives()
    {
        TestUiDispatcher.WaitReady();
        using var vm = CreateViewModel(out var settings, out var service, out var saveCount);

        QueueAvailable(service, Release("2.0.0"));
        await vm.CheckForUpdatesAsync();
        var savesBeforeSkip = saveCount();
        Assert.True(vm.HasAvailableUpdate);

        vm.SkipVersionCommand.Execute(null);
        Assert.Equal("2.0.0", settings.SkippedUpdateVersion);
        Assert.Equal(savesBeforeSkip + 1, saveCount());
        Assert.False(vm.HasAvailableUpdate);
        Assert.Equal("Version 2.0.0 skipped. You will be notified when a newer version is available.", vm.StatusText);
        Assert.False(vm.IsStatusError);
        Assert.False(vm.SkipVersionCommand.CanExecute(null));

        QueueAvailable(service, Release("2.0.0"));
        await vm.CheckForUpdatesAsync();
        Assert.False(vm.HasAvailableUpdate);
        Assert.Equal("Version 2.0.0 is skipped. You will be notified when a newer version is available.", vm.StatusText);
        Assert.False(vm.IsStatusError);

        QueueAvailable(service, Release("2.0.1"));
        await vm.CheckForUpdatesAsync();
        Assert.True(vm.HasAvailableUpdate);
        Assert.Equal("2.0.1", vm.AvailableVersion);
        Assert.Equal("Version 2.0.1 is available.", vm.StatusText);
        Assert.True(vm.IsStatusSuccess);
    }

    [Fact]
    public async Task DownloadUpdate_ReportsProgressAndStagesForRestart()
    {
        TestUiDispatcher.WaitReady();
        using var vm = CreateViewModel(out _, out var service, out _);
        var release = Release();
        QueueAvailable(service, release);
        await vm.CheckForUpdatesAsync();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.DownloadHandler = async (r, progress, ct) =>
        {
            progress?.Report(new UpdateDownloadProgress
            {
                FileName = UpdateConstants.WindowsAssetName,
                BytesReceived = 50,
                TotalBytes = 100,
            });
            started.TrySetResult();
            await gate.Task.WaitAsync(ct);
            return UpdateStageResult.Ok(r.Version, "zip.zip", "payload", new string('a', 64));
        };

        var downloadTask = vm.DownloadUpdateAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsDownloading);
        Assert.True(vm.IsBusy);
        Assert.False(vm.IsChecking);
        Assert.Equal("Downloading version 2.0.0\u2026", vm.StatusText);
        Assert.False(vm.CanCheckNow);
        Assert.False(vm.CanDownloadUpdate);
        Assert.True(vm.CanCancelDownload);
        Assert.True(vm.CancelDownloadCommand.CanExecute(null));
        Assert.False(vm.CheckNowCommand.CanExecute(null));
        Assert.False(vm.DownloadUpdateCommand.CanExecute(null));

        await WaitUntilAsync(
            () => vm.DownloadProgressPercent == 50 && vm.DownloadProgressText.Length > 0,
            what: "download progress applied on the UI loop");
        Assert.Contains("50%", vm.DownloadProgressText);
        Assert.Contains(SessionDiagnostics.FormatBytes(50), vm.DownloadProgressText);
        Assert.Contains(SessionDiagnostics.FormatBytes(100), vm.DownloadProgressText);

        gate.SetResult();
        await downloadTask;

        Assert.False(vm.IsDownloading);
        Assert.False(vm.IsBusy);
        Assert.True(vm.HasStagedUpdate);
        Assert.Equal("2.0.0", vm.StagedVersion);
        Assert.Equal(100, vm.DownloadProgressPercent);
        Assert.Equal("Version 2.0.0 is downloaded and verified. Restart Drishti Remote to install it.", vm.StatusText);
        Assert.True(vm.IsStatusSuccess);
        Assert.False(vm.CanDownloadUpdate);
        Assert.False(vm.CanSkipVersion);
        Assert.True(vm.CanRestartAndInstall);
        Assert.True(vm.RestartAndInstallCommand.CanExecute(null));
        Assert.Equal(1, service.DownloadCalls);
    }

    [Fact]
    public async Task DownloadUpdate_CancelFailureAndExceptionPaths()
    {
        TestUiDispatcher.WaitReady();
        using var vm = CreateViewModel(out _, out var service, out _);
        QueueAvailable(service, Release());
        await vm.CheckForUpdatesAsync();

        // Cancellation while downloading keeps the update available for a retry.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.DownloadHandler = async (r, _, ct) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                return UpdateStageResult.CanceledResult();
            }

            return UpdateStageResult.Ok(r.Version, "zip", "payload", "hash");
        };

        var cancelTask = vm.DownloadUpdateAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.CancelDownloadCommand.Execute(null);
        await cancelTask;

        Assert.Equal("Update download canceled.", vm.StatusText);
        Assert.False(vm.IsStatusError);
        Assert.False(vm.IsDownloading);
        Assert.False(vm.HasStagedUpdate);
        Assert.True(vm.HasAvailableUpdate);
        Assert.True(vm.CanDownloadUpdate);

        service.DownloadHandler = (_, _, _) => Task.FromResult(
            UpdateStageResult.Fail("The downloaded update failed its SHA-256 checksum and was discarded."));
        await vm.DownloadUpdateAsync();
        Assert.Equal("The downloaded update failed its SHA-256 checksum and was discarded.", vm.StatusText);
        Assert.True(vm.IsStatusError);
        Assert.False(vm.HasStagedUpdate);
        Assert.True(vm.CanDownloadUpdate);

        service.DownloadHandler = (_, _, _) => Task.FromException<UpdateStageResult>(new HttpRequestException("offline"));
        await vm.DownloadUpdateAsync();
        Assert.Equal("The update could not be downloaded. Try again later.", vm.StatusText);
        Assert.True(vm.IsStatusError);
        Assert.False(vm.IsDownloading);
        Assert.True(vm.CanDownloadUpdate);
    }

    [Fact]
    public async Task AutoDownload_StagesUpdateAfterCheckOnlyWhenEnabled()
    {
        TestUiDispatcher.WaitReady();
        using var vm = CreateViewModel(out var settings, out var service, out _);
        service.DownloadHandler = (r, _, _) => Task.FromResult(
            UpdateStageResult.Ok(r.Version, "zip", "payload", new string('b', 64)));

        QueueAvailable(service, Release("2.0.0"));
        await vm.CheckForUpdatesAsync();
        Assert.Equal(0, service.DownloadCalls);
        Assert.False(vm.HasStagedUpdate);

        settings.AutoDownloadUpdates = true;
        QueueAvailable(service, Release("2.0.1"));
        await vm.CheckForUpdatesAsync();
        Assert.Equal(1, service.DownloadCalls);
        Assert.True(vm.HasStagedUpdate);
        Assert.Equal("2.0.1", vm.StagedVersion);
        Assert.Equal("Version 2.0.1 is downloaded and verified. Restart Drishti Remote to install it.", vm.StatusText);
        Assert.True(vm.IsStatusSuccess);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task RestartAndInstall_LaunchesInstallerAndExitsOnlyOnSuccess()
    {
        TestUiDispatcher.WaitReady();
        var exits = 0;
        using var vm = CreateViewModel(out _, out var service, out _, () => exits++);
        QueueAvailable(service, Release());
        await vm.CheckForUpdatesAsync();
        service.DownloadHandler = (r, _, _) => Task.FromResult(
            UpdateStageResult.Ok(r.Version, "zip", "payload", new string('c', 64)));
        await vm.DownloadUpdateAsync();
        Assert.True(vm.HasStagedUpdate);

        service.InstallHandler = (_, _) => UpdateInstallResult.Fail("The Drishti Remote folder is not writable.");
        vm.RestartAndInstallCommand.Execute(null);
        Assert.Equal(0, exits);
        Assert.Equal(1, service.InstallCalls);
        Assert.Equal("The Drishti Remote folder is not writable.", vm.StatusText);
        Assert.True(vm.IsStatusError);
        Assert.True(vm.HasStagedUpdate);

        service.InstallHandler = (_, _) => UpdateInstallResult.Ok();
        vm.RestartAndInstallCommand.Execute(null);
        Assert.Equal(1, exits);
        Assert.Equal(2, service.InstallCalls);
        Assert.Equal("2.0.0", service.LastInstalledRelease!.Version);
        Assert.Equal("payload", service.LastInstalledStage!.PayloadDirectory);
        Assert.Equal("Restarting to install version 2.0.0\u2026", vm.StatusText);
        Assert.True(vm.IsStatusSuccess);

        service.InstallHandler = (_, _) => throw new InvalidOperationException("launcher broke");
        vm.RestartAndInstallCommand.Execute(null);
        Assert.Equal(1, exits);
        Assert.Equal("Could not start the update installer.", vm.StatusText);
        Assert.True(vm.IsStatusError);
    }

    [Fact]
    public async Task CheckIfDue_RespectsOptInSettingIntervalAndFrequency()
    {
        TestUiDispatcher.WaitReady();
        using var vm = CreateViewModel(out var settings, out var service, out _);

        // Off by default: due checks do nothing until the user enables the toggle.
        await vm.CheckIfDueAsync();
        Assert.Empty(service.CheckIncludePrereleases);

        vm.AutoCheckUpdates = true;
        Assert.Empty(service.CheckIncludePrereleases); // not started yet
        await vm.CheckIfDueAsync();
        Assert.Single(service.CheckIncludePrereleases);
        Assert.NotNull(settings.LastUpdateCheckUtc);

        await vm.CheckIfDueAsync();
        Assert.Single(service.CheckIncludePrereleases); // weekly interval not elapsed

        settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow.AddDays(-8);
        await vm.CheckIfDueAsync();
        Assert.Equal(2, service.CheckIncludePrereleases.Count);

        settings.UpdateFrequency = "Daily";
        settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow.AddHours(-23);
        await vm.CheckIfDueAsync();
        Assert.Equal(2, service.CheckIncludePrereleases.Count);
        settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow.AddHours(-25);
        await vm.CheckIfDueAsync();
        Assert.Equal(3, service.CheckIncludePrereleases.Count);

        settings.UpdateFrequency = "Custom days";
        settings.UpdateCustomDays = 3;
        settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow.AddDays(-3).AddMinutes(-1);
        await vm.CheckIfDueAsync();
        Assert.Equal(4, service.CheckIncludePrereleases.Count);
        settings.UpdateCustomDays = 10;
        settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow.AddDays(-9);
        await vm.CheckIfDueAsync();
        Assert.Equal(4, service.CheckIncludePrereleases.Count);

        settings.AutoCheckUpdates = false;
        settings.LastUpdateCheckUtc = null;
        await vm.CheckIfDueAsync();
        Assert.Equal(4, service.CheckIncludePrereleases.Count);
    }

    [Fact]
    public async Task StartAutomaticChecks_CleansOldUpdatesChecksOnceAndRunsWhenToggledOn()
    {
        TestUiDispatcher.WaitReady();
        using var disabled = CreateViewModel(out _, out var disabledService, out _);
        disabled.StartAutomaticChecks();
        await Task.Delay(100);
        Assert.Equal(1, disabledService.CleanupCalls);
        Assert.Empty(disabledService.CheckIncludePrereleases);
        disabled.StartAutomaticChecks();
        Assert.Equal(1, disabledService.CleanupCalls);

        using var enabled = CreateViewModel(out var settings, out var enabledService, out _);
        settings.AutoCheckUpdates = true;
        QueueAvailable(enabledService, Release());
        enabled.StartAutomaticChecks();
        await WaitUntilAsync(
            () => enabledService.CheckIncludePrereleases.Count == 1 && enabled.HasAvailableUpdate,
            what: "startup due check ran");
        Assert.Equal(1, enabledService.CleanupCalls);
        Assert.Equal("2.0.0", enabled.AvailableVersion);
        enabled.StartAutomaticChecks();
        Assert.Equal(1, enabledService.CleanupCalls);

        // Toggling automatic checks on after startup runs a due check immediately.
        using var toggled = CreateViewModel(out _, out var toggledService, out _);
        toggled.StartAutomaticChecks();
        await Task.Delay(50);
        Assert.Empty(toggledService.CheckIncludePrereleases);
        toggled.AutoCheckUpdates = true;
        await WaitUntilAsync(
            () => toggledService.CheckIncludePrereleases.Count == 1,
            what: "enabling the toggle runs a due check");
    }
}
