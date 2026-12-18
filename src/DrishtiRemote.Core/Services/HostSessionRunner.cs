using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Session;

namespace DrishtiRemote.Core.Services;

/// <summary>
/// Runs one accepted host session: serves session info, streams the selected display as
/// adaptive JPEG video, injects remote input, and synchronizes clipboard text. One runner
/// owns its <see cref="SecureSession"/> and disposes it when the session ends.
/// </summary>
internal sealed class HostSessionRunner
{
    private const int MaxClipboardChars = 1024 * 1024;
    private const int MaxTextInputChars = 4096;

    private readonly SecureSession _session;
    private readonly IScreenCapture _capture;
    private readonly IInputSink _input;
    private readonly IClipboardAccess _clipboard;
    private readonly string _hostName;
    private readonly string _platform;
    private readonly string _version;
    private readonly object _streamGate = new();
    private readonly object _clipboardGate = new();

    // Video starts only after session_info is sent, so the controller never sees frames before
    // it knows the display layout (and never drops an unchanged first frame).
    private readonly TaskCompletionSource _infoSent = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly IReadOnlyList<DisplayInfo> _displays;
    private int _selectedDisplay;
    private int _quality;
    private int _maxFps;
    private double _scale;
    private bool _paused;
    private long _streamRevision;
    private string? _lastClipboardText;
    private long _clipboardAppliedAtMs = long.MinValue / 2;
    private string _outcome = "completed";

