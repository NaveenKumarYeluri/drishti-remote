using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.App.Services;

public enum LocalRelayState
{
    Unavailable,
    Stopped,
    Starting,
    Running,
    Paused,
    Stopping,
    Faulted,
}

/// <summary>Immutable snapshot of the in-app local relay server state.</summary>
public sealed record LocalRelayStatus
{
    public LocalRelayState State { get; init; } = LocalRelayState.Unavailable;
    public bool RuntimeAvailable { get; init; }
    public string RuntimeDetail { get; init; } = string.Empty;
    public bool ServerAvailable { get; init; }
    public string ServerAssemblyPath { get; init; } = string.Empty;
    public string HostPath { get; init; } = string.Empty;
    public int Port { get; init; }
    public string RelayUrl { get; init; } = string.Empty;
    public string UrlProblem { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public bool IsError { get; init; }
    public int? ProcessId { get; init; }

    public bool IsBusy => State is LocalRelayState.Starting or LocalRelayState.Stopping;
    public bool IsRunning => State is LocalRelayState.Running or LocalRelayState.Paused;
    public bool IsPaused => State == LocalRelayState.Paused;
    public bool CanStart =>
        State is LocalRelayState.Stopped or LocalRelayState.Faulted &&
        RuntimeAvailable &&
        ServerAvailable &&
        string.IsNullOrEmpty(UrlProblem);
    public bool CanPause => State is LocalRelayState.Running or LocalRelayState.Paused;
    public bool CanStop => State is LocalRelayState.Running or LocalRelayState.Paused;
    public bool CanClose => State is LocalRelayState.Running or LocalRelayState.Paused;
}

public interface ILocalRelayService : IDisposable
{
    LocalRelayStatus Current { get; }
    event Action? StatusChanged;

    void RefreshAvailability();
    Task<bool> StartAsync();
    Task<bool> TogglePauseAsync();
    Task<bool> StopAsync();
    Task<bool> CloseAsync();
}

/// <summary>
/// Starts, pauses, resumes, stops, and force-closes a local Drishti relay child process.
/// The relay is launched with the installed .NET runtime and a per-launch loopback control token.
/// </summary>
public sealed class LocalRelayService : ILocalRelayService
{
    private const int StartupTimeoutMs = 12_000;
    private const int StopTimeoutMs = 5_000;
    private const int CloseTimeoutMs = 3_000;

    private static readonly JsonSerializerOptions HealthJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly Func<string> _getRelayUrl;
    private readonly Func<DotnetRuntimeHost?> _runtimeProbe;
    private readonly Func<string?> _serverLocator;
    private readonly Func<ProcessStartInfo, Process?> _processStarter;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();

    private LocalRelayStatus _status = CreateInitialStatus();
    private Process? _process;
    private Process? _expectedExitProcess;
    private string? _controlToken;
    private int _port;
    private RelayOutputBuffer? _output;
    private int _disposed;

    public LocalRelayService(
        Func<string> getRelayUrl,
        Func<DotnetRuntimeHost?>? runtimeProbe = null,
        Func<string?>? serverLocator = null,
        Func<ProcessStartInfo, Process?>? processStarter = null)
    {
        _getRelayUrl = getRelayUrl;
        _runtimeProbe = runtimeProbe ?? DotnetRuntimeProbe.Probe;
        _serverLocator = serverLocator ?? RelayServerLocator.Find;
        _processStarter = processStarter ?? StartProcess;
    }

    public event Action? StatusChanged;

    public LocalRelayStatus Current
    {
        get
        {
            lock (_sync)
            {
                return _status;
            }
        }
    }

    /// <summary>
    /// Resolves the local relay listen port from a Relay URL. The in-app relay is plain ws:// at the root path.
    /// </summary>
    public static bool TryParseLocalRelayUrl(string? input, out int port, out string relayUrl, out string problem)
    {
        port = 0;
        relayUrl = string.Empty;
        problem = string.Empty;

        if (!EndpointParser.TryNormalizeRelayUrl(input, out var parsed) || parsed is null)
        {
            problem = "Set a valid Relay URL (for example ws://127.0.0.1:47800) before starting the local relay.";
            return false;
        }

        if (!string.Equals(parsed.Scheme, "ws", StringComparison.OrdinalIgnoreCase))
        {
            problem = "The in-app relay serves plain WebSocket (ws://). Use a ws:// Relay URL, or run TLS in front of an external relay.";
            return false;
        }

        if (parsed.AbsolutePath is not ("" or "/"))
        {
            problem = "The local relay serves the root path. Use a Relay URL without a path, such as ws://127.0.0.1:47800.";
            return false;
        }

        port = parsed.Port;
        if (port is < 1 or > 65535)
        {
            problem = "The Relay URL port must be between 1 and 65535.";
            return false;
        }

        relayUrl = parsed.ToString().TrimEnd('/');
        return true;
    }

