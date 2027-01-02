using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;
using DrishtiRemote.Tests.Server;

namespace DrishtiRemote.Tests.Services;

public class HostControllerIntegrationTests
{
    private static HostOptions BaseOptions(int port, string deviceId = "123456789") => new()
    {
        DeviceId = deviceId,
        DisplayName = "Test Host",
        ListenAddress = IPAddress.Loopback,
        DirectPort = port,
        EnableRelay = false,
        EnableLanDiscovery = false,
        EnableDirectListener = true,
        AllowIncoming = true,
        AllowAttended = true,
        DefaultJpegQuality = 70,
        DefaultMaxFps = 30,
        DefaultScale = 1.0,
        ApprovalTimeout = TimeSpan.FromSeconds(5),
        CodeRotationInterval = TimeSpan.FromMinutes(10),
    };

    private static async Task<(HostService Host, FakeScreenCapture Capture, FakeInputSink Input, FakeClipboard Clipboard, int Port, ConcurrentQueue<SessionHistoryEntry> History, ConcurrentQueue<ConsentPrompt> Prompts)> StartHostAsync(HostOptions options, bool autoAllow = true)
    {
        var capture = new FakeScreenCapture();
        var input = new FakeInputSink();
        var clipboard = new FakeClipboard { Text = "host-initial" };
        var history = new ConcurrentQueue<SessionHistoryEntry>();
        var prompts = new ConcurrentQueue<ConsentPrompt>();
        var host = new HostService(capture, input, clipboard);
        host.HistoryRecorded += entry => history.Enqueue(entry);
        host.ConsentRequested += prompt =>
        {
            prompts.Enqueue(prompt);
            if (autoAllow)
            {
                prompt.Allow();
            }
        };

        await host.StartAsync(options);
        if (options.EnableDirectListener)
        {
            await TestPorts.WaitUntilAsync(() => host.Status.DirectListening, what: "direct listener started");
        }

        return (host, capture, input, clipboard, options.DirectPort, history, prompts);
    }

    [Fact]
    public async Task DirectSession_DualStackListenerAcceptsIpv6Loopback()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        try
        {
            using var probe = new TcpListener(IPAddress.IPv6Loopback, 0);
            probe.Start();
        }
        catch (SocketException)
        {
            return;
        }

        var port = TestPorts.GetFreeTcpPort();
        var options = BaseOptions(port) with { ListenAddress = IPAddress.Any };
        var (host, _, _, _, _, _, _) = await StartHostAsync(options);
        await using var _host = host;