    public HostSessionRunner(
        SecureSession session,
        HostOptions options,
        IScreenCapture capture,
        IInputSink input,
        IClipboardAccess clipboard)
    {
        _session = session;
        _capture = capture;
        _input = input;
        _clipboard = clipboard;
        _hostName = string.IsNullOrWhiteSpace(options.DisplayName) ? Environment.MachineName : options.DisplayName.Trim();
        _platform = options.Platform;
        _version = options.Version;
        _quality = Math.Clamp(options.DefaultJpegQuality, 20, 95);
        _maxFps = Math.Clamp(options.DefaultMaxFps, 1, 30);
        _scale = double.IsFinite(options.DefaultScale) ? Math.Clamp(options.DefaultScale, 0.25, 1.0) : 1.0;

        try
        {
            _displays = capture.GetDisplays();
        }
        catch
        {
            _displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 1920, Height = 1080, Primary = true }];
        }

        if (_displays.Count == 0)
        {
            _displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 1920, Height = 1080, Primary = true }];
        }
    }

    /// <summary>Runs until the controller disconnects, the transport fails, or <paramref name="serviceToken"/> is cancelled.</summary>
    public async Task<string> RunAsync(CancellationToken serviceToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
        var ct = linked.Token;

        var receiveTask = Task.Run(() => ReceiveLoopAsync(ct), CancellationToken.None);
        var videoTask = Task.Run(() => VideoLoopAsync(ct), CancellationToken.None);
        var clipboardTask = Task.Run(() => ClipboardLoopAsync(ct), CancellationToken.None);

        try
        {
            // The receive loop ends when the peer leaves, disconnects, or the transport breaks.
            await receiveTask.ConfigureAwait(false);
        }
        catch
        {
            // Faults are classified inside ReceiveLoopAsync.
        }

        linked.Cancel();
        try
        {
            await Task.WhenAll(videoTask, clipboardTask).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch
        {
            // Loops may end with cancellation or transport errors; both are expected here.
        }

        try
        {
            await _session.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }

        return _outcome;
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var packet = await _session.ReceiveAsync(ct).ConfigureAwait(false);
                if (packet is null)
                {
                    break;
                }

                switch (packet)
                {
                    case SessionPacket.Control control:
                        if (!await HandleControlAsync(control.Message, ct).ConfigureAwait(false))
                        {
                            return;
                        }

                        break;

                    case SessionPacket.ClipboardText clipboard:
                        ApplyClipboardFromController(clipboard.Text);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session is ending.
        }
        catch (CryptographicException)
        {
            _outcome = "error";
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            _outcome = "closed";
        }
        catch
        {
            // Relay transport errors and other transport-specific exceptions also mean the peer is gone.
            _outcome = "closed";
        }
    }

    private async Task<bool> HandleControlAsync(ControlMessage message, CancellationToken ct)
    {
        switch (message.Type)
        {
            case ControlTypes.Hello:
                await SendSessionInfoAsync(ct).ConfigureAwait(false);
                return true;

            case ControlTypes.SelectDisplay:
                SelectDisplay(message.Display ?? 0);
                return true;

            case ControlTypes.SetStream:
                ApplyStreamSettings(message);
                return true;

            case ControlTypes.MouseMove:
                if (message.Nx is double nx && message.Ny is double ny && GetSelectedDisplay() is { } moveDisplay)
                {
                    SafeInput(() => _input.MouseMove(nx, ny, moveDisplay));
                }

                return true;

            case ControlTypes.MouseButton:
                if (GetSelectedDisplay() is { } buttonDisplay)
                {
                    var button = message.Button ?? MouseButtons.Left;
                    var down = message.Down ?? false;
                    var bx = message.Nx ?? double.NaN;
                    var by = message.Ny ?? double.NaN;
                    SafeInput(() => _input.MouseButton(button, down, bx, by, buttonDisplay));
                }

                return true;

            case ControlTypes.MouseWheel:
                var delta = Math.Clamp(message.Delta ?? 0, -1200, 1200);
                SafeInput(() => _input.MouseWheel(delta));
                return true;

            case ControlTypes.Key:
                var vk = message.Vk ?? 0;
                var keyDown = message.Down ?? false;
                var extended = message.Extended ?? false;
                SafeInput(() => _input.Key(vk, keyDown, extended));
                return true;

            case ControlTypes.Text:
                if (!string.IsNullOrEmpty(message.Text) && message.Text.Length <= MaxTextInputChars)
                {
                    SafeInput(() => _input.Text(message.Text));
                }

                return true;

            case ControlTypes.ClipboardGet:
                string? current = null;
                try
                {
                    current = _clipboard.GetText();
                }
                catch
                {
                    // Clipboard contention; ignore the request.
                }

                if (current is not null)
                {
                    if (current.Length > MaxClipboardChars)
                    {
                        current = current[..MaxClipboardChars];
                    }

                    await _session.SendClipboardAsync(current, ct).ConfigureAwait(false);
                }

                return true;

            case ControlTypes.ClipboardSet:
                ApplyClipboardFromController(message.Text ?? string.Empty);
                return true;

            case ControlTypes.Ping:
                var hostTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await _session.SendControlAsync(new ControlMessage
                {
                    Type = ControlTypes.Pong,
                    Id = message.Id,
                    TimestampMs = message.TimestampMs,
                    HostTimeMs = hostTime,
                }, ct).ConfigureAwait(false);
                return true;

            case ControlTypes.Disconnect:
                return false;

            default:
                return true;
        }
    }

    private async Task SendSessionInfoAsync(CancellationToken ct)
    {
        await _session.SendControlAsync(new ControlMessage
        {
            Type = ControlTypes.SessionInfo,
            HostName = _hostName,
            Platform = _platform,
            Version = _version,
            ProtocolVersion = SessionHandshake.ProtocolVersion,
            SupportsClipboard = true,
            SupportsFileTransfer = false,
            Displays = _displays.ToList(),
        }, ct).ConfigureAwait(false);
        _infoSent.TrySetResult();
    }

    private void SelectDisplay(int index)
    {
        lock (_streamGate)
        {
            if (index < 0 || index >= _displays.Count)
            {
                return;
            }

            _selectedDisplay = index;
            _streamRevision++;
        }
    }

    private void ApplyStreamSettings(ControlMessage message)
    {
        lock (_streamGate)
        {
            if (message.Quality is int quality)
            {
                _quality = Math.Clamp(quality, 20, 95);
            }

            if (message.MaxFps is int fps)
            {
                _maxFps = Math.Clamp(fps, 1, 30);
            }

            if (message.Scale is double scale && double.IsFinite(scale))
            {
                _scale = Math.Clamp(scale, 0.25, 1.0);
            }

            if (message.Paused is bool paused)
            {
                _paused = paused;
            }

            _streamRevision++;
        }
    }

    private DisplayInfo? GetSelectedDisplay()
    {
        lock (_streamGate)
        {
            return _displays.Count == 0 ? null : _displays[Math.Clamp(_selectedDisplay, 0, _displays.Count - 1)];
        }
    }

    private async Task VideoLoopAsync(CancellationToken ct)
    {
        try
        {
            await _infoSent.Task.WaitAsync(ct).ConfigureAwait(false);

            var frameId = 0;
            long lastHash = 0;
            var hasLastHash = false;
            var lastRevision = -1L;

            while (!ct.IsCancellationRequested)
            {
                DisplayInfo? display;
                int quality;
                int maxFps;
                double scale;
                bool paused;
                long revision;

                lock (_streamGate)
                {
                    display = _displays.Count == 0 ? null : _displays[Math.Clamp(_selectedDisplay, 0, _displays.Count - 1)];
                    quality = _quality;
                    maxFps = _maxFps;
                    scale = _scale;
                    paused = _paused;
                    revision = _streamRevision;
                }

                if (paused || display is null)
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }

                if (revision != lastRevision)
                {
                    hasLastHash = false;
                    lastRevision = revision;
                }

                var stopwatch = Stopwatch.StartNew();
                CapturedScreen? captured = null;
                try
                {
                    captured = _capture.Capture(display, quality, scale, includeCursor: true);
                }
                catch
                {
                    // A transient capture failure must not end the session.
                }

                if (captured is not null && (!hasLastHash || captured.FrameHash != lastHash))
                {
                    hasLastHash = true;
                    lastHash = captured.FrameHash;
                    frameId++;

                    var frame = new VideoFramePacket
                    {
                        Width = captured.Width,
                        Height = captured.Height,
                        X = captured.X,
                        Y = captured.Y,
                        FrameId = frameId,
                        TimestampMs = Environment.TickCount64,
                        Data = captured.Jpeg,
                    };

                    try
                    {
                        await _session.SendVideoFrameAsync(frame, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        // Transport is gone; the receive loop will notice and end the session.
                        break;
                    }
                }

                var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(maxFps, 1, 30));
                var remaining = interval - stopwatch.Elapsed;
                if (remaining > TimeSpan.FromMilliseconds(4))
                {
                    await Task.Delay(remaining, ct).ConfigureAwait(false);
                }
                else if (captured is null)
                {
                    // Do not spin if capture keeps failing quickly.
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session is ending.
        }
        catch
        {
            // Never let a pump fault escape as an unobserved exception.
        }
    }

    private async Task ClipboardLoopAsync(CancellationToken ct)
    {
        try
        {
            try
            {
                lock (_clipboardGate)
                {
                    _lastClipboardText = _clipboard.GetText();
                }
            }
            catch
            {
                // Clipboard unavailable at session start; poll below will retry.
            }

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(700, ct).ConfigureAwait(false);

                string? text;
                try
                {
                    text = _clipboard.GetText();
                }
                catch
                {
                    continue;
                }

                if (text is null)
                {
                    continue;
                }

                if (text.Length > MaxClipboardChars)
                {
                    text = text[..MaxClipboardChars];
                }

                var shouldSend = false;
                lock (_clipboardGate)
                {
                    if (text != _lastClipboardText)
                    {
                        if (Environment.TickCount64 - _clipboardAppliedAtMs <= 1500)
                        {
                            // A stale read racing with a controller clipboard_set; ignore it.
                        }
                        else
                        {
                            _lastClipboardText = text;
                            shouldSend = true;
                        }
                    }
                }

                if (shouldSend)
                {
                    try
                    {
                        await _session.SendClipboardAsync(text, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session is ending.
        }
        catch
        {
            // Ignore clipboard polling failures.
        }
    }

    private void ApplyClipboardFromController(string text)
    {
        if (text.Length > MaxClipboardChars)
        {
            text = text[..MaxClipboardChars];
        }

        lock (_clipboardGate)
        {
            _lastClipboardText = text;
            _clipboardAppliedAtMs = Environment.TickCount64;
            try
            {
                _clipboard.SetText(text);
            }
            catch
            {
                // Best effort.
            }
        }
    }

    private static void SafeInput(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // Input injection failure (e.g. UIPI-blocked elevated window) must not end the session.
        }
    }
}