    /// <summary>Re-probes the .NET runtime, relay server files, and Relay URL when the relay is inactive.</summary>
    public void RefreshAvailability()
    {
        if (Volatile.Read(ref _disposed) != 0 || !_gate.Wait(0))
        {
            return;
        }

        try
        {
            lock (_sync)
            {
                if (_process is not null)
                {
                    return;
                }
            }

            SetStatus(BuildEnvironmentStatus());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> StartAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                if (_process is { HasExited: false } && _status.IsRunning)
                {
                    return true;
                }
            }

            var prepared = BuildEnvironmentStatus();
            if (!prepared.CanStart)
            {
                SetStatus(prepared);
                AppLog.Info("Relay", $"Local relay not started: {prepared.Message}");
                return false;
            }

            var port = prepared.Port;
            if (!IsTcpPortAvailable(port))
            {
                var busy = prepared with
                {
                    State = LocalRelayState.Faulted,
                    IsError = true,
                    Message = $"Port {port} is already in use. Stop the other relay or service using that port, or change the Relay URL port.",
                };
                SetStatus(busy);
                AppLog.Error("Relay", busy.Message);
                return false;
            }

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            SetStatus(prepared with
            {
                State = LocalRelayState.Starting,
                IsError = false,
                Message = $"Starting the local relay on port {port}...",
            });

            var output = new RelayOutputBuffer();
            Process? process = null;
            try
            {
                process = CreateRelayProcess(prepared.HostPath, prepared.ServerAssemblyPath, port, prepared.RelayUrl, token, output);
                lock (_sync)
                {
                    _process = process;
                    _expectedExitProcess = process;
                    _controlToken = token;
                    _port = port;
                    _output = output;
                }

                var health = await WaitForHealthAsync(process, port).ConfigureAwait(false);
                if (process.HasExited)
                {
                    var exitCode = SafeExitCode(process);
                    var tail = output.LastLine;
                    var detail = string.IsNullOrEmpty(tail) ? string.Empty : $" Last output: {tail}";
                    throw new InvalidOperationException($"The local relay exited before it was ready (exit code {exitCode}).{detail}");
                }

                if (health is null)
                {
                    throw new TimeoutException($"The local relay did not become ready on port {port} within {StartupTimeoutMs / 1000} seconds.");
                }

                lock (_sync)
                {
                    _expectedExitProcess = null;
                }

                var isPaused = health.Paused;
                var running = prepared with
                {
                    State = isPaused ? LocalRelayState.Paused : LocalRelayState.Running,
                    ProcessId = process.Id,
                    Message = BuildRunningMessage(port, isPaused),
                    IsError = false,
                };
                SetStatus(running);
                AppLog.Info("Relay", $"Local relay started (PID {process.Id}, port {port}).");
                return true;
            }
            catch (Exception ex)
            {
                if (process is not null)
                {
                    lock (_sync)
                    {
                        _expectedExitProcess = process;
                    }

                    TryKill(process);
                    try
                    {
                        process.WaitForExit(2000);
                    }
                    catch
                    {
                        // Best-effort cleanup.
                    }

                    try
                    {
                        process.Dispose();
                    }
                    catch
                    {
                        // Best-effort cleanup.
                    }
                }

                lock (_sync)
                {
                    _process = null;
                    _expectedExitProcess = null;
                    _controlToken = null;
                    _output = null;
                }

                var faulted = prepared with
                {
                    State = LocalRelayState.Faulted,
                    IsError = true,
                    Message = ex.Message,
                };
                SetStatus(faulted);
                AppLog.Error("Relay", $"Could not start local relay: {ex.Message}");
                return false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> TogglePauseAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Process? process;
            string? token;
            int port;
            LocalRelayStatus status;
            lock (_sync)
            {
                process = _process;
                token = _controlToken;
                port = _port;
                status = _status;
            }

            if (process is null || token is null || !status.IsRunning)
            {
                return false;
            }

            if (process.HasExited)
            {
                AbandonProcess(process, status, $"The local relay exited unexpectedly (exit code {SafeExitCode(process)}).");
                return false;
            }

            var pause = status.State == LocalRelayState.Running;
            var action = pause ? RelayControl.ActionPause : RelayControl.ActionResume;
            var (ok, error) = await SendControlAsync(port, token, action).ConfigureAwait(false);
            if (!ok)
            {
                if (process.HasExited)
                {
                    AbandonProcess(process, status, $"The local relay is no longer responding. {error}");
                }
                else
                {
                    SetStatus(status with
                    {
                        IsError = true,
                        Message = $"Could not {(pause ? "pause" : "resume")} the local relay: {error}",
                    });
                }

                return false;
            }

            SetStatus(status with
            {
                State = pause ? LocalRelayState.Paused : LocalRelayState.Running,
                IsError = false,
                Message = BuildRunningMessage(port, pause),
            });
            AppLog.Info("Relay", pause ? "Local relay paused." : "Local relay resumed.");
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> StopAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Process? process;
            string? token;
            int port;
            LocalRelayStatus status;
            lock (_sync)
            {
                process = _process;
                token = _controlToken;
                port = _port;
                status = _status;
            }

            if (process is null)
            {
                SetStatus(BuildEnvironmentStatus());
                return true;
            }

            if (process.HasExited)
            {
                ReleaseProcess(process);
                var exitedStatus = BuildEnvironmentStatus();
                SetStatus(FinalizeStopped(exitedStatus, port, $"Local relay stopped. Port {port} is free."));
                return true;
            }

            SetStatus(status with
            {
                State = LocalRelayState.Stopping,
                IsError = false,
                Message = "Stopping the local relay...",
            });
            lock (_sync)
            {
                _expectedExitProcess = process;
            }

            if (token is not null)
            {
                _ = await SendControlAsync(port, token, RelayControl.ActionShutdown).ConfigureAwait(false);
            }

            var exited = await WaitForExitAsync(process, TimeSpan.FromSeconds(StopTimeoutMs / 1000.0)).ConfigureAwait(false);
            if (!exited)
            {
                TryKill(process);
                await WaitForExitAsync(process, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }

            ReleaseProcess(process);
            var environment = BuildEnvironmentStatus();
            SetStatus(FinalizeStopped(environment, port, $"Local relay stopped. Port {port} is free."));
            AppLog.Info("Relay", "Local relay stopped.");
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> CloseAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Process? process;
            int port;
            LocalRelayStatus status;
            lock (_sync)
            {
                process = _process;
                port = _port;
                status = _status;
            }

            if (process is null)
            {
                SetStatus(BuildEnvironmentStatus());
                return true;
            }

            SetStatus(status with
            {
                State = LocalRelayState.Stopping,
                IsError = false,
                Message = "Closing the local relay...",
            });
            lock (_sync)
            {
                _expectedExitProcess = process;
            }

            TryKill(process);
            await WaitForExitAsync(process, TimeSpan.FromSeconds(CloseTimeoutMs / 1000.0)).ConfigureAwait(false);
            ReleaseProcess(process);
            var environment = BuildEnvironmentStatus();
            SetStatus(FinalizeStopped(environment, port, $"Local relay closed and active sessions were disconnected. Port {port} is free."));
            AppLog.Info("Relay", "Local relay force-closed.");
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops a child relay process immediately when the app exits.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Process? process;
        lock (_sync)
        {
            process = _process;
            if (process is not null)
            {
                _expectedExitProcess = process;
                _process = null;
                _controlToken = null;
                _output = null;
            }
        }

        if (process is not null)
        {
            TryKill(process);
            try
            {
                process.WaitForExit(2000);
            }
            catch
            {
                // Process is already gone or could not be waited on.
            }

            try
            {
                process.Dispose();
            }
            catch
            {
                // Best-effort cleanup during app exit.
            }
        }

        _http.Dispose();
    }

    private LocalRelayStatus BuildEnvironmentStatus()
    {
        var runtime = _runtimeProbe();
        var serverPath = _serverLocator();
        var serverAvailable = !string.IsNullOrWhiteSpace(serverPath) && File.Exists(serverPath);
        var configuredUrl = _getRelayUrl() ?? string.Empty;
        var endpointOk = TryParseLocalRelayUrl(configuredUrl, out var port, out var relayUrl, out var urlProblem);

        LocalRelayStatus status;
        if (runtime is null)
        {
            status = CreateInitialStatus() with
            {
                ServerAvailable = serverAvailable,
                ServerAssemblyPath = serverAvailable ? serverPath! : string.Empty,
                RelayUrl = configuredUrl.Trim(),
                Port = endpointOk ? port : 0,
            };
        }
        else if (!serverAvailable)
        {
            status = CreateInitialStatus() with
            {
                RuntimeAvailable = true,
                RuntimeDetail = runtime.Detail,
                HostPath = runtime.HostPath,
                ServerAvailable = false,
                RelayUrl = configuredUrl.Trim(),
                Port = endpointOk ? port : 0,
                Message = "The relay server files were not found. Install the Drishti Remote package that includes relay\\DrishtiRemote.Server.dll.",
                IsError = true,
            };
        }
        else
        {
            status = CreateInitialStatus() with
            {
                State = LocalRelayState.Stopped,
                RuntimeAvailable = true,
                RuntimeDetail = runtime.Detail,
                HostPath = runtime.HostPath,
                ServerAvailable = true,
                ServerAssemblyPath = serverPath!,
                Port = endpointOk ? port : 0,
                RelayUrl = endpointOk ? relayUrl : configuredUrl.Trim(),
                UrlProblem = endpointOk ? string.Empty : urlProblem,
                Message = endpointOk ? string.Empty : urlProblem,
                IsError = !endpointOk,
            };
        }

        return status;
    }

    private static LocalRelayStatus CreateInitialStatus() => new()
    {
        State = LocalRelayState.Unavailable,
        RuntimeAvailable = false,
        RuntimeDetail = DotnetRuntimeProbe.MissingRuntimeDetail,
        Message = DotnetRuntimeProbe.MissingRuntimeDetail,
        IsError = false,
    };

    private Process CreateRelayProcess(string hostPath, string serverAssemblyPath, int port, string relayUrl, string token, RelayOutputBuffer output)
    {
        var startInfo = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(serverAssemblyPath) ?? Environment.CurrentDirectory,
        };
        startInfo.ArgumentList.Add(serverAssemblyPath);
        startInfo.Environment[RelayControl.TokenEnvironmentVariable] = token;
        startInfo.Environment["DRISHTI_URLS"] = ResolveListenUrl(relayUrl, port);

        var process = _processStarter(startInfo) ?? throw new InvalidOperationException("The .NET host did not start.");
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => OnProcessExited(process);
        _ = DrainAsync(process.StandardOutput, output, prefix: string.Empty);
        _ = DrainAsync(process.StandardError, output, prefix: "ERR: ");
        return process;
    }

    private async Task<RelayHealth?> WaitForHealthAsync(Process process, int port)
    {
        var deadline = Environment.TickCount64 + StartupTimeoutMs;
        while (Environment.TickCount64 < deadline && !process.HasExited)
        {
            var health = await TryGetHealthAsync(port).ConfigureAwait(false);
            if (health is not null && string.Equals(health.Service, RelayControl.ServiceName, StringComparison.Ordinal))
            {
                return health;
            }

            await Task.Delay(150).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<RelayHealth?> TryGetHealthAsync(int port)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var response = await _http.GetAsync($"http://127.0.0.1:{port}/healthz", cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync<RelayHealth>(stream, HealthJsonOptions, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task<(bool Ok, string Error)> SendControlAsync(int port, string token, string action)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{RelayControl.Path}");
            request.Headers.TryAddWithoutValidation(RelayControl.TokenHeader, token);
            request.Content = new StringContent(JsonSerializer.Serialize(new ControlPayload { Action = action }), Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (false, $"The relay control endpoint returned HTTP {(int)response.StatusCode}.");
            }

            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private void OnProcessExited(Process process)
    {
        LocalRelayStatus? failed = null;
        string? logMessage = null;
        lock (_sync)
        {
            if (!ReferenceEquals(_process, process) || ReferenceEquals(_expectedExitProcess, process))
            {
                return;
            }

            _process = null;
            _expectedExitProcess = null;
            _controlToken = null;
            var output = _output;
            _output = null;

            var status = _status;
            if (status.State is LocalRelayState.Running or LocalRelayState.Paused)
            {
                var exitCode = SafeExitCode(process);
                var tail = output?.LastLine;
                var detail = string.IsNullOrEmpty(tail) ? string.Empty : $" Last output: {tail}";
                var message = $"The local relay stopped unexpectedly (exit code {exitCode}).{detail}";
                failed = status with
                {
                    State = LocalRelayState.Faulted,
                    ProcessId = null,
                    IsError = true,
                    Message = message,
                };
                _status = failed;
                logMessage = message;
            }
        }

        if (failed is not null)
        {
            StatusChanged?.Invoke();
            AppLog.Error("Relay", logMessage ?? failed.Message);
        }

        try
        {
            process.Dispose();
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private void AbandonProcess(Process process, LocalRelayStatus previousStatus, string message)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_process, process))
            {
                _expectedExitProcess = process;
                _process = null;
                _controlToken = null;
                _output = null;
            }

            _status = previousStatus with
            {
                State = LocalRelayState.Faulted,
                ProcessId = null,
                IsError = true,
                Message = message,
            };
        }

        TryKill(process);
        try
        {
            process.WaitForExit(1000);
            process.Dispose();
        }
        catch
        {
            // Best-effort cleanup.
        }

        StatusChanged?.Invoke();
        AppLog.Error("Relay", message);
    }

    private void ReleaseProcess(Process process)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_process, process))
            {
                _expectedExitProcess = process;
                _process = null;
                _controlToken = null;
                _output = null;
            }
        }

