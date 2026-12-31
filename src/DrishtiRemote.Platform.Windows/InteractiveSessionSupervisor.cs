using System.Runtime.InteropServices;

namespace DrishtiRemote.Platform.Windows;

/// <summary>One interactive Windows logon session reported by WTS.</summary>
public sealed record InteractiveSessionInfo(int SessionId, string UserName, string StationName, bool IsActive);

public interface IInteractiveSessionEnumerator
{
    IReadOnlyList<InteractiveSessionInfo> GetActiveSessions();
}

/// <summary>Handle to one helper process started in an interactive user session.</summary>
public interface IInteractiveSessionProcess : IDisposable
{
    int ProcessId { get; }
    bool HasExited { get; }
    int ExitCode { get; }
    void Terminate();
}

public interface IInteractiveSessionLauncher
{
    IInteractiveSessionProcess Launch(int sessionId, string commandLine, string workingDirectory);
}

/// <summary>
/// Supervises one headless host helper per active interactive Windows logon session. The service
/// itself stays in session 0 and never attempts screen capture/input there; helpers are launched in
/// the user's interactive session where desktop capture, input, and clipboard are available.
/// Helpers are restarted with exponential backoff only while their session remains active.
/// </summary>
public sealed class InteractiveSessionSupervisor : IDisposable
{
    private static readonly TimeSpan DefaultRestartDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultMaxRestartDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HealthyUptime = TimeSpan.FromSeconds(30);

    private readonly IInteractiveSessionEnumerator _enumerator;
    private readonly IInteractiveSessionLauncher _launcher;
    private readonly Func<int, string> _commandLineFactory;
    private readonly string _workingDirectory;
    private readonly TimeSpan _restartDelay;
    private readonly TimeSpan _maxRestartDelay;
    private readonly Action<string>? _log;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<int, TrackedSession> _tracked = new();

    private string? _lastEnumerationError;

    public InteractiveSessionSupervisor(
        IInteractiveSessionEnumerator enumerator,
        IInteractiveSessionLauncher launcher,
        Func<int, string> commandLineFactory,
        string workingDirectory,
        TimeSpan? restartDelay = null,
        TimeSpan? maxRestartDelay = null,
        Action<string>? log = null,
        Func<DateTimeOffset>? clock = null)
    {
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _commandLineFactory = commandLineFactory ?? throw new ArgumentNullException(nameof(commandLineFactory));
        _workingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? AppContext.BaseDirectory : workingDirectory;
        _restartDelay = restartDelay ?? DefaultRestartDelay;
        _maxRestartDelay = maxRestartDelay ?? DefaultMaxRestartDelay;
        if (_restartDelay <= TimeSpan.Zero || _maxRestartDelay < _restartDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(restartDelay), "Restart delays must be positive and max >= initial.");
        }

        _log = log;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public int TrackedSessionCount => _tracked.Count;

    public int ActiveHelperCount => _tracked.Values.Count(state => state.Process is not null);

