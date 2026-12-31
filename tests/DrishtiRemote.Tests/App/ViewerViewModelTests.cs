using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;
using DrishtiRemote.Tests.Services;
using static DrishtiRemote.Tests.App.ViewModelTestHarness;

namespace DrishtiRemote.Tests.App;

/// <summary>Headless tests for <see cref="ViewerViewModel"/> over real loopback host/controller sessions.</summary>
public class ViewerViewModelTests
{
    private const string EmDash = "\u2014";
    private const string MiddleDot = "\u00B7";
    private const string Ellipsis = "\u2026";
    private const string Multiply = "\u00D7";

    private static AppSettings NewSettings()
    {
        var settings = AppSettings.CreateDefault();
        settings.EnableRelay = false;
        settings.EnableLanDiscovery = false;
        return settings;
    }

    private static byte[] Png(params byte[] tail) =>
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. tail];

    private static async Task<HostService> StartHostAsync(
        int port,
        string? receiveDirectory = null,
        FakeClipboard? clipboard = null,
        FakeScreenCapture? capture = null,
        FakeInputSink? input = null,
        bool shareAudio = false,
        Func<IAudioCapture?>? audioFactory = null)
    {
        return await ViewModelTestHarness.StartHostAsync(
            ViewModelTestHarness.DirectHostOptions(port, receiveDirectory, shareAudio: shareAudio),
            clipboard ?? new FakeClipboard { Text = "host-initial" },
            capture,
            input,
            audioFactory: audioFactory);
    }

    private static ViewerViewModel CreateAttached(
        ControllerService controller,
        Action<SessionHistoryEntry>? recordHistory = null,
        FakeClipboard? clipboard = null,
        AppSettings? settings = null,
        string? recordingsDirectory = null,
        FakeAudioPlayback? audioPlayback = null,
        Func<string?, Task<ReconnectAttemptResult>>? reconnectAction = null)
    {
        Assert.NotNull(controller.Info);
        return new ViewerViewModel(
            controller,
            controller.Info!,
            settings ?? NewSettings(),
            recordHistory ?? (_ => { }),
            clipboard ?? new FakeClipboard(),
            recordingsDirectory,
            audioPlayback,
            reconnectAction);
    }

    [Fact]
    public async Task Constructor_FormatsLabelsTitlesAndDisplays()
    {
        TestUiDispatcher.WaitReady();

        var history = new List<SessionHistoryEntry>();
        var info = new ControllerSessionInfo
        {
            HostName = "Office PC",
            Mode = ConnectionMode.Direct,
            AuthMode = ControlTypes.AuthCode,
            SupportsClipboard = true,
            SupportsFileTransfer = true,
            Displays =
            [
                new DisplayInfo { Index = 2, Name = "DISPLAY2", Width = 800, Height = 600, Primary = false },
                new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 1600, Height = 900, Primary = true },
            ],
        };

        await using var viewer = new ViewerViewModel(
            new ControllerService(),
            info,
            NewSettings(),
            entry => history.Add(entry),
            new FakeClipboard());

        Assert.Equal("Office PC", viewer.HostName);
        Assert.Equal("Direct connection", viewer.TransportLabel);
        Assert.Equal("One-time code", viewer.AuthLabel);
        Assert.Equal($"Drishti Remote {EmDash} Office PC", viewer.WindowTitle);
        Assert.Equal("Office PC", viewer.HeaderTitle);
        Assert.Equal($"Direct connection {MiddleDot} One-time code", viewer.HeaderSubtitle);
        Assert.False(viewer.IsViewOnly);

        Assert.Equal(2, viewer.Displays.Count);
        Assert.Equal(2, viewer.Displays[0].Index);
        Assert.Equal($"Display 1 {MiddleDot} 800{Multiply}600", viewer.Displays[0].Label);
        Assert.Equal(0, viewer.Displays[1].Index);
        Assert.Equal($"Primary display {MiddleDot} 1600{Multiply}900", viewer.Displays[1].Label);
        Assert.True(viewer.HasMultipleDisplays);
        Assert.Same(viewer.Displays[0], viewer.SelectedDisplay);

        Assert.Equal(new[] { "Balanced", "High quality", "Text & office", "Low bandwidth" }, viewer.PresetNames);
        Assert.Equal("Chat with Office PC", viewer.ChatTitle);
        Assert.Equal($"Waiting for video{Ellipsis}", viewer.StatsText);
        Assert.True(viewer.IsConnected);
        Assert.False(viewer.ShowOverlay);
        Assert.True(viewer.IsVideoVisible);
        Assert.True(viewer.IsToolbarVisible);
        Assert.True(viewer.SupportsFileTransfer);
        Assert.True(viewer.CanSendFile);
        Assert.False(viewer.IsSendingFile);
        Assert.False(viewer.CanCancelFileSend);
        Assert.False(viewer.IsFullscreen);
        Assert.False(viewer.IsChatOpen);
        Assert.False(viewer.HasNotice);
        Assert.False(viewer.HasIncomingFileOffer);
        Assert.Equal(string.Empty, viewer.IncomingFileOfferText);

        // Disposing twice is safe and records exactly one outgoing history entry.
        await viewer.DisposeAsync();
        await viewer.DisposeAsync();
        viewer.ShowFileError("late error");
        Assert.False(viewer.HasNotice);
        var entry = Assert.Single(history);
        Assert.Equal("outgoing", entry.Direction);
        Assert.Equal("Office PC", entry.PeerName);
        Assert.Equal("direct", entry.Mode);
        Assert.Equal(ControlTypes.AuthCode, entry.AuthMode);
        Assert.Equal("completed", entry.Outcome);
        Assert.True(entry.DurationSeconds >= 0);
    }

    [Fact]
    public async Task Constructor_RelayPasswordViewOnlyAndEmptyDisplayFallback()
    {
        TestUiDispatcher.WaitReady();

        var info = new ControllerSessionInfo
        {
            HostName = "Cloud PC",
            Mode = ConnectionMode.Relay,
            AuthMode = ControlTypes.AuthPassword,
            ViewOnly = true,
            SupportsClipboard = false,
            SupportsFileTransfer = false,
        };

        await using var viewer = new ViewerViewModel(
            new ControllerService(),
            info,
            NewSettings(),
            _ => { },
            new FakeClipboard());

        Assert.Equal("Relay connection", viewer.TransportLabel);
        Assert.Equal("Unattended password", viewer.AuthLabel);
        Assert.Equal($"Drishti Remote {EmDash} Cloud PC (view only)", viewer.WindowTitle);
        Assert.Equal($"Relay connection {MiddleDot} Unattended password {MiddleDot} View only", viewer.HeaderSubtitle);
        Assert.True(viewer.IsViewOnly);
        Assert.False(viewer.SupportsFileTransfer);
        Assert.False(viewer.CanSendFile);

        var display = Assert.Single(viewer.Displays);
        Assert.Equal(0, display.Index);
        Assert.Equal("Primary display", display.Label);
        Assert.False(viewer.HasMultipleDisplays);
    }

    [Fact]
    public async Task DisplaysChanged_RefreshesChoicesAndPreservesSelectedIndex()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        var capture = new FakeScreenCapture
        {
            Displays =
            [
                new DisplayInfo { Index = 0, Name = "DISPLAY1", X = 0, Y = 0, Width = 320, Height = 180, Primary = true },
                new DisplayInfo { Index = 1, Name = "DISPLAY2", X = 320, Y = 0, Width = 640, Height = 360, Primary = false },
            ],
        };
        await using var host = await StartHostAsync(port, capture: capture, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "Dynamic Display Viewer");
        await using var viewer = CreateAttached(controller);

        Assert.Equal(2, viewer.Displays.Count);
        viewer.SelectedDisplay = viewer.Displays[1];

        capture.Displays =
        [
            new DisplayInfo { Index = 0, Name = "DISPLAY1", X = 0, Y = 0, Width = 800, Height = 600, Primary = true },
            new DisplayInfo { Index = 1, Name = "DISPLAY2", X = 800, Y = 0, Width = 1024, Height = 768, Primary = false },
        ];

        await WaitUntilAsync(
            () => viewer.Displays.Count == 2 &&
                viewer.Displays[0].Label == $"Primary display {MiddleDot} 800{Multiply}600" &&
                viewer.Displays[1].Label == $"Display 2 {MiddleDot} 1024{Multiply}768",
            8_000,
            "viewer refreshed display choices");
        Assert.Equal(1, viewer.SelectedDisplay?.Index);
        Assert.Equal($"Display 2 {MiddleDot} 1024{Multiply}768", viewer.SelectedDisplay?.Label);
    }

    [Fact]
    public async Task Input_ForwardsMouseKeyboardAndTextWithMoveCoalescing()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        var input = new FakeInputSink();
        await using var host = await StartHostAsync(port, capture: new FakeScreenCapture(), input: input);
        await using var controller = await ConnectDirectAsync(host, port, "Input Viewer");
        await using var viewer = CreateAttached(controller);

        viewer.SendMouseMove(0.25, 0.75);
        await ViewModelTestHarness.WaitUntilAsync(
            () => input.Calls.OfType<MouseMoveCall>().Any(c => c.Nx == 0.25 && c.Ny == 0.75),
            what: "first mouse move forwarded");
        viewer.SendMouseMove(0.2501, 0.7501);
        await Task.Delay(150);
        Assert.Single(input.Calls.OfType<MouseMoveCall>());

        viewer.SendMouseMove(0.75, 0.25);
        await ViewModelTestHarness.WaitUntilAsync(
            () => input.Calls.OfType<MouseMoveCall>().Count() == 2,
            what: "second mouse move forwarded");

        viewer.SendMouseButton(MouseButtons.Left, true, 0.5, 0.5);
        viewer.SendMouseButton(MouseButtons.Left, false, 0.5, 0.5);
        await ViewModelTestHarness.WaitUntilAsync(
            () => input.Calls.OfType<MouseButtonCall>().Count() == 2,
            what: "mouse buttons forwarded");
        var clicks = input.Calls.OfType<MouseButtonCall>().ToArray();
        Assert.Equal(MouseButtons.Left, clicks[0].Button);
        Assert.True(clicks[0].Down);
        Assert.Equal(0.5, clicks[0].Nx);
        Assert.Equal(0.5, clicks[0].Ny);
        Assert.False(clicks[1].Down);

        // A button press resets move coalescing, so the previous coordinates are sent again.
        viewer.SendMouseMove(0.75, 0.25);
        await ViewModelTestHarness.WaitUntilAsync(
            () => input.Calls.OfType<MouseMoveCall>().Count() == 3,
            what: "move after button forwarded");

        viewer.SendMouseWheel(0);
        viewer.SendMouseWheel(120);
        await ViewModelTestHarness.WaitUntilAsync(
            () => input.Calls.OfType<MouseWheelCall>().Any(),
            what: "wheel forwarded");
        Assert.Equal(120, input.Calls.OfType<MouseWheelCall>().Single().Delta);

        viewer.SendKey(0x41, true, false);
        viewer.SendKey(0x41, false, true);
        await ViewModelTestHarness.WaitUntilAsync(
            () => input.Calls.OfType<KeyCall>().Count() == 2,
            what: "keys forwarded");
        var keys = input.Calls.OfType<KeyCall>().ToArray();
        Assert.Equal((0x41, true, false), (keys[0].VirtualKey, keys[0].Down, keys[0].Extended));
        Assert.Equal((0x41, false, true), (keys[1].VirtualKey, keys[1].Down, keys[1].Extended));

        viewer.SendText(string.Empty);
        viewer.SendText("hello \u2713");
        await ViewModelTestHarness.WaitUntilAsync(
            () => input.Calls.OfType<TextCall>().Any(t => t.Text == "hello \u2713"),
            what: "text forwarded");
        Assert.Single(input.Calls.OfType<TextCall>());

        // Input is ignored once the session has ended.
        await controller.DisconnectAsync();
        await ViewModelTestHarness.WaitUntilAsync(() => viewer.ShowOverlay, what: "viewer overlay");
        Assert.False(viewer.IsConnected);
        var callsBefore = input.Calls.Count;
        viewer.SendMouseMove(0.1, 0.2);
        viewer.SendMouseButton(MouseButtons.Left, true, 0.1, 0.2);
        viewer.SendMouseWheel(120);
        viewer.SendKey(0x41, true, false);
        viewer.SendText("ignored");
        await Task.Delay(150);
        Assert.Equal(callsBefore, input.Calls.Count);
    }

    [Fact]
    public async Task StreamPresets_ApplyQualityFpsAndScale()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        var capture = new FakeScreenCapture();
        await using var host = await StartHostAsync(port, capture: capture, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "Preset Viewer");
        var frames = new ConcurrentQueue<VideoFramePacket>();
        controller.VideoFrameReceived += frame => frames.Enqueue(frame);

        var settings = NewSettings();
        settings.DefaultJpegQuality = 65;
        settings.DefaultMaxFps = 12;
        settings.DefaultScale = 0.5;
        await using var viewer = CreateAttached(controller, settings: settings);

        viewer.Start();
        await ViewModelTestHarness.WaitUntilAsync(
            () => capture.LastQuality == 65 && Math.Abs(capture.LastScale - 0.5) < 0.001,
            what: "startup stream settings applied");
        await ViewModelTestHarness.WaitUntilAsync(
            () => frames.Any(f => f.Width == 160 && f.Height == 90),
            what: "frame scaled to 50%");

        viewer.SelectedPreset = "High quality";
        await ViewModelTestHarness.WaitUntilAsync(
            () => capture.LastQuality == 90 && Math.Abs(capture.LastScale - 1.0) < 0.001,
            what: "high quality preset applied");

        viewer.SelectedPreset = "Text & office";
        await ViewModelTestHarness.WaitUntilAsync(
            () => capture.LastQuality == 82 && Math.Abs(capture.LastScale - 1.0) < 0.001,
            what: "text preset applied");

        viewer.SelectedPreset = "Low bandwidth";
        await ViewModelTestHarness.WaitUntilAsync(
            () => capture.LastQuality == 45 && Math.Abs(capture.LastScale - 0.75) < 0.001,
            what: "low bandwidth preset applied");
        await ViewModelTestHarness.WaitUntilAsync(
            () => frames.Any(f => f.Width == 240 && f.Height == 135),
            what: "frame scaled to 75%");

        // Unknown preset names are ignored without closing the session.
        viewer.SelectedPreset = "Not a preset";
        Assert.True(viewer.IsConnected);
        Assert.Equal("Not a preset", viewer.SelectedPreset);
    }

    [Fact]
    public async Task Displays_SelectingSecondDisplayStreamsAndInjectsOnThatDisplay()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        var capture = new FakeScreenCapture
        {
            Displays =
            [
                new DisplayInfo { Index = 0, Name = "DISPLAY1", X = 0, Y = 0, Width = 320, Height = 180, Primary = true },
                new DisplayInfo { Index = 1, Name = "DISPLAY2", X = 320, Y = 0, Width = 640, Height = 360, Primary = false },
            ],
        };
        var input = new FakeInputSink();
        await using var host = await StartHostAsync(port, capture: capture, input: input, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "Multi Viewer");
        var frames = new ConcurrentQueue<VideoFramePacket>();
        controller.VideoFrameReceived += frame => frames.Enqueue(frame);
        await using var viewer = CreateAttached(controller);

        Assert.True(viewer.HasMultipleDisplays);
        Assert.Equal($"Primary display {MiddleDot} 320{Multiply}180", viewer.Displays[0].Label);
        Assert.Equal($"Display 2 {MiddleDot} 640{Multiply}360", viewer.Displays[1].Label);
        Assert.Same(viewer.Displays[0], viewer.SelectedDisplay);
        Assert.Equal(1, viewer.Displays[1].Index);

        viewer.SelectedDisplay = viewer.Displays[1];
        Assert.Same(viewer.Displays[1], viewer.SelectedDisplay);
        await ViewModelTestHarness.WaitUntilAsync(
            () => frames.Any(f => f.Width == 640 && f.Height == 360),
            what: "second display frame streamed");

        viewer.SendMouseButton(MouseButtons.Left, true, 0.5, 0.5);
        await ViewModelTestHarness.WaitUntilAsync(
            () => input.Calls.OfType<MouseButtonCall>().Any(),
            what: "button injected on second display");
        var button = input.Calls.OfType<MouseButtonCall>().Last();
        Assert.Equal(1, button.Display.Index);
        Assert.Equal("DISPLAY2", button.Display.Name);

        viewer.SendMouseMove(0.2, 0.3);
        await ViewModelTestHarness.WaitUntilAsync(
            () => input.Calls.OfType<MouseMoveCall>().Any(),
            what: "move injected on second display");
        Assert.Equal("DISPLAY2", input.Calls.OfType<MouseMoveCall>().Last().Display.Name);
    }

    [Fact]
    public async Task Clipboard_HostUpdatesReachViewerClipboardWithNotices()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-clipboard-host");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var hostClipboard = new FakeClipboard { Text = "host-initial" };
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, hostClipboard);
            await using var controller = await ConnectDirectAsync(host, port, "Clipboard Viewer", controllerReceive);
            await ViewModelTestHarness.WaitForSessionAsync(host, "Clipboard Viewer");
            // Let the host clipboard loop capture its initial snapshot before changing the clipboard.
            await Task.Delay(800);

            var viewerClipboard = new FakeClipboard();
            await using var viewer = CreateAttached(controller, clipboard: viewerClipboard);
            viewer.Start();

            await ViewModelTestHarness.WaitUntilAsync(
                () => viewerClipboard.Text == "host-initial",
                what: "initial clipboard request answered");
            Assert.Equal(1, viewerClipboard.SetTextCalls);

            hostClipboard.Text = "from-host";
            await ViewModelTestHarness.WaitUntilAsync(
                () => viewerClipboard.Text == "from-host",
                6000,
                "host text pushed to viewer");
            Assert.Equal(2, viewerClipboard.SetTextCalls);

            var png = Png(1, 2, 3, 4);
            hostClipboard.ImagePng = png;
            await ViewModelTestHarness.WaitUntilAsync(
                () => viewerClipboard.ImagePng is { } image && image.SequenceEqual(png),
                6000,
                "host image pushed to viewer");
            Assert.Equal(1, viewerClipboard.SetImageCalls);
            Assert.Null(viewerClipboard.Text);

            var alpha = Path.Combine(source, "alpha.txt");
            var beta = Path.Combine(source, "beta.bin");
            await File.WriteAllTextAsync(alpha, "alpha content");
            var betaBytes = new byte[70_000];
            new Random(321).NextBytes(betaBytes);
            await File.WriteAllBytesAsync(beta, betaBytes);

            hostClipboard.Files = [alpha, beta];
            await ViewModelTestHarness.WaitUntilAsync(
                () => viewerClipboard.Files.Count == 2,
                10_000,
                "host copied files applied to viewer clipboard");
            Assert.Equal(1, viewerClipboard.SetFilesCalls);
            var expectedRoot = Path.GetFullPath(controllerReceive) + Path.DirectorySeparatorChar;
            Assert.All(
                viewerClipboard.Files,
                path => Assert.StartsWith(expectedRoot, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
            await ViewModelTestHarness.WaitUntilAsync(
                () => viewer.NoticeText == "Clipboard files received: 2",
                what: "clipboard files notice");

            var savedByName = viewerClipboard.Files.ToDictionary(
                path => Path.GetFileName(path) ?? string.Empty,
                path => path,
                StringComparer.OrdinalIgnoreCase);
            Assert.Equal("alpha content", await File.ReadAllTextAsync(savedByName["alpha.txt"]));
            Assert.Equal(betaBytes, await File.ReadAllBytesAsync(savedByName["beta.bin"]));

            var gamma = Path.Combine(source, "gamma.txt");
            await File.WriteAllTextAsync(gamma, "gamma content");
            hostClipboard.Files = [gamma];
            await ViewModelTestHarness.WaitUntilAsync(
                () => viewerClipboard.Files.Count == 1,
                8000,
                "single host copied file applied");
            await ViewModelTestHarness.WaitUntilAsync(
                () => viewer.NoticeText == "Clipboard file received: gamma.txt",
                what: "single clipboard file notice");
            Assert.Equal(2, viewerClipboard.SetFilesCalls);
            Assert.Equal("gamma content", await File.ReadAllTextAsync(viewerClipboard.Files[0]));
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task Clipboard_ViewerChangesReachHostWithoutEcho()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-clipboard-send");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var hostClipboard = new FakeClipboard();
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, hostClipboard);
            await using var controller = await ConnectDirectAsync(host, port, "Clipboard Sender", controllerReceive);
            await ViewModelTestHarness.WaitForSessionAsync(host, "Clipboard Sender");
            await Task.Delay(800);

            var viewerClipboard = new FakeClipboard { Text = "local-initial" };
            await using var viewer = CreateAttached(controller, clipboard: viewerClipboard);
            viewer.Start();
            await Task.Delay(150);
            Assert.Null(hostClipboard.Text);
            Assert.Equal(0, viewerClipboard.SetTextCalls);

            viewerClipboard.Text = "from-viewer";
            viewer.PollClipboardNow();
            await ViewModelTestHarness.WaitUntilAsync(
                () => hostClipboard.Text == "from-viewer",
                6000,
                "viewer text applied on host");
            Assert.Equal(1, hostClipboard.SetTextCalls);

            var png = Png(7, 8, 9);
            viewerClipboard.ImagePng = png;
            viewer.PollClipboardNow();
            await ViewModelTestHarness.WaitUntilAsync(
                () => hostClipboard.ImagePng is { } image && image.SequenceEqual(png),
                6000,
                "viewer image applied on host");
            Assert.Equal(1, hostClipboard.SetImageCalls);
            Assert.Equal(1, hostClipboard.SetTextCalls);
            Assert.Null(hostClipboard.Text);

            var gamma = Path.Combine(source, "gamma.txt");
            var delta = Path.Combine(source, "delta.bin");
            var gammaBytes = System.Text.Encoding.UTF8.GetBytes("gamma content");
            var deltaBytes = new byte[80_000];
            new Random(654).NextBytes(deltaBytes);
            await File.WriteAllBytesAsync(gamma, gammaBytes);
            await File.WriteAllBytesAsync(delta, deltaBytes);

            viewerClipboard.Files = [gamma, delta];
            viewer.PollClipboardNow();
            await ViewModelTestHarness.WaitUntilAsync(
                () => hostClipboard.Files.Count == 2,
                10_000,
                "viewer copied files applied on host clipboard");
            Assert.Equal(1, hostClipboard.SetFilesCalls);
            var expectedRoot = Path.GetFullPath(hostReceive) + Path.DirectorySeparatorChar;
            Assert.All(
                hostClipboard.Files,
                path => Assert.StartsWith(expectedRoot, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
            var hostByName = hostClipboard.Files.ToDictionary(
                path => Path.GetFileName(path) ?? string.Empty,
                path => path,
                StringComparer.OrdinalIgnoreCase);
            Assert.Equal(gammaBytes, await File.ReadAllBytesAsync(hostByName["gamma.txt"]));
            Assert.Equal(deltaBytes, await File.ReadAllBytesAsync(hostByName["delta.bin"]));
            Assert.Null(hostClipboard.ImagePng);
            Assert.Null(hostClipboard.Text);

            // Nothing that came from the viewer may bounce back into the viewer's clipboard.
            await Task.Delay(1700);
            Assert.Equal(0, viewerClipboard.SetTextCalls);
            Assert.Equal(0, viewerClipboard.SetImageCalls);
            Assert.Equal(0, viewerClipboard.SetFilesCalls);
            Assert.Equal(1, hostClipboard.SetTextCalls);
            Assert.Equal(1, hostClipboard.SetImageCalls);
            Assert.Equal(1, hostClipboard.SetFilesCalls);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task Clipboard_EchoWindowAndAppliedSignaturesSuppressLoops()
    {
        TestUiDispatcher.WaitReady();

        var hostClipboard = new FakeClipboard { Text = "h1" };
        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: hostClipboard);
        await using var controller = await ConnectDirectAsync(host, port, "Echo Viewer");
        await ViewModelTestHarness.WaitForSessionAsync(host, "Echo Viewer");
        await Task.Delay(800);

        var viewerClipboard = new FakeClipboard();
        await using var viewer = CreateAttached(controller, clipboard: viewerClipboard);
        viewer.Start();
        await ViewModelTestHarness.WaitUntilAsync(
            () => viewerClipboard.Text == "h1",
            what: "initial host clipboard applied");
        Assert.Equal(1, viewerClipboard.SetTextCalls);

        // Local edits right after a host update are held back by the short echo window.
        viewerClipboard.Text = "edited";
        viewer.PollClipboardNow();
        await Task.Delay(250);
        Assert.Equal("h1", hostClipboard.Text);

        await Task.Delay(1100);
        viewer.PollClipboardNow();
        await ViewModelTestHarness.WaitUntilAsync(
            () => hostClipboard.Text == "edited",
            6000,
            "delayed local edit forwarded to host");
        Assert.Equal(1, hostClipboard.SetTextCalls);

        // Copying content that the host sent earlier must not be sent back as an echo.
        await Task.Delay(1300);
        viewerClipboard.Text = "h1";
        viewer.PollClipboardNow();
        await Task.Delay(250);
        Assert.Equal("edited", hostClipboard.Text);
        Assert.Equal(1, hostClipboard.SetTextCalls);
    }

    [Fact]
    public async Task Clipboard_CopyDiagnosticsStaysLocal()
    {
        TestUiDispatcher.WaitReady();

        var hostClipboard = new FakeClipboard { Text = "host-initial" };
        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: hostClipboard);
        await using var controller = await ConnectDirectAsync(host, port, "Diagnostics Viewer");
        await ViewModelTestHarness.WaitForSessionAsync(host, "Diagnostics Viewer");

        var viewerClipboard = new FakeClipboard();
        await using var viewer = CreateAttached(controller, clipboard: viewerClipboard);
        viewer.CopyDiagnostics();

        Assert.Equal("Diagnostics copied to clipboard.", viewer.NoticeText);
        Assert.Equal(1, viewerClipboard.SetTextCalls);
        var text = viewerClipboard.Text;
        Assert.NotNull(text);
        Assert.Contains("Drishti Remote session diagnostics", text);
        Assert.Contains("Status: Connected", text);
        Assert.Contains("Host: Test Host", text);
        Assert.Contains("Transport: Direct connection", text);
        Assert.Contains("Authentication: One-time code", text);

        // Even after the echo window passes, the diagnostics copy is not synced to the host.
        await Task.Delay(1350);
        viewer.PollClipboardNow();
        await Task.Delay(200);
        Assert.Equal("host-initial", hostClipboard.Text);
        Assert.Equal(0, hostClipboard.SetTextCalls);
    }

    [Fact]
    public async Task Clipboard_ViewOnlySessionIgnoresClipboardBothWays()
    {
        TestUiDispatcher.WaitReady();

        var hostClipboard = new FakeClipboard { Text = "host-initial" };
        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: hostClipboard);
        await using var controller = await ConnectDirectAsync(host, port, "ViewOnly Clipboard", viewOnly: true);
        await ViewModelTestHarness.WaitForSessionAsync(host, "ViewOnly Clipboard");
        await Task.Delay(800);

        var viewerClipboard = new FakeClipboard { Text = "viewer-local" };
        await using var viewer = CreateAttached(controller, clipboard: viewerClipboard);
        Assert.True(viewer.IsViewOnly);

        viewer.Start();
        viewerClipboard.Text = "viewer-changed";
        viewer.PollClipboardNow();
        hostClipboard.Text = "host-changed";
        await Task.Delay(1600);

        Assert.Equal("host-changed", hostClipboard.Text);
        Assert.Equal(0, hostClipboard.SetTextCalls);
        Assert.Equal("viewer-changed", viewerClipboard.Text);
        Assert.Equal(0, viewerClipboard.SetTextCalls);
    }

    [Fact]
    public async Task Clipboard_HostReceiveFolderErrorShowsSyncErrorNotice()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-clipboard-error");
        var blockedHostReceive = Path.Combine(root, "host-received-not-a-folder");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            // The host receive folder path is a file, so host file creation fails deterministically.
            await File.WriteAllTextAsync(blockedHostReceive, "not a directory");
            var copied = Path.Combine(source, "copied.txt");
            await File.WriteAllTextAsync(copied, "copied content");

            var hostClipboard = new FakeClipboard();
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, blockedHostReceive, hostClipboard);
            await using var controller = await ConnectDirectAsync(host, port, "Clipboard Error Viewer");
            await ViewModelTestHarness.WaitForSessionAsync(host, "Clipboard Error Viewer");
            await Task.Delay(800);

            var viewerClipboard = new FakeClipboard { Files = [copied] };
            await using var viewer = CreateAttached(controller, clipboard: viewerClipboard);
            viewer.PollClipboardNow();

            await ViewModelTestHarness.WaitUntilAsync(
                () => viewer.NoticeText.StartsWith("Clipboard files not synced: ", StringComparison.Ordinal),
                6000,
                "clipboard file sync error notice");
            Assert.Contains("could not create the file", viewer.NoticeText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, hostClipboard.SetFilesCalls);
            Assert.Equal(new[] { copied }, viewerClipboard.Files);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task SendFiles_SingleMultiplePartialAndAllFailedNotices()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-send-files");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "File Viewer", controllerReceive);
            await ViewModelTestHarness.WaitForSessionAsync(host, "File Viewer");
            await using var viewer = CreateAttached(controller);

            Assert.True(viewer.SupportsFileTransfer);
            Assert.True(viewer.CanSendFile);
            Assert.False(viewer.IsSendingFile);
            Assert.False(viewer.CanCancelFileSend);

            var payload = new byte[150_000];
            new Random(11).NextBytes(payload);
            var one = Path.Combine(source, "one.bin");
            await File.WriteAllBytesAsync(one, payload);

            await viewer.SendFilesAsync([one]);
            Assert.Equal("File sent: one.bin", viewer.NoticeText);
            Assert.False(viewer.IsSendingFile);
            Assert.True(viewer.CanSendFile);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(hostReceive, "one.bin")));

            var second = Path.Combine(source, "second.txt");
            await File.WriteAllTextAsync(second, "second");
            await viewer.SendFileAsync(second);
            Assert.Equal("File sent: second.txt", viewer.NoticeText);
            Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(hostReceive, "second.txt")));

            var third = Path.Combine(source, "third.txt");
            await File.WriteAllTextAsync(third, "third");
            await viewer.SendFilesAsync([second, third]);
            Assert.Equal("Sent 2 files.", viewer.NoticeText);
            Assert.True(File.Exists(Path.Combine(hostReceive, "second (1).txt")));
            Assert.True(File.Exists(Path.Combine(hostReceive, "third.txt")));

            var fourth = Path.Combine(source, "fourth.txt");
            await File.WriteAllTextAsync(fourth, "fourth");
            var missing = Path.Combine(source, "missing.bin");
            await viewer.SendFilesAsync([fourth, missing]);
            Assert.Equal("Sent 1 of 2 files; 1 failed.", viewer.NoticeText);
            Assert.True(File.Exists(Path.Combine(hostReceive, "fourth.txt")));

            await viewer.SendFilesAsync([missing]);
            Assert.Equal("File not sent: missing.bin: The file no longer exists.", viewer.NoticeText);

            viewer.ShowFileError("oops");
            Assert.Equal("File not sent: oops", viewer.NoticeText);
            await viewer.SendFilesAsync([]);
            Assert.Equal("File not sent: oops", viewer.NoticeText);
            Assert.False(viewer.IsSendingFile);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task SendFiles_CancelBeforeStartAndMidQueue()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-cancel-files");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Cancel Viewer", controllerReceive);
            await ViewModelTestHarness.WaitForSessionAsync(host, "Cancel Viewer");
            await using var viewer = CreateAttached(controller);

            var big = Path.Combine(source, "big.bin");
            var bigBytes = new byte[4 * 1024 * 1024];
            new Random(77).NextBytes(bigBytes);
            await File.WriteAllBytesAsync(big, bigBytes);

            var sendTask = viewer.SendFilesAsync([big]);
            Assert.True(viewer.IsSendingFile);
            Assert.True(viewer.IsFilePanelOpen);
            Assert.False(viewer.CanSendFile);
            Assert.True(viewer.CanCancelFileSend);
            viewer.CancelFileSend();
            await sendTask;
            Assert.Equal("File send canceled.", viewer.NoticeText);
            Assert.False(viewer.IsSendingFile);
            Assert.True(viewer.CanSendFile);
            Assert.False(viewer.CanCancelFileSend);
            Assert.True(viewer.CanRetryFileSend);
            Assert.True(viewer.CanDismissFileSend);
            Assert.False(viewer.HasOutgoingFileProgress);
            Assert.False(viewer.HasAnyFileProgress);
            Assert.Contains(viewer.FileHistory, h => h.Direction == "Sent" && h.FileName == "big.bin" && h.Status == "Canceled");
            Assert.Equal("Files (1)", viewer.FilesButtonText);
            Assert.False(File.Exists(Path.Combine(hostReceive, "big.bin")));

            viewer.DismissFileSend();
            Assert.False(viewer.CanRetryFileSend);
            Assert.False(viewer.CanDismissFileSend);
            Assert.Equal(string.Empty, viewer.NoticeText);
            Assert.False(viewer.HasNotice);

            var first = Path.Combine(source, "first.txt");
            await File.WriteAllTextAsync(first, "first");
            var second = Path.Combine(source, "second.bin");
            var secondBytes = new byte[32 * 1024 * 1024];
            new Random(88).NextBytes(secondBytes);
            await File.WriteAllBytesAsync(second, secondBytes);

            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(ViewerViewModel.NoticeText) &&
                    (viewer.NoticeText?.Contains("second.bin", StringComparison.Ordinal) ?? false))
                {
                    secondStarted.TrySetResult();
                }
            }

            viewer.PropertyChanged += OnChanged;
            Task queueTask;
            try
            {
                // Run off the test thread so continuations never wait on the test's sync context.
                queueTask = Task.Run(() => viewer.SendFilesAsync([first, second]));
                await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                viewer.CancelFileSend();
                await queueTask;
            }
            finally
            {
                viewer.PropertyChanged -= OnChanged;
            }

            Assert.Equal("File send canceled after 1 of 2 files.", viewer.NoticeText);
            Assert.True(File.Exists(Path.Combine(hostReceive, "first.txt")));
            Assert.False(File.Exists(Path.Combine(hostReceive, "second.bin")));
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task ViewOnlySession_SuppressesInputClipboardAndFileSends()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-viewonly");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var file = Path.Combine(source, "blocked.txt");
            await File.WriteAllTextAsync(file, "blocked");
            var hostClipboard = new FakeClipboard { Text = "host-initial" };
            var input = new FakeInputSink();
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, hostClipboard, input: input);
            await using var controller = await ConnectDirectAsync(host, port, "ViewOnly Viewer", controllerReceive, viewOnly: true);
            await ViewModelTestHarness.WaitForSessionAsync(host, "ViewOnly Viewer");
            await Task.Delay(800);

            var viewerClipboard = new FakeClipboard { Text = "viewer-local" };
            await using var viewer = CreateAttached(controller, clipboard: viewerClipboard);
            Assert.True(viewer.IsViewOnly);
            Assert.False(viewer.SupportsFileTransfer);
            Assert.False(viewer.CanSendFile);

            viewer.Start();
            viewer.SendMouseMove(0.5, 0.5);
            viewer.SendMouseButton(MouseButtons.Left, true, 0.5, 0.5);
            viewer.SendMouseWheel(120);
            viewer.SendKey(0x41, true, false);
            viewer.SendText("blocked");
            viewerClipboard.Text = "viewer-changed";
            viewer.PollClipboardNow();
            await viewer.SendFilesAsync([file]);
            await Task.Delay(250);

            Assert.Empty(input.Calls);
            Assert.Equal("host-initial", hostClipboard.Text);
            Assert.Equal(0, hostClipboard.SetTextCalls);
            Assert.Equal("viewer-changed", viewerClipboard.Text);
            Assert.False(viewer.IsSendingFile);
            Assert.True(!Directory.Exists(controllerReceive) || Directory.GetFiles(controllerReceive, "*", SearchOption.AllDirectories).Length == 0);
            Assert.True(!Directory.Exists(hostReceive) || Directory.GetFiles(hostReceive, "*", SearchOption.AllDirectories).Length == 0);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task HostFileOffer_AcceptReceivesFileAndShowsProgressAndNotice()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-offer-accept");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Offer Viewer", controllerReceive);
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Offer Viewer");
            await using var viewer = CreateAttached(controller);

            var payload = new byte[200_000];
            new Random(123).NextBytes(payload);
            var sourcePath = Path.Combine(source, "payload.bin");
            await File.WriteAllBytesAsync(sourcePath, payload);

            var notices = new ConcurrentQueue<string>();
            viewer.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ViewerViewModel.NoticeText) && !string.IsNullOrEmpty(viewer.NoticeText))
                {
                    notices.Enqueue(viewer.NoticeText);
                }
            };

            var sendTask = host.SendFileAsync(sessionId, sourcePath);
            await ViewModelTestHarness.WaitUntilAsync(() => viewer.HasIncomingFileOffer, what: "offer prompt shown");
            Assert.Equal($"payload.bin {MiddleDot} {SessionDiagnostics.FormatBytes(payload.Length)}", viewer.IncomingFileOfferText);

            viewer.AcceptIncomingFileOffer();
            Assert.False(viewer.HasIncomingFileOffer);
            Assert.Equal($"Receiving payload.bin{Ellipsis}", viewer.NoticeText);
            Assert.True(viewer.HasIncomingFileProgress);
            Assert.True(viewer.HasAnyFileProgress);
            Assert.Equal(0, viewer.IncomingFileProgressPercent);

            var result = await sendTask;
            Assert.True(result.Success, result.ErrorMessage);
            await ViewModelTestHarness.WaitUntilAsync(
                () => viewer.NoticeText == "File received: payload.bin",
                what: "file received notice");
            Assert.False(viewer.HasIncomingFileProgress);
            Assert.False(viewer.HasAnyFileProgress);
            Assert.Contains(viewer.FileHistory, h => h.Direction == "Received" && h.FileName == "payload.bin" && h.Status == "Received");
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(controllerReceive, "payload.bin")));
            Assert.Contains($"Receiving payload.bin{Ellipsis}", notices);
            Assert.Contains(notices, n => n.StartsWith($"Receiving payload.bin {MiddleDot} ", StringComparison.Ordinal));
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task HostFileOffer_AutoAcceptForSessionSkipsPromptForSubsequentFiles()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-offer-auto");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Auto Viewer", controllerReceive);
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Auto Viewer");
            await using var viewer = CreateAttached(controller);
            viewer.AutoAcceptIncomingFileForSession = true;

            var firstPath = Path.Combine(source, "first.bin");
            var secondPath = Path.Combine(source, "second.bin");
            await File.WriteAllBytesAsync(firstPath, new byte[64_000]);
            await File.WriteAllBytesAsync(secondPath, new byte[96_000]);

            var first = await host.SendFileAsync(sessionId, firstPath);
            Assert.True(first.Success, first.ErrorMessage);
            Assert.False(viewer.HasIncomingFileOffer);

            var second = await host.SendFileAsync(sessionId, secondPath);
            Assert.True(second.Success, second.ErrorMessage);
            Assert.False(viewer.HasIncomingFileOffer);
            Assert.True(File.Exists(Path.Combine(controllerReceive, "first.bin")));
            Assert.True(File.Exists(Path.Combine(controllerReceive, "second.bin")));
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task Reconnect_AuthFailureAsksForCurrentSecretAndRetries()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-reconnect-auth");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var secrets = new List<string?>();
        var closes = 0;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Reconnect Viewer", controllerReceive);
            await using var viewer = CreateAttached(
                controller,
                reconnectAction: secret =>
                {
                    secrets.Add(secret);
                    return Task.FromResult(secrets.Count == 1
                        ? ReconnectAttemptResult.Fail("Authentication failed.", authenticationFailed: true)
                        : ReconnectAttemptResult.Ok);
                });
            viewer.CloseRequested += () => closes++;

            await controller.DisconnectAsync();
            await ViewModelTestHarness.WaitUntilAsync(
                () => !viewer.IsConnected && viewer.ShowOverlay,
                what: "viewer closed overlay");

            await viewer.ReconnectAsync();
            Assert.Single(secrets);
            Assert.Null(secrets[0]);
            Assert.True(viewer.HasReconnectSecretPrompt);
            Assert.True(viewer.UsesReconnectCode);
            Assert.False(viewer.IsReconnectSecretPassword);
            Assert.Contains("authentication failed", viewer.OverlayMessage, StringComparison.OrdinalIgnoreCase);

            // An empty secret keeps the prompt open without starting another connection attempt.
            await viewer.ReconnectAsync();
            Assert.Single(secrets);
            Assert.Contains("Enter the current one-time code", viewer.OverlayMessage);

            viewer.ReconnectSecretInput = "12345678";
            Assert.Equal("1234-5678", viewer.ReconnectSecretInput);
            await viewer.ReconnectAsync();
            Assert.Equal(2, secrets.Count);
            Assert.Equal("1234-5678", secrets[1]);
            Assert.Equal(1, closes);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task HostFileOffer_DeclineRejectsTransfer()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-offer-decline");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Decline Viewer", controllerReceive);
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Decline Viewer");
            await using var viewer = CreateAttached(controller);

            var sourcePath = Path.Combine(source, "declined.bin");
            await File.WriteAllBytesAsync(sourcePath, new byte[4096]);

            var sendTask = host.SendFileAsync(sessionId, sourcePath);
            await ViewModelTestHarness.WaitUntilAsync(() => viewer.HasIncomingFileOffer, what: "offer prompt shown");
            viewer.DeclineIncomingFileOffer();

            Assert.False(viewer.HasIncomingFileOffer);
            Assert.Equal("File transfer declined.", viewer.NoticeText);
            var result = await sendTask;
            Assert.False(result.Success);
            Assert.Contains("declined", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await Task.Delay(100);
            Assert.True(!Directory.Exists(controllerReceive) || Directory.GetFiles(controllerReceive, "*", SearchOption.AllDirectories).Length == 0);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task HostFileOffer_ResumableTransferShowsResumePercentAndCompletes()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-offer-resume");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var payload = new byte[200_000];
            new Random(321).NextBytes(payload);
            var sourcePath = Path.Combine(source, "resume.bin");
            await File.WriteAllBytesAsync(sourcePath, payload);
            const int prefixLength = 70_000;
            var resumeKey = await FileTransferRules.ComputeResumeKeyAsync(sourcePath);
            var partialPath = FileTransferRules.GetPartialPath(controllerReceive, resumeKey);
            Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
            await File.WriteAllBytesAsync(partialPath, payload[..prefixLength]);

            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Resume Viewer", controllerReceive);
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Resume Viewer");
            await using var viewer = CreateAttached(controller);

            var notices = new ConcurrentQueue<string>();
            viewer.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ViewerViewModel.NoticeText) && !string.IsNullOrEmpty(viewer.NoticeText))
                {
                    notices.Enqueue(viewer.NoticeText);
                }
            };

            var sendTask = host.SendFileAsync(sessionId, sourcePath);
            await ViewModelTestHarness.WaitUntilAsync(() => viewer.HasIncomingFileOffer, what: "resume offer prompt shown");
            Assert.Equal(
                $"resume.bin {MiddleDot} {SessionDiagnostics.FormatBytes(payload.Length)} {MiddleDot} resume at 35%",
                viewer.IncomingFileOfferText);

            viewer.AcceptIncomingFileOffer();
            var result = await sendTask;
            Assert.True(result.Success, result.ErrorMessage);
            Assert.True(result.Resumed);
            Assert.Equal("resume.bin", result.SavedFileName);
            await ViewModelTestHarness.WaitUntilAsync(
                () => viewer.NoticeText == "File received (resumed): resume.bin",
                what: "resumed file received notice");
            Assert.False(viewer.HasIncomingFileProgress);
            Assert.Contains(viewer.FileHistory, h => h.FileName == "resume.bin" && h.Status == "Received (resumed)");
            Assert.Contains(notices, n => n.StartsWith($"Resuming resume.bin {MiddleDot} ", StringComparison.Ordinal));
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(controllerReceive, "resume.bin")));
            Assert.False(File.Exists(partialPath));
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task HostFileOffer_ViewOnlySessionIsRejectedAndIgnored()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-offer-viewonly");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var sourcePath = Path.Combine(source, "blocked.bin");
            await File.WriteAllBytesAsync(sourcePath, new byte[1024]);

            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "ViewOnly Offer", controllerReceive, viewOnly: true);
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "ViewOnly Offer");
            await using var viewer = CreateAttached(controller);
            Assert.True(viewer.IsViewOnly);
            Assert.False(viewer.CanSendFile);

            var result = await host.SendFileAsync(sessionId, sourcePath);
            Assert.False(result.Success);
            Assert.Contains("view-only", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await Task.Delay(150);
            Assert.False(viewer.HasIncomingFileOffer);
            Assert.True(!Directory.Exists(controllerReceive) || Directory.GetFiles(controllerReceive, "*", SearchOption.AllDirectories).Length == 0);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task Chat_SendsValidatesReceivesAndTracksUnread()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "Chat Viewer");
        var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Chat Viewer");
        await using var viewer = CreateAttached(controller);

        Assert.Equal("Chat with Test Host", viewer.ChatTitle);
        Assert.Equal("Chat", viewer.ChatButtonText);
        Assert.Equal(0, viewer.ChatUnreadCount);
        Assert.False(viewer.HasUnreadChat);
        Assert.False(viewer.IsChatOpen);
        Assert.False(viewer.IsChatPanelVisible);
        Assert.False(viewer.HasChatLines);
        Assert.True(viewer.NoChatLines);
        Assert.False(viewer.CanSendChat);
        Assert.False(viewer.HasChatStatus);
        Assert.Equal(string.Empty, viewer.ChatStatusText);
        Assert.False(viewer.SendChatCommand.CanExecute(null));

        viewer.ChatInput = "   ";
        await viewer.SendChatAsync();
        Assert.Equal("Enter a message to send.", viewer.ChatStatusText);
        Assert.True(viewer.HasChatStatus);
        Assert.False(viewer.CanSendChat);

        viewer.ChatInput = "hello";
        Assert.False(viewer.HasChatStatus);
        Assert.Equal(string.Empty, viewer.ChatStatusText);
        Assert.True(viewer.CanSendChat);
        Assert.True(viewer.SendChatCommand.CanExecute(null));
        await ViewModelTestHarness.RunAsync(viewer.SendChatCommand);

        Assert.Equal(string.Empty, viewer.ChatInput);
        Assert.False(viewer.CanSendChat);
        Assert.False(viewer.HasChatStatus);
        var line = Assert.Single(viewer.ChatLines);
        Assert.Equal("You", line.Author);
        Assert.Equal("hello", line.Text);
        Assert.True(line.IsOutgoing);
        Assert.True(TimeSpan.TryParseExact(line.TimeText, @"hh\:mm", CultureInfo.InvariantCulture, out _));
        Assert.True(viewer.HasChatLines);
        Assert.False(viewer.NoChatLines);

        await ViewModelTestHarness.WaitUntilAsync(
            () => host.GetChatHistory(sessionId).Count == 1,
            what: "host chat history");
        Assert.True(host.GetChatHistory(sessionId)[0].FromController);
        Assert.Equal("hello", host.GetChatHistory(sessionId)[0].Text);

        viewer.ChatInput = "  Line 1\r\nLine 2\t  ";
        await viewer.SendChatAsync();
        Assert.Equal(2, viewer.ChatLines.Count);
        Assert.Equal("Line 1\nLine 2", viewer.ChatLines[^1].Text);
        Assert.Equal(string.Empty, viewer.ChatInput);
        await ViewModelTestHarness.WaitUntilAsync(
            () => host.GetChatHistory(sessionId).Count == 2,
            what: "second host chat entry");

        viewer.ChatInput = new string('x', ChatRules.MaxMessageChars + 1);
        await viewer.SendChatAsync();
        Assert.Equal("Chat messages are limited to 2000 characters.", viewer.ChatStatusText);
        Assert.Equal(2, viewer.ChatLines.Count);
        Assert.Equal(new string('x', ChatRules.MaxMessageChars + 1), viewer.ChatInput);

        var firstHostSend = await host.SendChatAsync(sessionId, "from host");
        Assert.True(firstHostSend.Success, firstHostSend.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => viewer.ChatLines.Count == 3,
            what: "incoming host chat line");
        var incoming = viewer.ChatLines[2];
        Assert.Equal("Test Host", incoming.Author);
        Assert.Equal("from host", incoming.Text);
        Assert.False(incoming.IsOutgoing);
        Assert.Equal(1, viewer.ChatUnreadCount);
        Assert.True(viewer.HasUnreadChat);
        Assert.Equal("Chat (1)", viewer.ChatButtonText);
        Assert.Equal("New chat message from Test Host.", viewer.NoticeText);

        await host.SendChatAsync(sessionId, "second host line");
        await ViewModelTestHarness.WaitUntilAsync(
            () => viewer.ChatLines.Count == 4 && viewer.ChatUnreadCount == 2,
            what: "two unread chat lines");
        Assert.Equal("Chat (2)", viewer.ChatButtonText);

        viewer.ToggleChat();
        Assert.True(viewer.IsChatOpen);
        Assert.True(viewer.IsChatPanelVisible);
        Assert.False(viewer.HasUnreadChat);
        Assert.Equal("Chat", viewer.ChatButtonText);

        await host.SendChatAsync(sessionId, "while open");
        await ViewModelTestHarness.WaitUntilAsync(
            () => viewer.ChatLines.Count == 5,
            what: "chat line while panel open");
        Assert.Equal(0, viewer.ChatUnreadCount);

        // Fullscreen hides the panel but leaves chat open; unread accumulates while hidden.
        viewer.IsFullscreen = true;
        Assert.False(viewer.IsChatPanelVisible);
        Assert.True(viewer.IsChatOpen);
        Assert.False(viewer.IsToolbarVisible);
        await host.SendChatAsync(sessionId, "while fullscreen");
        await ViewModelTestHarness.WaitUntilAsync(
            () => viewer.ChatLines.Count == 6 && viewer.HasUnreadChat,
            what: "unread while fullscreen");
        Assert.Equal(1, viewer.ChatUnreadCount);
        viewer.IsFullscreen = false;
        Assert.True(viewer.IsChatPanelVisible);
        Assert.Equal(0, viewer.ChatUnreadCount);

        viewer.CloseChat();
        Assert.False(viewer.IsChatOpen);
        Assert.False(viewer.IsChatPanelVisible);
    }

    [Fact]
    public async Task Chat_CapsRetainedLinesAtMaxHistoryEntries()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "History Viewer");
        var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "History Viewer");
        await using var viewer = CreateAttached(controller);
        viewer.ToggleChat();

        const int total = ChatRules.MaxHistoryEntries + 5;
        for (var i = 1; i <= total; i++)
        {
            var sent = await host.SendChatAsync(sessionId, $"msg {i}");
            Assert.True(sent.Success, sent.ErrorMessage);
        }

        await ViewModelTestHarness.WaitUntilAsync(
            () => viewer.ChatLines.Count == ChatRules.MaxHistoryEntries &&
                  viewer.ChatLines[^1].Text == $"msg {total}",
            what: "all chat lines delivered and trimmed");
        Assert.Equal("msg 6", viewer.ChatLines[0].Text);
        Assert.Equal($"msg {total}", viewer.ChatLines[^1].Text);
        Assert.Equal(0, viewer.ChatUnreadCount);
    }

    [Fact]
    public async Task Chat_RemainsAvailableInViewOnlySessions()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "ViewOnly Chat", viewOnly: true);
        var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "ViewOnly Chat");
        await using var viewer = CreateAttached(controller);
        Assert.True(viewer.IsViewOnly);

        viewer.ChatInput = "hello from view-only";
        await viewer.SendChatAsync();
        var sentLine = Assert.Single(viewer.ChatLines);
        Assert.Equal("You", sentLine.Author);
        Assert.True(sentLine.IsOutgoing);
        await ViewModelTestHarness.WaitUntilAsync(
            () => host.GetChatHistory(sessionId).Count == 1 &&
                  host.GetChatHistory(sessionId)[0].Text == "hello from view-only",
            what: "view-only controller chat reached host");

        var reply = await host.SendChatAsync(sessionId, "reply in view-only");
        Assert.True(reply.Success, reply.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => viewer.ChatLines.Count == 2 && viewer.ChatUnreadCount == 1,
            what: "view-only host reply reached viewer");
        Assert.Equal("reply in view-only", viewer.ChatLines[1].Text);
        Assert.Equal("Test Host", viewer.ChatLines[1].Author);
        Assert.False(viewer.ChatLines[1].IsOutgoing);
    }

    [Fact]
    public async Task DisconnectAsync_ShowsOverlayDisablesInputAndRecordsHistoryOnce()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "Disconnect Viewer");
        var history = new ConcurrentQueue<SessionHistoryEntry>();
        await using var viewer = CreateAttached(controller, entry => history.Enqueue(entry));

        await viewer.DisconnectAsync();

        var entry = Assert.Single(history);
        Assert.Equal("outgoing", entry.Direction);
        Assert.Equal("Test Host", entry.PeerName);
        Assert.Equal("direct", entry.Mode);
        Assert.Equal(ControlTypes.AuthCode, entry.AuthMode);
        Assert.Equal("completed", entry.Outcome);
        Assert.True(entry.DurationSeconds >= 0);

        await ViewModelTestHarness.WaitUntilAsync(() => viewer.ShowOverlay, what: "overlay after disconnect");
        Assert.False(viewer.IsConnected);
        Assert.False(viewer.IsVideoVisible);
        Assert.True(viewer.ShowOverlay);
        Assert.Equal("Session ended", viewer.OverlayTitle);
        Assert.Equal("You disconnected from the remote PC.", viewer.OverlayMessage);
        Assert.False(viewer.CanSendFile);
        Assert.False(viewer.CanSendChat);
        Assert.False(viewer.SendChatCommand.CanExecute(null));

        viewer.ChatInput = "after disconnect";
        Assert.False(viewer.CanSendChat);
        await viewer.SendChatAsync();
        Assert.Equal(string.Empty, viewer.ChatStatusText);
        Assert.Empty(viewer.ChatLines);

        await viewer.DisposeAsync();
        Assert.Single(history);
    }

    [Fact]
    public async Task HostEndingSession_ShowsRemoteEndedOverlay()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "Host End Viewer");
        var history = new ConcurrentQueue<SessionHistoryEntry>();
        await using var viewer = CreateAttached(controller, entry => history.Enqueue(entry));

        host.DisconnectAllSessions();
        await ViewModelTestHarness.WaitUntilAsync(
            () => viewer.ShowOverlay && history.Count == 1,
            what: "overlay after host ended session");

        Assert.False(viewer.IsConnected);
        Assert.Equal("Session ended", viewer.OverlayTitle);
        Assert.Equal("The remote PC ended the session.", viewer.OverlayMessage);
        var entry = Assert.Single(history);
        Assert.Equal("completed", entry.Outcome);
    }

    [Fact]
    public async Task ControllerClosedUnexpectedly_ShowsConnectionLostOverlay()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "Lost Viewer");
        var history = new ConcurrentQueue<SessionHistoryEntry>();
        await using var viewer = CreateAttached(controller, entry => history.Enqueue(entry));

        // A loopback TCP close is reported as host_closed; simulate an unexpected transport failure.
        InvokeFinish(controller, "connection_lost");
        await ViewModelTestHarness.WaitUntilAsync(
            () => viewer.ShowOverlay && history.Count == 1,
            what: "overlay after connection lost");

        Assert.False(viewer.IsConnected);
        Assert.Equal("Connection lost", viewer.OverlayTitle);
        Assert.Equal("The connection to the remote PC was interrupted.", viewer.OverlayMessage);
        Assert.Equal("connection_lost", Assert.Single(history).Outcome);
    }

    [Fact]
    public async Task ControllerSecurityClose_ShowsClosedOverlayAndSecurityOutcome()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "Security Viewer");
        var history = new ConcurrentQueue<SessionHistoryEntry>();
        await using var viewer = CreateAttached(controller, entry => history.Enqueue(entry));

        InvokeFinish(controller, "security_error");
        await ViewModelTestHarness.WaitUntilAsync(
            () => viewer.ShowOverlay && history.Count == 1,
            what: "overlay after security close");

        Assert.False(viewer.IsConnected);
        Assert.Equal("Connection closed", viewer.OverlayTitle);
        Assert.Equal("The session failed its security check and was closed.", viewer.OverlayMessage);
        Assert.Equal("security_error", Assert.Single(history).Outcome);
    }

    [Fact]
    public async Task ControllerDispose_ShowsViewerClosedOverlay()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port, clipboard: new FakeClipboard());
        await using var controller = await ConnectDirectAsync(host, port, "Disposed Viewer");
        var history = new ConcurrentQueue<SessionHistoryEntry>();
        await using var viewer = CreateAttached(controller, entry => history.Enqueue(entry));

        await controller.DisposeAsync();
        await ViewModelTestHarness.WaitUntilAsync(
            () => viewer.ShowOverlay && history.Count == 1,
            what: "overlay after controller dispose");

        Assert.False(viewer.IsConnected);
        Assert.Equal("Session ended", viewer.OverlayTitle);
        Assert.Equal("The viewer was closed.", viewer.OverlayMessage);
        Assert.Equal("completed", Assert.Single(history).Outcome);
    }

    [Fact]
    public async Task Recording_CapturesFramesSavesAndUpdatesUiState()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("viewer-recording");
        var recordings = Path.Combine(root, "recordings");
        try
        {
            var port = TestPorts.GetFreeTcpPort();
            var capture = new FakeScreenCapture { Jpeg = [0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9], FrameHash = 1 };
            await using var host = await StartHostAsync(port, capture: capture, clipboard: new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Recording Viewer");
            await using var viewer = CreateAttached(controller, clipboard: new FakeClipboard(), recordingsDirectory: recordings);

            Assert.False(viewer.IsRecording);
            Assert.True(viewer.CanRecord);
            Assert.Equal("Record", viewer.RecordingButtonText);
            Assert.Equal(string.Empty, viewer.RecordingIndicatorText);
            Assert.Equal(string.Empty, viewer.LastRecordingPath);
            Assert.True(viewer.ToggleRecordingCommand.CanExecute(null));

            capture.Jpeg = [0xFF, 0xD8, 0x03, 0x04, 0xFF, 0xD9];
            capture.FrameHash = 2;
            Assert.True(viewer.StartRecording());

            Assert.True(viewer.IsRecording);
            Assert.True(viewer.CanRecord);
            Assert.Equal("Stop recording", viewer.RecordingButtonText);
            Assert.StartsWith("REC ", viewer.RecordingIndicatorText);
            Assert.StartsWith(recordings, viewer.RecordingPath, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(SessionRecordingConstants.FileExtension, viewer.RecordingPath);
            Assert.Equal($"Recording started: {viewer.RecordingPath}", viewer.NoticeText);
            Assert.False(viewer.StartRecording()); // already recording
            var path = viewer.RecordingPath;

            // Observe frames after the viewer has recorded them (the viewer subscribed before us).
            var seenFrames = new ConcurrentQueue<byte[]>();
            controller.VideoFrameReceived += frame => seenFrames.Enqueue(frame.Data);
            var frame1 = new byte[] { 0xFF, 0xD8, 0xAA, 0xBB, 0xCC, 0xFF, 0xD9 };
            capture.Jpeg = frame1;
            capture.FrameHash = 3;
            await WaitUntilAsync(() => seenFrames.Any(p => p.SequenceEqual(frame1)), what: "first recorded frame");

            var frame2 = new byte[] { 0xFF, 0xD8, 0x11, 0x22, 0x33, 0x44, 0xFF, 0xD9 };
            capture.Jpeg = frame2;
            capture.FrameHash = 4;
            await WaitUntilAsync(() => seenFrames.Any(p => p.SequenceEqual(frame2)), what: "second recorded frame");

            await viewer.StopRecordingAsync();

            Assert.False(viewer.IsRecording);
            Assert.True(viewer.CanRecord);
            Assert.Equal("Record", viewer.RecordingButtonText);
            Assert.Equal(string.Empty, viewer.RecordingIndicatorText);
            Assert.Equal(path, viewer.RecordingPath);
            Assert.Equal(path, viewer.LastRecordingPath);
            Assert.Equal($"Recording saved: {path}", viewer.NoticeText);
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".part"));

            var recording = SessionRecordingFile.Open(path);
            Assert.Equal("Test Host", recording.Metadata.HostName);
            Assert.True(recording.Frames.Count >= 2);
            Assert.All(recording.Frames, f =>
            {
                Assert.Equal(320, f.Width);
                Assert.Equal(180, f.Height);
            });
            var payloads = Enumerable.Range(0, recording.Frames.Count).Select(recording.ReadFrameData).ToList();
            Assert.Contains(payloads, p => p.SequenceEqual(frame1));
            Assert.Contains(payloads, p => p.SequenceEqual(frame2));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Recording_ToggleCommandUsesInjectedDefaultFolder()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("viewer-recording-toggle");
        var recordings = Path.Combine(root, "recordings");
        try
        {
            var port = TestPorts.GetFreeTcpPort();
            var capture = new FakeScreenCapture { FrameHash = 1 };
            await using var host = await StartHostAsync(port, capture: capture, clipboard: new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Toggle Viewer");
            await using var viewer = CreateAttached(controller, clipboard: new FakeClipboard(), recordingsDirectory: recordings);

            await ViewModelTestHarness.RunAsync(viewer.ToggleRecordingCommand);
            Assert.True(viewer.IsRecording);
            Assert.StartsWith(recordings, viewer.RecordingPath, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("session-", Path.GetFileName(viewer.RecordingPath));
            Assert.EndsWith(SessionRecordingConstants.FileExtension, viewer.RecordingPath);
            var path = viewer.RecordingPath;

            var baseline = viewer.RecordedFrameCount;
            capture.Jpeg = [0xFF, 0xD8, 0x55, 0x66, 0xFF, 0xD9];
            capture.FrameHash = 5;
            await WaitUntilAsync(() => viewer.RecordedFrameCount > baseline, what: "frame recorded via toggle");

            await ViewModelTestHarness.RunAsync(viewer.ToggleRecordingCommand);
            Assert.False(viewer.IsRecording);
            Assert.Equal(path, viewer.LastRecordingPath);
            Assert.True(File.Exists(path));
            Assert.True(SessionRecordingFile.Open(path).Frames.Count >= 1);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Recording_StopsAndSavesWhenSessionEnds()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("viewer-recording-ended");
        var recordings = Path.Combine(root, "recordings");
        try
        {
            var port = TestPorts.GetFreeTcpPort();
            var capture = new FakeScreenCapture { FrameHash = 1 };
            await using var host = await StartHostAsync(port, capture: capture, clipboard: new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Ended Viewer");
            await using var viewer = CreateAttached(controller, clipboard: new FakeClipboard(), recordingsDirectory: recordings);

            Assert.True(viewer.StartRecording());
            var path = viewer.RecordingPath;
            var baseline = viewer.RecordedFrameCount;
            capture.Jpeg = [0xFF, 0xD8, 0x77, 0x88, 0xFF, 0xD9];
            capture.FrameHash = 6;
            await WaitUntilAsync(() => viewer.RecordedFrameCount > baseline, what: "frame recorded before disconnect");

            await controller.DisconnectAsync();
            await WaitUntilAsync(() => viewer.ShowOverlay, what: "viewer overlay after disconnect");
            await WaitUntilAsync(
                () => !viewer.IsRecording &&
                      viewer.LastRecordingPath == path &&
                      File.Exists(path) &&
                      viewer.NoticeText == $"Recording saved: {path}",
                what: "recording finalized when session ended");
            Assert.Equal($"Recording saved: {path}", viewer.NoticeText);
            Assert.False(viewer.CanRecord);
            Assert.True(SessionRecordingFile.Open(path).Frames.Count >= 1);
            Assert.False(File.Exists(path + ".part"));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Recording_DisposeFinalizesActiveRecording()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("viewer-recording-dispose");
        var recordings = Path.Combine(root, "recordings");
        try
        {
            var port = TestPorts.GetFreeTcpPort();
            var capture = new FakeScreenCapture { FrameHash = 1 };
            await using var host = await StartHostAsync(port, capture: capture, clipboard: new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Dispose Viewer");
            var viewer = CreateAttached(controller, clipboard: new FakeClipboard(), recordingsDirectory: recordings);

            Assert.True(viewer.StartRecording());
            var path = viewer.RecordingPath;
            var baseline = viewer.RecordedFrameCount;
            capture.Jpeg = [0xFF, 0xD8, 0x99, 0xAA, 0xFF, 0xD9];
            capture.FrameHash = 7;
            await WaitUntilAsync(() => viewer.RecordedFrameCount > baseline, what: "frame recorded before dispose");

            await viewer.DisposeAsync();

            Assert.False(viewer.IsRecording);
            Assert.Equal(path, viewer.LastRecordingPath);
            Assert.True(File.Exists(path));
            Assert.True(SessionRecordingFile.Open(path).Frames.Count >= 1);
            Assert.False(File.Exists(path + ".part"));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Recording_AllowedInViewOnlySessions()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("viewer-recording-viewonly");
        try
        {
            var port = TestPorts.GetFreeTcpPort();
            var capture = new FakeScreenCapture { FrameHash = 1 };
            await using var host = await StartHostAsync(port, capture: capture, clipboard: new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "ViewOnly Recording", viewOnly: true);
            await using var viewer = CreateAttached(controller, clipboard: new FakeClipboard(), recordingsDirectory: root);

            Assert.True(viewer.IsViewOnly);
            Assert.True(viewer.CanRecord);
            Assert.True(viewer.StartRecording());
            var path = viewer.RecordingPath;
            var baseline = viewer.RecordedFrameCount;
            capture.Jpeg = [0xFF, 0xD8, 0xBB, 0xCC, 0xFF, 0xD9];
            capture.FrameHash = 8;
            await WaitUntilAsync(() => viewer.RecordedFrameCount > baseline, what: "view-only frame recorded");

            await viewer.StopRecordingAsync();
            Assert.False(viewer.IsRecording);
            Assert.True(File.Exists(path));
            Assert.True(SessionRecordingFile.Open(path).Frames.Count >= 1);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Recording_FailureToStartShowsFriendlyNotice()
    {
        TestUiDispatcher.WaitReady();
        var root = NewTempDir("viewer-recording-error");
        var blocked = Path.Combine(root, "not-a-folder");
        try
        {
            await File.WriteAllTextAsync(blocked, "file blocks directory creation");
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, capture: new FakeScreenCapture(), clipboard: new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Error Viewer");
            await using var viewer = CreateAttached(controller, clipboard: new FakeClipboard(), recordingsDirectory: blocked);

            Assert.False(viewer.IsRecording);
            Assert.False(viewer.StartRecording());

            Assert.False(viewer.IsRecording);
            Assert.Equal("Could not start recording. Check the recordings folder and try again.", viewer.NoticeText);
            Assert.Equal(string.Empty, viewer.RecordingPath);
            Assert.True(viewer.CanRecord);
            await viewer.StopRecordingAsync();
            Assert.False(viewer.IsRecording);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task P2PTransport_ShowsDirectP2PLabelAndHistoryMode()
    {
        TestUiDispatcher.WaitReady();
        var history = new List<SessionHistoryEntry>();
        var info = new ControllerSessionInfo
        {
            HostName = "Hole Punch PC",
            Mode = ConnectionMode.Relay,
            TransportKind = TransportKind.DirectUdp,
            AuthMode = ControlTypes.AuthCode,
            Displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 800, Height = 600, Primary = true }],
        };
        var viewer = new ViewerViewModel(
            new ControllerService(),
            info,
            NewSettings(),
            entry => history.Add(entry),
            new FakeClipboard(),
            null,
            new FakeAudioPlayback());

        Assert.Equal("Direct P2P connection", viewer.TransportLabel);
        Assert.Contains("Direct P2P connection", viewer.HeaderSubtitle);
        Assert.Equal($"Drishti Remote {EmDash} Hole Punch PC", viewer.WindowTitle);

        await viewer.DisposeAsync();
        var entry = Assert.Single(history);
        Assert.Equal("p2p", entry.Mode);
    }

    [Fact]
    public async Task TransportChanged_FailoverToRelayUpdatesLabelAndHistoryMode()
    {
        TestUiDispatcher.WaitReady();
        var history = new List<SessionHistoryEntry>();
        var controller = new ControllerService();
        var info = new ControllerSessionInfo
        {
            HostName = "Hole Punch PC",
            Mode = ConnectionMode.Relay,
            TransportKind = TransportKind.DirectUdp,
            AuthMode = ControlTypes.AuthCode,
            Displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 800, Height = 600, Primary = true }],
        };
        var viewer = new ViewerViewModel(
            controller,
            info,
            NewSettings(),
            entry => history.Add(entry),
            new FakeClipboard(),
            null,
            new FakeAudioPlayback());
        Assert.Equal("Direct P2P connection", viewer.TransportLabel);

        var field = typeof(ControllerService).GetField("TransportChanged", BindingFlags.Instance | BindingFlags.NonPublic);
        var handler = Assert.IsType<Action<TransportKind>>(field?.GetValue(controller));
        handler(TransportKind.Relay);

        await WaitUntilAsync(() => viewer.TransportLabel == "Relay connection", what: "viewer transport label updated");
        Assert.DoesNotContain("Direct P2P", viewer.HeaderSubtitle);
        Assert.Contains("Relay connection", viewer.HeaderSubtitle);

        await viewer.DisposeAsync();
        var entry = Assert.Single(history);
        Assert.Equal("relay", entry.Mode);
    }

    [Fact]
    public async Task Audio_SupportedHost_StartsPlaybackAndMuteToggles()
    {
        TestUiDispatcher.WaitReady();
        var port = TestPorts.GetFreeTcpPort();
        var hostAudio = new FakeAudioCapture();
        await using var host = await StartHostAsync(port, shareAudio: true, audioFactory: () => hostAudio);
        await using var controller = await ConnectDirectAsync(host, port, "Audio Viewer");
        var playback = new FakeAudioPlayback();
        await using var viewer = CreateAttached(controller, clipboard: new FakeClipboard(), audioPlayback: playback);

        Assert.True(viewer.IsAudioSupported);
        Assert.Equal("Mute", viewer.AudioButtonText);
        Assert.Equal("Mute the remote PC's system audio", viewer.AudioButtonToolTip);
        Assert.True(viewer.ToggleAudioMuteCommand.CanExecute(null));
        await WaitUntilAsync(() => hostAudio.IsStarted, what: "host audio capture started");

        var first = FakeAudioCapture.NewChunk(0x11);
        hostAudio.Emit(first);
        await WaitUntilAsync(() => playback.AddCalls == 1, what: "first audio chunk played");
        Assert.True(playback.IsRunning);
        Assert.Equal(1, playback.StartCalls);
        Assert.Equal(AudioRules.DefaultVolume, playback.Volume);
        Assert.Equal(first, playback.Chunks.Last());

        viewer.ToggleAudioMuteCommand.Execute(null);
        Assert.True(viewer.IsAudioMuted);
        Assert.Equal("Unmute", viewer.AudioButtonText);
        Assert.Equal("Unmute the remote PC's system audio", viewer.AudioButtonToolTip);
        Assert.Equal(AudioRules.MinVolume, playback.Volume);

        hostAudio.Emit(FakeAudioCapture.NewChunk(0x22));
        await Task.Delay(150);
        Assert.Equal(1, playback.AddCalls);

        viewer.ToggleAudioMuteCommand.Execute(null);
        Assert.False(viewer.IsAudioMuted);
        Assert.Equal("Mute", viewer.AudioButtonText);
        Assert.Equal(AudioRules.DefaultVolume, playback.Volume);

        hostAudio.Emit(FakeAudioCapture.NewChunk(0x33));
        await WaitUntilAsync(() => playback.AddCalls == 2, what: "audio resumes after unmute");
        Assert.Equal(0x33, playback.Chunks.Last()[0]);

        await viewer.DisposeAsync();
        Assert.Equal(1, playback.DisposeCalls);
        Assert.False(playback.IsRunning);
    }

    [Fact]
    public async Task Audio_UnsupportedHost_HidesControlsAndIgnoresChunks()
    {
        TestUiDispatcher.WaitReady();
        var playback = new FakeAudioPlayback();
        var info = new ControllerSessionInfo
        {
            HostName = "Old PC",
            SupportsAudio = false,
            Displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 800, Height = 600, Primary = true }],
        };
        await using var viewer = new ViewerViewModel(
            new ControllerService(),
            info,
            NewSettings(),
            _ => { },
            new FakeClipboard(),
            null,
            playback);

        Assert.False(viewer.IsAudioSupported);
        Assert.False(viewer.ToggleAudioMuteCommand.CanExecute(null));

        InvokeOnAudio(viewer, FakeAudioCapture.NewChunk());
        Assert.Equal(0, playback.StartCalls);
        Assert.Equal(0, playback.AddCalls);
        Assert.False(viewer.IsAudioMuted);
    }

    [Fact]
    public async Task Audio_InvalidChunksAreIgnored()
    {
        TestUiDispatcher.WaitReady();
        var playback = new FakeAudioPlayback();
        var info = new ControllerSessionInfo
        {
            HostName = "Audio PC",
            SupportsAudio = true,
            Displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 800, Height = 600, Primary = true }],
        };
        await using var viewer = new ViewerViewModel(
            new ControllerService(),
            info,
            NewSettings(),
            _ => { },
            new FakeClipboard(),
            null,
            playback);

        Assert.True(viewer.IsAudioSupported);
        Assert.True(viewer.ToggleAudioMuteCommand.CanExecute(null));
        InvokeOnAudio(viewer, []);
        InvokeOnAudio(viewer, new byte[3]);
        InvokeOnAudio(viewer, new byte[AudioRules.MaxChunkBytes + 4]);
        Assert.Equal(0, playback.StartCalls);
        Assert.Equal(0, playback.AddCalls);

        InvokeOnAudio(viewer, FakeAudioCapture.NewChunk(0x44));
        await WaitUntilAsync(() => playback.AddCalls == 1, what: "valid audio chunk played after invalid ones");
    }

    [Fact]
    public async Task Audio_PlaybackUnavailable_ShowsNoticeOnce()
    {
        TestUiDispatcher.WaitReady();
        var playback = new FakeAudioPlayback { StartSucceeds = false };
        var info = new ControllerSessionInfo
        {
            HostName = "Audio PC",
            SupportsAudio = true,
            Displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 800, Height = 600, Primary = true }],
        };
        await using var viewer = new ViewerViewModel(
            new ControllerService(),
            info,
            NewSettings(),
            _ => { },
            new FakeClipboard(),
            null,
            playback);

        InvokeOnAudio(viewer, FakeAudioCapture.NewChunk());
        await WaitUntilAsync(
            () => viewer.NoticeText == "Audio playback is unavailable on this PC.",
            what: "audio unavailable notice");
        Assert.Equal(1, playback.StartCalls);
        Assert.False(playback.IsRunning);

        InvokeOnAudio(viewer, FakeAudioCapture.NewChunk());
        await Task.Delay(100);
        Assert.Equal(1, playback.StartCalls);
        Assert.Equal(0, playback.AddCalls);
    }

    [Fact]
    public async Task Audio_AllowedInViewOnlySessions()
    {
        TestUiDispatcher.WaitReady();
        var playback = new FakeAudioPlayback();
        var info = new ControllerSessionInfo
        {
            HostName = "ViewOnly Audio PC",
            ViewOnly = true,
            SupportsClipboard = false,
            SupportsFileTransfer = false,
            SupportsAudio = true,
            Displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 800, Height = 600, Primary = true }],
        };
        await using var viewer = new ViewerViewModel(
            new ControllerService(),
            info,
            NewSettings(),
            _ => { },
            new FakeClipboard(),
            null,
            playback);

        Assert.True(viewer.IsViewOnly);
        Assert.True(viewer.IsAudioSupported);
        Assert.True(viewer.ToggleAudioMuteCommand.CanExecute(null));

        InvokeOnAudio(viewer, FakeAudioCapture.NewChunk(0x77));
        await WaitUntilAsync(() => playback.AddCalls == 1, what: "view-only audio chunk played");
    }

    [Fact]
    public async Task Audio_StopsPlaybackWhenSessionCloses()
    {
        TestUiDispatcher.WaitReady();
        var port = TestPorts.GetFreeTcpPort();
        var hostAudio = new FakeAudioCapture();
        await using var host = await StartHostAsync(port, shareAudio: true, audioFactory: () => hostAudio);
        await using var controller = await ConnectDirectAsync(host, port, "Closed Audio Viewer");
        var playback = new FakeAudioPlayback();
        await using var viewer = CreateAttached(controller, clipboard: new FakeClipboard(), audioPlayback: playback);

        await WaitUntilAsync(() => hostAudio.IsStarted, what: "host audio capture started");
        hostAudio.Emit(FakeAudioCapture.NewChunk(0x5A));
        await WaitUntilAsync(() => playback.AddCalls == 1, what: "audio chunk played");
        Assert.True(playback.IsRunning);

        await controller.DisconnectAsync();
        await WaitUntilAsync(() => viewer.ShowOverlay, what: "viewer overlay after disconnect");
        await WaitUntilAsync(() => playback.StopCalls >= 1, what: "audio playback stopped on close");
        Assert.False(playback.IsRunning);
    }

    [Fact]
    public async Task HostFileCancel_WhileOfferPendingClearsOfferAndAllowsNextSend()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-host-cancel-offer");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Cancel Offer Viewer", controllerReceive);
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Cancel Offer Viewer");
            await using var viewer = CreateAttached(controller);

            var firstPath = Path.Combine(source, "pending.bin");
            await File.WriteAllBytesAsync(firstPath, new byte[64_000]);

            using var cts = new CancellationTokenSource();
            var sendTask = host.SendFileAsync(sessionId, firstPath, null, cts.Token);
            await ViewModelTestHarness.WaitUntilAsync(() => viewer.HasIncomingFileOffer, what: "offer prompt shown");
            cts.Cancel();
            var result = await sendTask;
            Assert.False(result.Success);
            Assert.Contains("cancel", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            await ViewModelTestHarness.WaitUntilAsync(
                () => !viewer.HasIncomingFileOffer && viewer.NoticeText == "File transfer canceled.",
                what: "pending offer canceled and cleared");
            Assert.False(viewer.HasIncomingFileProgress);
            Assert.False(viewer.HasAnyFileProgress);
            Assert.False(viewer.CanRetryFileSend);
            Assert.Contains(viewer.FileHistory, h => h.Direction == "Received" && h.FileName == "pending.bin" && h.Status == "Canceled");

            // A canceled pending offer must not keep the receiver busy.
            viewer.AutoAcceptIncomingFileForSession = true;
            var secondPath = Path.Combine(source, "second.bin");
            await File.WriteAllBytesAsync(secondPath, new byte[96_000]);
            var second = await host.SendFileAsync(sessionId, secondPath);
            Assert.True(second.Success, second.ErrorMessage);
            Assert.True(File.Exists(Path.Combine(controllerReceive, "second.bin")));
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task HostFileCancel_DuringTransferClearsProgressAndAllowsNextSend()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("viewer-host-cancel-active");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            await using var host = await StartHostAsync(port, hostReceive, new FakeClipboard());
            await using var controller = await ConnectDirectAsync(host, port, "Cancel Active Viewer", controllerReceive);
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Cancel Active Viewer");
            await using var viewer = CreateAttached(controller);

            var bigPath = Path.Combine(source, "active.bin");
            var payload = new byte[16 * 1024 * 1024];
            new Random(55).NextBytes(payload);
            await File.WriteAllBytesAsync(bigPath, payload);

            using var cts = new CancellationTokenSource();
            controller.HostFileProgress += _ => cts.Cancel();
            var sendTask = host.SendFileAsync(sessionId, bigPath, null, cts.Token);
            await ViewModelTestHarness.WaitUntilAsync(() => viewer.HasIncomingFileOffer, what: "offer prompt shown");
            viewer.AcceptIncomingFileOffer();
            var result = await sendTask;
            Assert.False(result.Success);
            Assert.Contains("cancel", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            await ViewModelTestHarness.WaitUntilAsync(
                () => viewer.NoticeText == "File transfer canceled." && !viewer.HasIncomingFileProgress,
                what: "active transfer canceled and progress cleared");
            Assert.False(viewer.HasAnyFileProgress);
            Assert.False(viewer.HasIncomingFileOffer);
            Assert.Contains(viewer.FileHistory, h => h.FileName == "active.bin" && h.Status == "Canceled");

            viewer.AutoAcceptIncomingFileForSession = true;
            var nextPath = Path.Combine(source, "next.bin");
            await File.WriteAllBytesAsync(nextPath, new byte[128_000]);
            var next = await host.SendFileAsync(sessionId, nextPath);
            Assert.True(next.Success, next.ErrorMessage);
            Assert.True(File.Exists(Path.Combine(controllerReceive, "next.bin")));
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task ReconnectSecretInput_FormatsCodeAndPreservesPassword()
    {
        TestUiDispatcher.WaitReady();

        var codeInfo = new ControllerSessionInfo
        {
            HostName = "Code PC",
            AuthMode = ControlTypes.AuthCode,
            Displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 800, Height = 600, Primary = true }],
        };
        await using (var codeViewer = new ViewerViewModel(new ControllerService(), codeInfo, NewSettings(), _ => { }, new FakeClipboard()))
        {
            codeViewer.ReconnectSecretInput = "abcd2345";
            Assert.Equal("ABCD-2345", codeViewer.ReconnectSecretInput);
            codeViewer.ReconnectSecretInput = "ab cd-2345!";
            Assert.Equal("ABCD-2345", codeViewer.ReconnectSecretInput);
        }

        var passwordInfo = new ControllerSessionInfo
        {
            HostName = "Password PC",
            AuthMode = ControlTypes.AuthPassword,
            Displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 800, Height = 600, Primary = true }],
        };
        await using (var passwordViewer = new ViewerViewModel(new ControllerService(), passwordInfo, NewSettings(), _ => { }, new FakeClipboard()))
        {
            passwordViewer.ReconnectSecretInput = "  MiXeD pass  ";
            Assert.Equal("  MiXeD pass  ", passwordViewer.ReconnectSecretInput);
        }
    }

    [Fact]
    public async Task SidePanel_TabsPinFullscreenAndAutoHide()
    {
        TestUiDispatcher.WaitReady();

        var info = new ControllerSessionInfo
        {
            HostName = "Side PC",
            Displays = [new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 800, Height = 600, Primary = true }],
        };
        await using var viewer = new ViewerViewModel(new ControllerService(), info, NewSettings(), _ => { }, new FakeClipboard());

        Assert.False(viewer.IsSidePanelVisible);
        Assert.False(viewer.IsSidePanelPinned);
        Assert.Equal("Pin", viewer.SidePanelPinText);

        viewer.OpenChatPanel();
        Assert.True(viewer.IsChatOpen);
        Assert.True(viewer.IsChatPanelVisible);
        Assert.True(viewer.IsSidePanelVisible);
        Assert.Equal("Chat with Side PC", viewer.SidePanelTitle);

        viewer.OpenFilesPanel();
        Assert.True(viewer.IsFilePanelOpen);
        Assert.False(viewer.IsChatOpen);
        Assert.True(viewer.IsFilePanelVisible);
        Assert.Equal("Files & shared history", viewer.SidePanelTitle);
        Assert.True(viewer.HideSidePanelIfUnpinned());
        Assert.False(viewer.IsSidePanelVisible);

        viewer.OpenChatPanel();
        viewer.ToggleSidePanelPin();
        Assert.True(viewer.IsSidePanelPinned);
        Assert.Equal("Unpin", viewer.SidePanelPinText);
        Assert.False(viewer.HideSidePanelIfUnpinned());
        Assert.True(viewer.IsChatOpen);

        viewer.IsFullscreen = true;
        Assert.False(viewer.IsSidePanelVisible);
        Assert.False(viewer.IsChatPanelVisible);
        viewer.IsFullscreen = false;
        Assert.True(viewer.IsSidePanelVisible);

        viewer.CloseSidePanel();
        Assert.False(viewer.IsSidePanelVisible);
    }

    private static void InvokeOnAudio(ViewerViewModel viewer, byte[] pcm)
    {
        var method = typeof(ViewerViewModel).GetMethod("OnAudio", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(viewer, [pcm]);
    }

    private static void InvokeFinish(ControllerService controller, string reason)
    {
        var finish = typeof(ControllerService).GetMethod("Finish", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(finish);
        finish!.Invoke(controller, [reason]);
    }
}