        try
        {
            process.Dispose();
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private void SetStatus(LocalRelayStatus next)
    {
        var changed = false;
        lock (_sync)
        {
            if (!Equals(_status, next))
            {
                _status = next;
                changed = true;
            }
        }

        if (changed)
        {
            StatusChanged?.Invoke();
        }
    }

    private static LocalRelayStatus FinalizeStopped(LocalRelayStatus environment, int port, string message)
    {
        if (environment.State == LocalRelayState.Stopped && string.IsNullOrEmpty(environment.UrlProblem))
        {
            return environment with { Message = message, IsError = false };
        }

        return environment;
    }

    private static string BuildRunningMessage(int port, bool paused) => paused
        ? $"The local relay is paused on port {port}. New registrations and connection requests are refused; existing sessions continue."
        : $"The local relay is running on port {port} and accepting connections.";

    internal static string ResolveListenUrl(string relayUrl, int port)
    {
        if (Uri.TryCreate(relayUrl, UriKind.Absolute, out var uri))
        {
            var host = uri.Host;
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip)))
            {
                return $"http://127.0.0.1:{port}";
            }
        }

        return $"http://0.0.0.0:{port}";
    }

    private static bool IsTcpPortAvailable(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return process.HasExited;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort stop/close.
        }
    }

    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : -1;
        }
        catch
        {
            return -1;
        }
    }

    private static Process? StartProcess(ProcessStartInfo startInfo) => Process.Start(startInfo);

    private static async Task DrainAsync(StreamReader reader, RelayOutputBuffer output, string prefix)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    output.Add(prefix + line.Trim());
                }
            }
        }
        catch
        {
            // The process closed its output pipe.
        }
    }

    private sealed class ControlPayload
    {
        public string? Action { get; set; }
    }

    private sealed class RelayHealth
    {
        public string? Status { get; set; }
        public string? Service { get; set; }
        public bool Paused { get; set; }
        public int OnlineHosts { get; set; }
        public int ActiveSessions { get; set; }
        public string? Version { get; set; }
    }

    private sealed class RelayOutputBuffer
    {
        private const int MaxLines = 12;
        private const int MaxLineLength = 300;
        private readonly Queue<string> _lines = new();
        private readonly object _lock = new();

        public string LastLine
        {
            get
            {
                lock (_lock)
                {
                    return _lines.Count == 0 ? string.Empty : _lines.Last();
                }
            }
        }

        public void Add(string line)
        {
            var trimmed = line.Length > MaxLineLength ? line[..MaxLineLength] : line;
            lock (_lock)
            {
                _lines.Enqueue(trimmed);
                while (_lines.Count > MaxLines)
                {
                    _lines.Dequeue();
                }
            }
        }
    }
}

/// <summary>Fallback used when a Settings view model is created without a relay service (e.g. unit tests).</summary>
internal sealed class UnavailableLocalRelayService : ILocalRelayService
{
    public static readonly UnavailableLocalRelayService Instance = new();

    private UnavailableLocalRelayService()
    {
    }

    public LocalRelayStatus Current { get; } = new()
    {
        State = LocalRelayState.Unavailable,
        RuntimeAvailable = false,
        RuntimeDetail = DotnetRuntimeProbe.MissingRuntimeDetail,
        Message = DotnetRuntimeProbe.MissingRuntimeDetail,
        IsError = false,
    };

    public event Action? StatusChanged
    {
        add { }
        remove { }
    }

    public void RefreshAvailability()
    {
    }

    public Task<bool> StartAsync() => Task.FromResult(false);

    public Task<bool> TogglePauseAsync() => Task.FromResult(false);

    public Task<bool> StopAsync() => Task.FromResult(false);

    public Task<bool> CloseAsync() => Task.FromResult(false);

    public void Dispose()
    {
    }
}