    /// <summary>Performs one supervision pass: stops helpers for ended sessions, restarts exited ones, and launches missing helpers.</summary>
    public void RunOnce()
    {
        IReadOnlyList<InteractiveSessionInfo> sessions;
        try
        {
            sessions = _enumerator.GetActiveSessions();
            _lastEnumerationError = null;
        }
        catch (Exception ex)
        {
            // Keep existing helpers alive during a transient enumeration failure.
            if (!string.Equals(_lastEnumerationError, ex.Message, StringComparison.Ordinal))
            {
                _lastEnumerationError = ex.Message;
                _log?.Invoke($"Could not enumerate Windows sessions: {ex.Message}");
            }

            return;
        }

        var now = _clock();
        var active = new Dictionary<int, InteractiveSessionInfo>();
        foreach (var session in sessions)
        {
            if (session.SessionId <= 0 ||
                !session.IsActive ||
                string.IsNullOrWhiteSpace(session.UserName) ||
                active.ContainsKey(session.SessionId))
            {
                continue;
            }

            active[session.SessionId] = session;
        }

        foreach (var sessionId in _tracked.Keys.ToArray())
        {
            if (!active.TryGetValue(sessionId, out var current) ||
                !string.Equals(_tracked[sessionId].UserName, current.UserName, StringComparison.OrdinalIgnoreCase))
            {
                StopTracked(sessionId, "session ended or user changed");
            }
        }

        foreach (var session in active.Values)
        {
            if (!_tracked.TryGetValue(session.SessionId, out var state))
            {
                state = new TrackedSession(session.UserName);
                _tracked[session.SessionId] = state;
            }
            else
            {
                state.UserName = session.UserName;
            }

            if (state.Process is not null)
            {
                bool exited;
                var exitCode = 0;
                try
                {
                    exited = state.Process.HasExited;
                    if (exited)
                    {
                        exitCode = state.Process.ExitCode;
                    }
                }
                catch
                {
                    exited = true;
                }

                if (!exited)
                {
                    if (state.ConsecutiveFailures > 0 && now - state.StartedUtc >= HealthyUptime)
                    {
                        state.ConsecutiveFailures = 0;
                    }

                    continue;
                }

                DisposeProcess(state.Process);
                state.Process = null;
                state.ConsecutiveFailures++;
                var delay = NextDelay(state.ConsecutiveFailures);
                state.NextLaunchUtc = now + delay;
                _log?.Invoke(
                    $"Interactive host in session {session.SessionId} exited (code {exitCode}); restarting in {delay.TotalSeconds:0.#}s.");
                continue;
            }

            if (now < state.NextLaunchUtc)
            {
                continue;
            }

            try
            {
                var commandLine = _commandLineFactory(session.SessionId);
                var process = _launcher.Launch(session.SessionId, commandLine, _workingDirectory);
                state.Process = process;
                state.StartedUtc = now;
                state.NextLaunchUtc = DateTimeOffset.MinValue;
                _log?.Invoke(
                    $"Launched interactive host in session {session.SessionId} for {session.UserName} (pid {process.ProcessId}).");
            }
            catch (Exception ex)
            {
                state.ConsecutiveFailures++;
                var delay = NextDelay(state.ConsecutiveFailures);
                state.NextLaunchUtc = now + delay;
                _log?.Invoke(
                    $"Could not launch interactive host in session {session.SessionId}: {ex.Message} Retrying in {delay.TotalSeconds:0.#}s.");
            }
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken, TimeSpan? pollInterval = null)
    {
        var interval = pollInterval ?? TimeSpan.FromSeconds(2);
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(pollInterval));
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                RunOnce();
                try
                {
                    await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            StopAll();
        }
    }

    /// <summary>Terminates all tracked helpers and clears supervisor state.</summary>
    public void StopAll()
    {
        foreach (var sessionId in _tracked.Keys.ToArray())
        {
            StopTracked(sessionId, "supervisor stopping");
        }
    }

    public void Dispose() => StopAll();

    private void StopTracked(int sessionId, string reason)
    {
        if (!_tracked.Remove(sessionId, out var state))
        {
            return;
        }

        if (state.Process is null)
        {
            return;
        }

        try
        {
            if (!state.Process.HasExited)
            {
                state.Process.Terminate();
            }
        }
        catch
        {
            // Best-effort cleanup.
        }

        DisposeProcess(state.Process);
        state.Process = null;
        _log?.Invoke($"Stopped interactive host in session {sessionId} ({reason}).");
    }

    private static void DisposeProcess(IInteractiveSessionProcess process)
    {
        try
        {
            process.Dispose();
        }
        catch
        {
            // ignored
        }
    }

    private TimeSpan NextDelay(int failures)
    {
        var exponent = Math.Clamp(failures - 1, 0, 10);
        var milliseconds = _restartDelay.TotalMilliseconds * Math.Pow(2, exponent);
        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, _maxRestartDelay.TotalMilliseconds));
    }

    private sealed class TrackedSession(string userName)
    {
        public string UserName { get; set; } = userName;
        public IInteractiveSessionProcess? Process { get; set; }
        public DateTimeOffset StartedUtc { get; set; }
        public DateTimeOffset NextLaunchUtc { get; set; } = DateTimeOffset.MinValue;
        public int ConsecutiveFailures { get; set; }
    }
}