        var controller = new ControllerService();
        await using var _controller = controller;
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"[::1]:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "IPv6 Controller",
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(TransportKind.DirectTcp, result.Info!.TransportKind);
        await controller.DisconnectAsync();
    }

    [Fact]
    public async Task AttendedDirectSession_FullVideoInputClipboardFlow()
    {
        var port = TestPorts.GetFreeTcpPort();
        var (host, capture, input, clipboard, _, history, prompts) = await StartHostAsync(BaseOptions(port));
        await using var _host = host;

        var originalCode = host.CurrentCode;

        var controller = new ControllerService();
        await using var _controller = controller;
        var frames = new ConcurrentQueue<VideoFramePacket>();
        var controls = new ConcurrentQueue<ControlMessage>();
        var receivedClipboard = new ConcurrentQueue<string>();
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFrame = new TaskCompletionSource<VideoFramePacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.VideoFrameReceived += frame =>
        {
            frames.Enqueue(frame);
            firstFrame.TrySetResult(frame);
        };
        controller.ControlReceived += message => controls.Enqueue(message);
        controller.ClipboardReceived += text => receivedClipboard.Enqueue(text);
        controller.Closed += reason => closed.TrySetResult(reason);

        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = originalCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "Integration Controller",
        });

        Assert.True(result.Success, result.ErrorMessage);
        var info = result.Info!;
        Assert.Equal("Test Host", info.HostName);
        Assert.Equal(TransportKind.DirectTcp, info.TransportKind);
        Assert.Single(info.Displays);
        Assert.Equal(320, info.Displays[0].Width);
        Assert.Equal(180, info.Displays[0].Height);
        Assert.True(info.SupportsClipboard);
        Assert.True(info.SupportsFileTransfer);

        // Consent prompt was shown with the right metadata, and the code rotated after success.
        var prompt = Assert.Single(prompts);
        Assert.Equal("Integration Controller", prompt.ControllerName);
        Assert.Equal(ControlTypes.AuthCode, prompt.AuthMode);
        Assert.Equal(TransportKind.DirectTcp, prompt.TransportKind);
        Assert.True(prompt.Decision.IsCompletedSuccessfully);
        Assert.True(await prompt.Decision);
        Assert.NotEqual(originalCode, host.CurrentCode);

        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "active session in status");
        Assert.Equal("Integration Controller", host.Status.Sessions[0].ControllerName);
        Assert.Equal("Direct", host.Status.Sessions[0].TransportLabel);

        // First video frame carries the captured JPEG.
        var frame1 = await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(320, frame1.Width);
        Assert.Equal(180, frame1.Height);
        Assert.Equal(capture.Jpeg, frame1.Data);

        // Changed host content produces a new frame; unchanged content is skipped.
        var newJpeg = new byte[] { 0xFF, 0xD8, 0xAA, 0xBB, 0xCC, 0xFF, 0xD9 };
        capture.Jpeg = newJpeg;
        capture.FrameHash = 2;
        await TestPorts.WaitUntilAsync(() => frames.Any(f => f.FrameId > frame1.FrameId && f.Data.SequenceEqual(newJpeg)), what: "changed frame delivered");
        var countAfterChange = frames.Count;
        await Task.Delay(250);
        Assert.Equal(countAfterChange, frames.Count);

        // Mouse move
        Assert.True(await controller.MouseMoveAsync(0.25, 0.75));
        await TestPorts.WaitUntilAsync(() => input.Calls.OfType<MouseMoveCall>().Any(), what: "mouse move injected");
        var move = input.Calls.OfType<MouseMoveCall>().Last();
        Assert.Equal(0.25, move.Nx);
        Assert.Equal(0.75, move.Ny);
        Assert.Equal(320, move.Display.Width);

        // Mouse button with coordinates
        Assert.True(await controller.MouseButtonAsync(MouseButtons.Left, true, 0.5, 0.25));
        await TestPorts.WaitUntilAsync(() => input.Calls.OfType<MouseButtonCall>().Any(), what: "mouse button injected");
        var button = input.Calls.OfType<MouseButtonCall>().Last();
        Assert.Equal(MouseButtons.Left, button.Button);
        Assert.True(button.Down);
        Assert.Equal(0.5, button.Nx);
        Assert.True(await controller.MouseButtonAsync(MouseButtons.Right, false, 0.5, 0.25));
        await TestPorts.WaitUntilAsync(() => input.Calls.OfType<MouseButtonCall>().Count() == 2, what: "mouse up injected");
        Assert.False(input.Calls.OfType<MouseButtonCall>().Last().Down);

        // Wheel
        Assert.True(await controller.MouseWheelAsync(-120));
        await TestPorts.WaitUntilAsync(() => input.Calls.OfType<MouseWheelCall>().Any(c => c.Delta == -120), what: "wheel injected");

        // Keys
        Assert.True(await controller.KeyAsync(0x41, true, false));
        Assert.True(await controller.KeyAsync(0x41, false, false));
        await TestPorts.WaitUntilAsync(() => input.Calls.OfType<KeyCall>().Count() == 2, what: "key events injected");
        Assert.Contains(input.Calls.OfType<KeyCall>(), k => k.VirtualKey == 0x41 && k.Down && !k.Extended);
        Assert.Contains(input.Calls.OfType<KeyCall>(), k => k.VirtualKey == 0x41 && !k.Down);

        // Unicode text
        Assert.True(await controller.TextAsync("नमस्ते दृष्टि"));
        await TestPorts.WaitUntilAsync(() => input.Calls.OfType<TextCall>().Any(t => t.Text == "नमस्ते दृष्टि"), what: "text injected");

        // Ping / pong
        Assert.True(await controller.PingAsync(42));
        await TestPorts.WaitUntilAsync(() => controls.Any(c => c.Type == ControlTypes.Pong && c.Id == 42 && c.HostTimeMs > 0), what: "pong received");

        // Host clipboard change is pushed to the controller.
        clipboard.Text = "host-updated";
        await TestPorts.WaitUntilAsync(() => receivedClipboard.Contains("host-updated"), 5000, "host clipboard pushed");

        // Controller applies its clipboard to the host.
        Assert.True(await controller.SetClipboardAsync("from-controller"));
        await TestPorts.WaitUntilAsync(() => clipboard.Text == "from-controller", what: "controller clipboard applied on host");

        // Controller requests the host clipboard explicitly.
        Assert.True(await controller.RequestClipboardAsync());
        await TestPorts.WaitUntilAsync(() => receivedClipboard.Count(t => t == "from-controller") == 1, what: "clipboard_get answered");

        // The host must not echo the applied clipboard back.
        await Task.Delay(1600);
        Assert.Equal(1, receivedClipboard.Count(t => t == "from-controller"));

        // Stream settings and display selection are accepted without closing the session.
        Assert.True(await controller.SetStreamAsync(quality: 45, maxFps: 12, scale: 0.5, paused: false));
        await TestPorts.WaitUntilAsync(() => capture.LastQuality == 45, what: "stream quality applied");
        Assert.Equal(0.5, capture.LastScale, precision: 3);
        Assert.True(await controller.SelectDisplayAsync(0));

        // Graceful disconnect.
        await controller.DisconnectAsync();
        Assert.Equal("disconnected", await closed.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 0, what: "session removed from status");
        await TestPorts.WaitUntilAsync(() => !history.IsEmpty, what: "history recorded");
        var entry = history.Last(e => e.Outcome == "completed");
        Assert.Equal("incoming", entry.Direction);
        Assert.Equal("Integration Controller", entry.PeerName);
        Assert.Equal("direct", entry.Mode);
        Assert.Equal(ControlTypes.AuthCode, entry.AuthMode);
        Assert.True(entry.DurationSeconds >= 0);
        Assert.False(controller.IsConnected);
    }

    [Fact]
    public async Task DisplayLayoutChanges_ReannounceSessionInfoAndResizeFrames()
    {
        var port = TestPorts.GetFreeTcpPort();
        var (host, capture, _, _, _, _, _) = await StartHostAsync(BaseOptions(port));
        await using var _host = host;

        await using var controller = new ControllerService();
        var displaysUpdated = new TaskCompletionSource<IReadOnlyList<DisplayInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        controller.DisplaysChanged += displays => displaysUpdated.TrySetResult(displays);
        var frames = new ConcurrentQueue<VideoFramePacket>();
        controller.VideoFrameReceived += frame => frames.Enqueue(frame);

        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "Display Controller",
        });
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(320, result.Info!.Displays[0].Width);

        capture.Displays =
        [
            new DisplayInfo { Index = 0, Name = "DISPLAY1", X = 0, Y = 0, Width = 640, Height = 360, Primary = true },
        ];

        var updated = await displaysUpdated.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(640, updated[0].Width);
        Assert.Equal(360, updated[0].Height);
        Assert.Equal(640, controller.Info!.Displays[0].Width);
        await TestPorts.WaitUntilAsync(
            () => frames.Any(frame => frame.Width == 640 && frame.Height == 360),
            what: "capture uses the updated display size");
    }

    [Fact]
    public async Task WrongCode_IsRejectedWithoutPrompt()
    {
        var port = TestPorts.GetFreeTcpPort();
        var (host, _, _, _, _, _, prompts) = await StartHostAsync(BaseOptions(port));
        await using var _host = host;

        await using var controller = new ControllerService();
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = "WXYZ-9876",
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "Wrong Code",
        });

        Assert.False(result.Success);
        Assert.Equal(HandshakeErrors.AuthFailed, result.ErrorCode);
        Assert.Empty(prompts);
        Assert.False(controller.IsConnected);
    }

    [Fact]
    public async Task HostDeniesConsent_ControllerSeesRejected()
    {
        var port = TestPorts.GetFreeTcpPort();
        var (host, _, _, _, _, history, prompts) = await StartHostAsync(BaseOptions(port), autoAllow: false);
        await using var _host = host;

        await using var controller = new ControllerService();
        var connectTask = controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            ControllerName = "Denied Controller",
        });

        await TestPorts.WaitUntilAsync(() => !prompts.IsEmpty, what: "consent prompt raised");
        var prompt = prompts.Single();
        Assert.False(prompt.IsCompleted);
        prompt.Deny();

        var result = await connectTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Success);
        Assert.Equal(HandshakeErrors.Rejected, result.ErrorCode);
        Assert.False(controller.IsConnected);

        await TestPorts.WaitUntilAsync(() => history.Any(e => e.Outcome == HandshakeErrors.Rejected), what: "rejection recorded in history");
        Assert.Empty(host.Status.Sessions);
    }

    [Fact]
    public async Task UnattendedSession_AcceptsStoredPasswordWithoutConsentPrompt()
    {
        var port = TestPorts.GetFreeTcpPort();
        var verifier = Srp.CreateVerifier(Srp.DefaultIdentity, "unattended-pass-42");
        var options = BaseOptions(port) with { AllowAttended = false, UnattendedVerifier = verifier };
        var (host, _, _, _, _, _, prompts) = await StartHostAsync(options);
        await using var _host = host;

        await using var controller = new ControllerService();
        controller.VideoFrameReceived += _ => { };
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = "unattended-pass-42",
            AuthMode = ControlTypes.AuthPassword,
            ControllerName = "Unattended Controller",
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(prompts);
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Any(s => s.IsUnattended), what: "unattended session in status");
        Assert.Equal(ControlTypes.AuthPassword, host.Status.Sessions[0].AuthMode);

        await controller.DisconnectAsync();
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 0, what: "session removed");
    }

    [Fact]
    public async Task UnattendedSession_WrongPasswordOrDisabled_IsRejected()
    {
        var port = TestPorts.GetFreeTcpPort();
        var verifier = Srp.CreateVerifier(Srp.DefaultIdentity, "the-real-password");
        var (host, _, _, _, _, _, _) = await StartHostAsync(BaseOptions(port) with { UnattendedVerifier = verifier });
        await using var _host = host;

        await using var wrong = new ControllerService();
        var wrongResult = await wrong.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = "the-wrong-password",
            AuthMode = ControlTypes.AuthPassword,
        });
        Assert.False(wrongResult.Success);
        Assert.Equal(HandshakeErrors.AuthFailed, wrongResult.ErrorCode);

        var port2 = TestPorts.GetFreeTcpPort();
        var (hostNoUnattended, _, _, _, _, _, _) = await StartHostAsync(BaseOptions(port2) with { UnattendedVerifier = null });
        await using var _host2 = hostNoUnattended;
        await using var disabled = new ControllerService();
        var disabledResult = await disabled.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port2}",
            Secret = "anything",
            AuthMode = ControlTypes.AuthPassword,
        });
        Assert.False(disabledResult.Success);
        Assert.Equal(HandshakeErrors.UnattendedDisabled, disabledResult.ErrorCode);
    }

    [Fact]
    public async Task RelaySession_EndToEndThroughRelayServer()
    {
        await using var fixture = new RelayServerFixture();
        await fixture.InitializeAsync();

        var hostId = Random.Shared.Next(100000000, 999999999).ToString();
        var options = BaseOptions(TestPorts.GetFreeTcpPort(), hostId) with
        {
            EnableRelay = true,
            EnableDirectListener = false,
            RelayUrl = fixture.WsUrl(string.Empty),
        };

        var capture = new FakeScreenCapture();
        await using var host = new HostService(capture, new FakeInputSink(), new FakeClipboard { Text = "relay clipboard" });
        host.ConsentRequested += prompt => prompt.Allow();
        await host.StartAsync(options);
        await TestPorts.WaitUntilAsync(() => host.Status.RelayState == RelayConnectionState.Online, 8000, "host registered on relay");
        Assert.False(host.Status.DirectListening);
        Assert.True(host.Status.AcceptingConnections);

        var controller = new ControllerService();
        await using var _controller = controller;
        var frameArrived = new TaskCompletionSource<VideoFramePacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.VideoFrameReceived += frame => frameArrived.TrySetResult(frame);
        controller.Closed += reason => closed.TrySetResult(reason);

        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Relay,
            Target = hostId,
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "Relay Controller",
            RelayUrl = fixture.WsUrl(string.Empty),
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(TransportKind.Relay, result.Info!.TransportKind);
        Assert.Equal("Test Host", result.Info.HostName);

        var frame = await frameArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(capture.Jpeg, frame.Data);

        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "relay session in status");
        Assert.Equal("Relay", host.Status.Sessions[0].TransportLabel);
        Assert.Equal(TransportKind.Relay, host.Status.Sessions[0].TransportKind);

        await controller.DisconnectAsync();
        Assert.Equal("disconnected", await closed.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 0, what: "relay session removed");
        Assert.Equal(RelayConnectionState.Online, host.Status.RelayState);
    }

    [Fact]
    public async Task RelaySession_OfflineTarget_ReturnsOfflineError()
    {
        await using var fixture = new RelayServerFixture();
        await fixture.InitializeAsync();

        await using var controller = new ControllerService();
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Relay,
            Target = "999999999",
            Secret = "ABCD-2345",
            RelayUrl = fixture.WsUrl(string.Empty),
        });

        Assert.False(result.Success);
        Assert.Equal(ControllerErrors.Offline, result.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public async Task HostRelay_RetriesOnlyWhenCheckedManually()
    {
        var relayPort = TestPorts.GetFreeTcpPort();
        var hostId = Random.Shared.Next(100000000, 999999999).ToString();
        var options = BaseOptions(TestPorts.GetFreeTcpPort(), hostId) with
        {
            EnableRelay = true,
            EnableDirectListener = false,
            EnableLanDiscovery = false,
            RelayUrl = $"ws://127.0.0.1:{relayPort}",
        };

        await using var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
        await host.StartAsync(options);
        await TestPorts.WaitUntilAsync(
            () => host.Status.RelayState == RelayConnectionState.Error,
            8000,
            "initial relay attempt fails");
        await TestPorts.WaitUntilAsync(
            () => host.Status.CanCheckRelay,
            2000,
            "manual relay check available");
        Assert.Contains("Could not connect", host.Status.RelayMessage);

        // No automatic retries while the relay stays unreachable.
        var stateChanges = 0;
        host.StateChanged += () => Interlocked.Increment(ref stateChanges);
        Interlocked.Exchange(ref stateChanges, 0);
        await Task.Delay(2500);
        Assert.Equal(RelayConnectionState.Error, host.Status.RelayState);
        Assert.True(host.Status.CanCheckRelay);
        Assert.Equal(0, Volatile.Read(ref stateChanges));

        await using var fixture = new RelayServerFixture(enableUdp: false, port: relayPort);
        await fixture.InitializeAsync();

        Assert.True(host.CheckRelay());
        Assert.False(host.CheckRelay());
        await TestPorts.WaitUntilAsync(
            () => host.Status.RelayState == RelayConnectionState.Online,
            8000,
            "manual relay check connects");
        Assert.False(host.Status.CanCheckRelay);

        // Losing the relay connection waits for another manual check instead of looping.
        await fixture.DisposeAsync();
        await TestPorts.WaitUntilAsync(
            () => host.Status.RelayState == RelayConnectionState.Error,
            8000,
            "relay connection loss reported");
        Assert.Contains("Relay connection lost", host.Status.RelayMessage);
        await TestPorts.WaitUntilAsync(() => host.Status.CanCheckRelay, 2000, "manual check after disconnect");
        Interlocked.Exchange(ref stateChanges, 0);
        await Task.Delay(2000);
        Assert.Equal(RelayConnectionState.Error, host.Status.RelayState);
        Assert.Equal(0, Volatile.Read(ref stateChanges));
    }

    [Fact]
    public async Task HostWithDuplicateDeviceId_ReportsRelayError()
    {
        await using var fixture = new RelayServerFixture();
        await fixture.InitializeAsync();

        var hostId = Random.Shared.Next(100000000, 999999999).ToString();
        var options = BaseOptions(TestPorts.GetFreeTcpPort(), hostId) with
        {
            EnableRelay = true,
            EnableDirectListener = false,
            EnableLanDiscovery = false,
            RelayUrl = fixture.WsUrl(string.Empty),
        };

        await using var first = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
        await first.StartAsync(options);
        await TestPorts.WaitUntilAsync(() => first.Status.RelayState == RelayConnectionState.Online, 8000, "first host online");

        await using var second = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
        await second.StartAsync(options);
        await TestPorts.WaitUntilAsync(() => second.Status.RelayState == RelayConnectionState.Error, 8000, "second host reports error");
        Assert.Contains("already online", second.Status.RelayMessage);
        Assert.True(second.IsRunning);
    }

    [Fact]
    public async Task HostService_DirectPortInUse_ReportsErrorButStaysRunning()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
        try
        {
            await using var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
            await host.StartAsync(BaseOptions(port));
            var status = host.Status;

            Assert.True(host.IsRunning);
            Assert.True(status.Running);
            Assert.False(status.DirectListening);
            Assert.NotNull(status.DirectError);
            Assert.Contains(port.ToString(), status.DirectError!);
        }
        finally
        {
            blocker.Stop();
        }
    }

    [Fact]
    public async Task SecurityCode_RotatesManuallyAndAutomatically()
    {
        var port = TestPorts.GetFreeTcpPort();
        await using var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
        await host.StartAsync(BaseOptions(port) with { CodeRotationInterval = TimeSpan.FromMilliseconds(250), EnableDirectListener = false });

        var initial = host.CurrentCode;
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", initial);

        var rotated = host.RotateCode();
        Assert.NotEqual(initial, rotated);
        Assert.Equal(rotated, host.CurrentCode);

        await TestPorts.WaitUntilAsync(() => host.CurrentCode != rotated, 4000, "automatic code rotation");
        var current = host.CurrentCode;
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", current);
    }

    [Fact]
    public async Task HostStops_ActiveSessionIsClosed()
    {
        var port = TestPorts.GetFreeTcpPort();
        var (host, _, _, _, _, _, _) = await StartHostAsync(BaseOptions(port));

        var controller = new ControllerService();
        await using var _controller = controller;
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Closed += reason => closed.TrySetResult(reason);

        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "Banner Stop Test",
        });
        Assert.True(result.Success, result.ErrorMessage);
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "session active");

        await host.DisposeAsync();
        var reason = await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.False(controller.IsConnected);
    }

    [Fact]
    public async Task ControllerConnect_ValidatesInputsAndReportsUnreachableHost()
    {
        await using var controller = new ControllerService();

        var invalidId = await controller.ConnectAsync(new ControllerConnectRequest { Mode = ConnectionMode.Relay, Target = "abc", Secret = "ABCD-2345" });
        Assert.False(invalidId.Success);
        Assert.Equal(ControllerErrors.InvalidRequest, invalidId.ErrorCode);

        var badAddress = await controller.ConnectAsync(new ControllerConnectRequest { Mode = ConnectionMode.Direct, Target = "http://example.com", Secret = "ABCD-2345" });
        Assert.False(badAddress.Success);
        Assert.Equal(ControllerErrors.InvalidRequest, badAddress.ErrorCode);

        var missingSecret = await controller.ConnectAsync(new ControllerConnectRequest { Mode = ConnectionMode.Direct, Target = "127.0.0.1:47821", Secret = "   " });
        Assert.False(missingSecret.Success);
        Assert.Equal(HandshakeErrors.MissingCredentials, missingSecret.ErrorCode);

        var shortCode = await controller.ConnectAsync(new ControllerConnectRequest { Mode = ConnectionMode.Direct, Target = "127.0.0.1:47821", Secret = "ABCD" });
        Assert.False(shortCode.Success);
        Assert.Equal(HandshakeErrors.MissingCredentials, shortCode.ErrorCode);

        var badAuthMode = await controller.ConnectAsync(new ControllerConnectRequest { Mode = ConnectionMode.Direct, Target = "127.0.0.1:47821", Secret = "ABCD-2345", AuthMode = "magic" });
        Assert.False(badAuthMode.Success);
        Assert.Equal(ControllerErrors.InvalidRequest, badAuthMode.ErrorCode);

        // Nothing is listening on a freshly released port.
        var closedPort = TestPorts.GetFreeTcpPort();
        var unreachable = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{closedPort}",
            Secret = "ABCD-2345",
            ConnectTimeout = TimeSpan.FromSeconds(3),
        });
        Assert.False(unreachable.Success);
        Assert.Equal(ControllerErrors.ConnectFailed, unreachable.ErrorCode);
        Assert.False(controller.IsConnected);
    }

    [Fact]
    public async Task ControllerConnect_RelayServerUnreachable_ReturnsRelayUnreachable()
    {
        // Bind and release a port so nothing is listening there.
        var closedPort = TestPorts.GetFreeTcpPort();
        await using var controller = new ControllerService();
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Relay,
            Target = "123456789",
            Secret = "ABCD-2345",
            RelayUrl = $"ws://127.0.0.1:{closedPort}",
            ConnectTimeout = TimeSpan.FromSeconds(3),
        });

        Assert.False(result.Success);
        Assert.Equal(ControllerErrors.RelayUnreachable, result.ErrorCode);
    }

    [Fact]
    public void HostOptions_FromSettings_MapsAttendedAndUnattendedConfiguration()
    {
        var settings = AppSettings.CreateDefault();
        settings.DeviceId = "555666777";
        settings.DisplayName = "Desk PC";
        settings.UnattendedEnabled = true;
        settings.SetUnattendedPassword("a strong password");

        var options = HostOptions.FromSettings(settings);
        Assert.Equal("555666777", options.DeviceId);
        Assert.Equal("Desk PC", options.DisplayName);
        Assert.NotNull(options.UnattendedVerifier);
        Assert.True(Srp.VerifySecret(options.UnattendedVerifier!, Srp.DefaultIdentity, "a strong password"));
        Assert.Equal(settings.DirectPort, options.DirectPort);
        Assert.Equal(settings.DefaultJpegQuality, options.DefaultJpegQuality);

        settings.UnattendedEnabled = false;
        Assert.Null(HostOptions.FromSettings(settings).UnattendedVerifier);
    }

    [Fact]
    public async Task AttendedFailures_RotateOtpAfterThreeAttempts()
    {
        var port = TestPorts.GetFreeTcpPort();
        var (host, _, _, _, _, _, _) = await StartHostAsync(BaseOptions(port));
        await using var _host = host;
        var initialCode = host.CurrentCode;

        for (var i = 0; i < 3; i++)
        {
            await using var wrong = new ControllerService();
            var res = await wrong.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{port}",
                Secret = "WRONG234",
                AuthMode = ControlTypes.AuthCode,
            });
            Assert.False(res.Success);
            Assert.Equal(HandshakeErrors.AuthFailed, res.ErrorCode);
        }

        Assert.NotEqual(initialCode, host.CurrentCode);
    }
}
