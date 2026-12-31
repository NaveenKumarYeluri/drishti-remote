using System.Diagnostics;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.App.Services;

/// <summary>
/// Runs Drishti Remote as a headless unattended host for the current interactive Windows session.
/// Attended code requests are rejected (there is no approval UI); connections use the stored
/// unattended password verifier. Settings are watched and reloaded so changes made in the desktop
/// app restart the headless host without signing out. Session history is appended to settings.json.
/// </summary>
public sealed class UnattendedHostRunner
{
    public const int ExitOk = 0;
    public const int ExitStartFailed = 1;
    public const int ExitAlreadyRunning = 3;

    private readonly SettingsStore _store;
    private readonly HostService _host;
    private readonly IHostPresence _presence;
    private readonly string _version;
    private readonly TimeSpan _settingsPollInterval;
    private readonly Func<int, bool> _isProcessAlive;
    private readonly object _settingsGate = new();

    private IDisposable? _presenceLease;
    private HostOptions _currentOptions = new();
    private FileFingerprint _lastFingerprint;

    public UnattendedHostRunner(
        SettingsStore store,
        HostService host,
        IHostPresence? presence = null,
        string? version = null,
        TimeSpan? settingsPollInterval = null,
        Func<int, bool>? isProcessAlive = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _presence = presence ?? new NamedHostPresence();
        _version = string.IsNullOrWhiteSpace(version) ? AppInfo.Version : version;
        _settingsPollInterval = settingsPollInterval ?? TimeSpan.FromSeconds(1);
        if (_settingsPollInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(settingsPollInterval));
        }

        _isProcessAlive = isProcessAlive ?? DefaultIsProcessAlive;
    }

    /// <summary>Builds host options for headless mode: attended approval is always disabled.</summary>
    public HostOptions BuildOptions(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return HostOptions.FromSettings(settings) with
        {
            Version = _version,
            AllowAttended = false,
        };
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default, int? parentProcessId = null)
    {
        _presenceLease = _presence.TryAcquire();
        if (_presenceLease is null)
        {
            AppLog.Warn("Host", "Headless host not started because another Drishti host is already active in this Windows session.");
            return ExitAlreadyRunning;
        }

        _host.ConsentRequested += OnConsentRequested;
        _host.FileOfferRequested += OnFileOfferRequested;
        _host.HistoryRecorded += OnHistoryRecorded;

        try
        {
            AppSettings settings;
            try
            {
                settings = _store.Load();
            }
            catch (Exception ex)
            {
                AppLog.Error("Host", "Headless host could not load settings", ex);
                return ExitStartFailed;
            }

            var options = BuildOptions(settings);
            try
            {
                await _host.StartAsync(options, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return ExitOk;
            }
            catch (Exception ex)
            {
                AppLog.Error("Host", "Headless host start failed", ex);
                return ExitStartFailed;
            }

            lock (_settingsGate)
            {
                _currentOptions = options;
                _lastFingerprint = ReadFingerprint();
            }

            LogStarted(settings, options);

            while (!cancellationToken.IsCancellationRequested)
            {
                if (parentProcessId is int parent && !_isProcessAlive(parent))
                {
                    AppLog.Info("Host", "Parent service process ended; stopping headless host.");
                    break;
                }

                try
                {
                    await Task.Delay(_settingsPollInterval, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                await ReloadSettingsIfChangedAsync(cancellationToken).ConfigureAwait(false);
            }

            return ExitOk;
        }
        finally
        {
            _host.ConsentRequested -= OnConsentRequested;
            _host.FileOfferRequested -= OnFileOfferRequested;
            _host.HistoryRecorded -= OnHistoryRecorded;

            try
            {
                await _host.StopAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort stop on process shutdown.
            }

            _presenceLease?.Dispose();
            _presenceLease = null;
            AppLog.Info("Host", "Headless host stopped.");
        }
    }

    private async Task ReloadSettingsIfChangedAsync(CancellationToken cancellationToken)
    {
        FileFingerprint fingerprint;
        HostOptions previousOptions;
        lock (_settingsGate)
        {
            fingerprint = ReadFingerprint();
            if (fingerprint.Equals(_lastFingerprint))
            {
                return;
            }

            _lastFingerprint = fingerprint;
            previousOptions = _currentOptions;
        }

        AppSettings settings;
        try
        {
            settings = _store.Load();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Host", $"Headless host could not reload settings: {ex.GetType().Name}.");
            return;
        }

        var options = BuildOptions(settings);
        if (HostOptionsComparer.Equals(previousOptions, options))
        {
            return;
        }

        try
        {
            await _host.StartAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            AppLog.Error("Host", "Headless host restart failed after settings change", ex);
            return;
        }

        lock (_settingsGate)
        {
            _currentOptions = options;
            _lastFingerprint = ReadFingerprint();
        }

        AppLog.Info("Host", "Headless host restarted with updated settings.");
        LogStarted(settings, options);
    }

    private void OnConsentRequested(ConsentPrompt prompt)
    {
        // AllowAttended is false in headless mode, so this is only a safeguard.
        prompt.Deny();
        AppLog.Warn("Consent", "Declined attended connection request because headless hosting has no approval window.");
    }

    private void OnFileOfferRequested(HostFileOfferPrompt prompt)
    {
        prompt.Decline();
        AppLog.Info("Host", "Declined an incoming regular file offer because headless hosting has no approval window.");
    }

    private void OnHistoryRecorded(SessionHistoryEntry entry)
    {
        lock (_settingsGate)
        {
            try
            {
                var persisted = _store.Load();
                persisted.AddHistory(entry);
                _store.Save(persisted);
                _lastFingerprint = ReadFingerprint();
            }
            catch (Exception ex)
            {
                AppLog.Warn("Host", $"Headless host could not persist session history: {ex.GetType().Name}.");
            }
        }

        AppLog.Info(
            "Session",
            $"Incoming session ended: {entry.Outcome} ({(entry.Mode == "p2p" ? "direct P2P" : entry.Mode)}, {(entry.AuthMode == "password" ? "unattended password" : "one-time code")}, {entry.DurationSeconds}s).");
    }

    private void LogStarted(AppSettings settings, HostOptions options)
    {
        var hasUnattended = settings.UnattendedEnabled && settings.GetUnattendedVerifier() is not null;
        AppLog.Info(
            "Host",
            $"Headless unattended host started (relay={(options.EnableRelay ? "on" : "off")}, direct={(options.EnableDirectListener ? $"on port {options.DirectPort}" : "off")}, lan={(options.EnableLanDiscovery ? "on" : "off")}, accept={(options.AllowIncoming ? "on" : "off")}, attended=off, unattended={(hasUnattended ? "on" : "off")}).");
        if (!hasUnattended)
        {
            AppLog.Warn("Host", "Headless host has no unattended password configured; controllers cannot connect until one is set in the desktop app.");
        }
    }

    private FileFingerprint ReadFingerprint()
    {
        try
        {
            var info = new FileInfo(_store.FilePath);
            return info.Exists
                ? new FileFingerprint(true, info.LastWriteTimeUtc.Ticks, info.Length)
                : default;
        }
        catch
        {
            return default;
        }
    }

    private static bool DefaultIsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            // Access/query failures should not stop a healthy host.
            return true;
        }
    }

    private readonly record struct FileFingerprint(bool Exists, long LastWriteUtcTicks, long Length);
}
