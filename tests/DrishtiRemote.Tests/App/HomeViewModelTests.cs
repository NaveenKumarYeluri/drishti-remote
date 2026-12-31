using System.Collections.Concurrent;
using System.Net;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Tests.Services;
using static DrishtiRemote.Tests.App.ViewModelTestHarness;

namespace DrishtiRemote.Tests.App;

/// <summary>Headless tests for <see cref="HomeViewModel"/> against a real host and loopback sessions.</summary>
public class HomeViewModelTests
{
    private const string MiddleDot = "\u00B7";
    private const string Ellipsis = "\u2026";
    private const string EmDash = "\u2014";

    private static async Task<(HostService Host, int Port)> StartHostAsync(string? receiveDirectory = null)
    {
        var port = TestPorts.GetFreeTcpPort();
        var host = await ViewModelTestHarness.StartHostAsync(
            ViewModelTestHarness.DirectHostOptions(port, receiveDirectory),
            new FakeClipboard { Text = "host-initial" });
        return (host, port);
    }

    private static HomeViewModel CreateHome(
        HostService host,
        Action? goToConnect = null,
        Action<DiscoveredDevice>? connectToLanDevice = null,
        Action<bool>? setAllowIncoming = null,
        Action<ActiveHostSession>? openChat = null)
    {
        return new HomeViewModel(
            host,
            goToConnect ?? (() => { }),
            connectToLanDevice ?? (_ => { }),
            setAllowIncoming ?? (_ => { }),
            openChat ?? (_ => { }));
    }

    private static HostStatus SyntheticStatus() => new()
    {
        Running = true,
        AcceptingConnections = true,
        DeviceId = "987654321",
        DisplayName = "Desk PC",
        DirectPort = 47821,
        SecurityCode = "ABCD-2345",
        RelayState = RelayConnectionState.Disabled,
        Sessions = [],
        LanDevices = [],
    };

    [Fact]
    public async Task Refresh_PopulatesHostChipsCodeAndUnattendedText()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await ViewModelTestHarness.StartHostAsync(
            ViewModelTestHarness.DirectHostOptions(port, displayName: "Desk PC"),
            new FakeClipboard());
        var vm = CreateHome(host);
        vm.Refresh(host.Status, allowIncoming: true, unattendedEnabled: false);

        Assert.Equal("123456789", vm.DeviceId);
        Assert.Equal("123 456 789", vm.FormattedDeviceId);
        Assert.Equal(host.CurrentCode, vm.SecurityCode);
        Assert.Matches("^New code in \\d+:\\d{2}$", vm.CodeExpiresText);
        Assert.True(vm.AllowIncoming);
        Assert.False(vm.IsPaused);
        Assert.False(vm.RelayOnline);
        Assert.True(vm.RelayDisabled);
        Assert.False(vm.RelayConnecting);
        Assert.False(vm.RelayError);
        Assert.Equal("Relay off", vm.RelayStateText);
        Assert.Equal("Relay disabled in Settings. Only direct and LAN connections are accepted.", vm.RelayDetail);
        Assert.True(vm.DirectOnline);
        Assert.False(vm.DirectProblem);
        Assert.Equal("Direct ready", vm.DirectStateText);
        Assert.Equal($"Listening for direct connections on TCP port {port}.", vm.DirectDetail);
        Assert.False(vm.LanOnline);
        Assert.Equal("LAN discovery off", vm.LanStateText);
        Assert.Equal("LAN discovery is disabled in Settings.", vm.LanDetail);
        Assert.False(vm.UnattendedEnabled);
        Assert.Equal("Every connection needs the one-time code and your approval.", vm.UnattendedText);
        Assert.False(vm.HasActiveSessions);
        Assert.Equal("0 remote sessions active", vm.ActiveSessionsSummary);
        Assert.False(vm.CanSendFiles);
        Assert.False(vm.EndAllSessionsCommand.CanExecute(null));
        Assert.False(vm.HasNotice);
        Assert.Equal(string.Empty, vm.Notice);
        Assert.False(vm.HasLanDevices);
        Assert.True(vm.NoLanDevices);

        vm.Refresh(host.Status, allowIncoming: true, unattendedEnabled: true);
        Assert.True(vm.UnattendedEnabled);
        Assert.Equal($"Unattended access is ON {EmDash} the saved password allows connections without approval.", vm.UnattendedText);

        vm.Refresh(host.Status, allowIncoming: false, unattendedEnabled: false);
        Assert.False(vm.AllowIncoming);
        Assert.True(vm.IsPaused);
    }

    [Fact]
    public async Task Refresh_MapsDirectRelayLanAndCountdownStates()
    {
        TestUiDispatcher.WaitReady();

        await using var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
        var vm = CreateHome(host);

        // Online relay + LAN discovery + direct error + unattended ON.
        var status = SyntheticStatus() with
        {
            DirectListening = false,
            DirectError = "Direct port 47821 is unavailable (AddressAlreadyInUse).",
            RelayState = RelayConnectionState.Online,
            LanDiscoveryActive = true,
            SecurityCodeExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(2),
            LanDevices =
            [
                new DiscoveredDevice
                {
                    DeviceId = "222333444",
                    Name = "Laptop",
                    Address = IPAddress.Parse("192.168.1.20"),
                    DirectPort = 47821,
                    LastSeenUtc = DateTime.UtcNow,
                },
            ],
        };
        vm.Refresh(status, allowIncoming: true, unattendedEnabled: true);

        Assert.Equal("987654321", vm.DeviceId);
        Assert.Equal("ABCD-2345", vm.SecurityCode);
        Assert.Matches("^New code in [12]:\\d{2}$", vm.CodeExpiresText);
        Assert.False(vm.DirectOnline);
        Assert.True(vm.DirectProblem);
        Assert.Equal("Direct error", vm.DirectStateText);
        Assert.Equal(status.DirectError, vm.DirectDetail);
        Assert.True(vm.RelayOnline);
        Assert.False(vm.RelayDisabled);
        Assert.Equal("Relay online", vm.RelayStateText);
        Assert.Equal("Other devices can reach this PC from anywhere using its ID.", vm.RelayDetail);
        Assert.True(vm.LanOnline);
        Assert.Equal("LAN discovery on", vm.LanStateText);
        Assert.Equal("Nearby Drishti Remote devices on this network are listed below.", vm.LanDetail);
        Assert.True(vm.HasLanDevices);
        Assert.False(vm.NoLanDevices);
        var device = Assert.Single(vm.LanDevices);
        Assert.Equal("Laptop", device.Name);

        // Relay connecting with and without a message.
        vm.Refresh(status with { RelayState = RelayConnectionState.Connecting, RelayMessage = "Relay handshake in progress." }, true, false);
        Assert.True(vm.RelayConnecting);
        Assert.False(vm.CanCheckRelay);
        Assert.False(vm.CheckRelayCommand.CanExecute(null));
        Assert.Equal("Relay connecting", vm.RelayStateText);
        Assert.Equal("Relay handshake in progress.", vm.RelayDetail);
        Assert.True(vm.LanOnline);
        vm.Refresh(status with { RelayState = RelayConnectionState.Connecting, RelayMessage = null, LanDiscoveryActive = false }, true, false);
        Assert.Equal($"Contacting the relay server{Ellipsis}", vm.RelayDetail);
        Assert.Equal("LAN discovery off", vm.LanStateText);

        // Relay error with and without a message, and the manual Check relay action.
        vm.Refresh(status with { RelayState = RelayConnectionState.Error, RelayMessage = "Relay refused registration.", CanCheckRelay = true }, true, false);
        Assert.True(vm.RelayError);
        Assert.True(vm.CanCheckRelay);
        Assert.True(vm.CheckRelayCommand.CanExecute(null));
        Assert.Equal("Relay error", vm.RelayStateText);
        Assert.Equal("Relay refused registration.", vm.RelayDetail);
        vm.Refresh(status with { RelayState = RelayConnectionState.Error, RelayMessage = null }, true, false);
        Assert.Equal("The relay reported an error.", vm.RelayDetail);
        Assert.False(vm.CanCheckRelay);
        Assert.False(vm.CheckRelayCommand.CanExecute(null));

        // Relay disabled while running but not accepting connections.
        vm.Refresh(status with { RelayState = RelayConnectionState.Disabled }, allowIncoming: false, unattendedEnabled: false);
        Assert.True(vm.RelayDisabled);
        Assert.Equal("Relay off", vm.RelayStateText);
        Assert.Equal("Relay is not active.", vm.RelayDetail);
        Assert.True(vm.IsPaused);

        // Direct off without an error message.
        vm.Refresh(SyntheticStatus(), allowIncoming: true, unattendedEnabled: false);
        Assert.False(vm.DirectOnline);
        Assert.True(vm.DirectProblem);
        Assert.Equal("Direct off", vm.DirectStateText);
        Assert.Equal("Direct TCP listener is disabled in Settings.", vm.DirectDetail);

        // Missing and expired security code expiry.
        vm.Refresh(SyntheticStatus(), allowIncoming: true, unattendedEnabled: false);
        Assert.Equal(string.Empty, vm.CodeExpiresText);
        vm.Refresh(
            SyntheticStatus() with { SecurityCodeExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-5) },
            allowIncoming: true,
            unattendedEnabled: false);
        Assert.Equal($"Rotating{Ellipsis}", vm.CodeExpiresText);
    }

    [Fact]
    public async Task Commands_InvokeCallbacksRefreshCodeAndNotices()
    {
        TestUiDispatcher.WaitReady();

        var (host, port) = await StartHostAsync();
        await using var _host = host;
        var goToConnect = 0;
        DiscoveredDevice? connectedDevice = null;
        ActiveHostSession? openedSession = null;
        var vm = CreateHome(
            host,
            goToConnect: () => goToConnect++,
            connectToLanDevice: device => connectedDevice = device,
            openChat: session => openedSession = session);

        vm.Refresh(host.Status, true, false);
        var oldCode = vm.SecurityCode;
        vm.RefreshCodeCommand.Execute(null);
        Assert.NotEqual(oldCode, vm.SecurityCode);
        Assert.Equal(host.CurrentCode, vm.SecurityCode);
        Assert.Equal("New security code generated. The previous code no longer works.", vm.Notice);
        Assert.True(vm.HasNotice);

        vm.ClearNotice();
        Assert.False(vm.HasNotice);
        Assert.Equal(string.Empty, vm.Notice);

        vm.ShowNotice("New chat message from Alice.");
        Assert.Equal("New chat message from Alice.", vm.Notice);
        vm.ShowNotice("   ");
        Assert.Equal("New chat message from Alice.", vm.Notice);

        vm.ShowFileError("disk full");
        Assert.Equal("File not sent: disk full", vm.Notice);

        vm.GoToConnectCommand.Execute(null);
        Assert.Equal(1, goToConnect);

        var lanDevice = new DiscoveredDevice
        {
            DeviceId = "222333444",
            Name = "Laptop",
            Address = IPAddress.Parse("192.168.1.20"),
            DirectPort = 47821,
            LastSeenUtc = DateTime.UtcNow,
        };
        vm.ConnectToLanDeviceCommand.Execute(lanDevice);
        Assert.Same(lanDevice, connectedDevice);
        vm.ConnectToLanDeviceCommand.Execute("not a device");
        Assert.Same(lanDevice, connectedDevice);

        await using var controller = await ConnectDirectAsync(host, port, "Alice");
        var session = host.Status.Sessions[0];
        vm.Refresh(host.Status, true, false);
        vm.OpenChatCommand.Execute(vm.ActiveSessions[0]);
        Assert.Equal(session, openedSession);
        vm.OpenChatCommand.Execute(null);
        Assert.Equal(session, openedSession);
    }

    [Fact]
    public async Task AllowIncomingToggle_NotifiesCallbackButRefreshDoesNot()
    {
        TestUiDispatcher.WaitReady();

        var (host, _) = await StartHostAsync();
        await using var _host = host;
        var allowCalls = new List<bool>();
        var vm = CreateHome(host, setAllowIncoming: allow => allowCalls.Add(allow));

        vm.Refresh(host.Status, allowIncoming: true, unattendedEnabled: false);
        Assert.Empty(allowCalls);

        vm.AllowIncoming = false;
        Assert.False(vm.AllowIncoming);
        Assert.True(vm.IsPaused);
        Assert.Equal(new[] { false }, allowCalls);

        vm.AllowIncoming = true;
        Assert.False(vm.IsPaused);
        Assert.Equal(new[] { false, true }, allowCalls);

        // Refresh with a different host value updates the toggle without notifying the callback.
        vm.Refresh(host.Status, allowIncoming: false, unattendedEnabled: false);
        Assert.False(vm.AllowIncoming);
        Assert.Equal(new[] { false, true }, allowCalls);
    }

    [Fact]
    public async Task ActiveSessions_RefreshSummaryAndEndAll()
    {
        TestUiDispatcher.WaitReady();

        var (host, port) = await StartHostAsync();
        await using var _host = host;
        var vm = CreateHome(host);

        await using var alice = await ConnectDirectAsync(host, port, "Alice");
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "Alice session active");
        vm.Refresh(host.Status, true, false);

        Assert.True(vm.HasActiveSessions);
        var single = Assert.Single(vm.ActiveSessions);
        Assert.Equal("Alice", single.ControllerName);
        Assert.Equal("Alice connected via direct", vm.ActiveSessionsSummary);
        Assert.True(vm.CanSendFiles);
        Assert.True(vm.EndAllSessionsCommand.CanExecute(null));
        Assert.Equal("Chat", single.ChatButtonText);
        Assert.Equal($"Direct {MiddleDot} One-time code", single.Subtitle);
        Assert.True(single.CanOfferFiles);

        await using var bob = await ConnectDirectAsync(host, port, "Bob");
        await using var viewer = await ConnectDirectAsync(host, port, "Viewer", viewOnly: true);
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 3, what: "three sessions active");
        vm.Refresh(host.Status, true, false);

        Assert.Equal("3 remote sessions active", vm.ActiveSessionsSummary);
        Assert.Equal(3, vm.ActiveSessions.Count);
        var viewOnly = vm.ActiveSessions.Single(s => s.ControllerName == "Viewer");
        Assert.True(viewOnly.ViewOnly);
        Assert.False(viewOnly.CanOfferFiles);
        Assert.Contains("View only", viewOnly.Subtitle);
        Assert.True(vm.CanSendFiles);

        vm.EndAllSessionsCommand.Execute(null);
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 0, what: "all sessions ended");
        vm.Refresh(host.Status, true, false);

        Assert.False(vm.HasActiveSessions);
        Assert.Empty(vm.ActiveSessions);
        Assert.Equal("0 remote sessions active", vm.ActiveSessionsSummary);
        Assert.False(vm.CanSendFiles);
        Assert.False(vm.EndAllSessionsCommand.CanExecute(null));
    }

    [Fact]
    public async Task ViewOnlySession_BlocksFileSendWithNotice()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("home-viewonly-send");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var (host, port) = await StartHostAsync(Path.Combine(root, "host-received"));
            await using var _host = host;
            await using var controller = await ConnectDirectAsync(host, port, "ViewOnly Controller", controllerReceive, viewOnly: true);
            await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "view-only session active");
            var vm = CreateHome(host);
            vm.Refresh(host.Status, true, false);

            var session = Assert.Single(vm.ActiveSessions);
            Assert.True(session.ViewOnly);
            Assert.False(vm.CanSendFiles);

            var file = Path.Combine(source, "blocked.txt");
            await File.WriteAllTextAsync(file, "blocked");
            await vm.SendFilesAsync(session.Id, [file]);

            Assert.Equal("File transfer is unavailable in view-only sessions.", vm.Notice);
            Assert.False(vm.IsSendingFile);
            Assert.True(!Directory.Exists(controllerReceive) || Directory.GetFiles(controllerReceive, "*", SearchOption.AllDirectories).Length == 0);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task SendFiles_ReportsCompletionPartialAndFailureNotices()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("home-send-files");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var (host, port) = await StartHostAsync(hostReceive);
            await using var _host = host;
            await using var controller = await ConnectDirectAsync(
                host,
                port,
                "Alice",
                controllerReceive,
                configure: c => c.HostFileOffered += offer => offer.Accept());
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Alice");

            var vm = CreateHome(host);
            vm.Refresh(host.Status, true, false);
            Assert.True(vm.CanSendFiles);

            var notices = new ConcurrentQueue<string>();
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(HomeViewModel.Notice) && !string.IsNullOrEmpty(vm.Notice))
                {
                    notices.Enqueue(vm.Notice);
                }
            };

            var payload = new byte[150_000];
            new Random(42).NextBytes(payload);
            var one = Path.Combine(source, "one.bin");
            await File.WriteAllBytesAsync(one, payload);

            await vm.SendFilesAsync(sessionId, [one]);
            Assert.Equal("File sent to Alice.", vm.Notice);
            Assert.False(vm.IsSendingFile);
            Assert.True(vm.CanSendFiles);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(controllerReceive, "one.bin")));
            Assert.Contains($"Sending one.bin to Alice{Ellipsis}", notices);

            var two = Path.Combine(source, "two.txt");
            var three = Path.Combine(source, "three.txt");
            await File.WriteAllTextAsync(two, "two");
            await File.WriteAllTextAsync(three, "three");
            await vm.SendFilesAsync(sessionId, [two, three]);
            Assert.Equal("Sent 2 files to Alice.", vm.Notice);
            Assert.Equal("two", await File.ReadAllTextAsync(Path.Combine(controllerReceive, "two.txt")));
            Assert.Equal("three", await File.ReadAllTextAsync(Path.Combine(controllerReceive, "three.txt")));
            Assert.Contains($"Sending two.txt (1/2) to Alice{Ellipsis}", notices);
            Assert.Contains($"Sending three.txt (2/2) to Alice{Ellipsis}", notices);

            var good = Path.Combine(source, "good.txt");
            await File.WriteAllTextAsync(good, "good");
            var missing = Path.Combine(source, "missing.bin");
            await vm.SendFilesAsync(sessionId, [good, missing]);
            Assert.Equal("Sent 1 of 2 files to Alice; 1 failed.", vm.Notice);
            Assert.True(File.Exists(Path.Combine(controllerReceive, "good.txt")));
            Assert.Contains($"Sending missing.bin (2/2) to Alice{Ellipsis}", notices);

            await vm.SendFilesAsync(sessionId, [missing]);
            Assert.Equal("File not sent: missing.bin: The file no longer exists.", vm.Notice);
            Assert.False(vm.IsSendingFile);
            Assert.True(vm.CanSendFiles);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task SendFiles_UnknownAndEndedSessionsReportErrors()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("home-send-errors");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var file = Path.Combine(source, "report.txt");
            await File.WriteAllTextAsync(file, "report");

            var (host, port) = await StartHostAsync(Path.Combine(root, "host-received"));
            await using var _host = host;
            var controller = await ConnectDirectAsync(host, port, "Bob", controllerReceive);
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Bob");
            var vm = CreateHome(host);
            vm.Refresh(host.Status, true, false);

            // Unknown session id: the session is gone before the queue starts.
            await vm.SendFilesAsync(Guid.NewGuid(), [file]);
            Assert.Equal("File not sent: the session ended", vm.Notice);
            Assert.False(vm.IsSendingFile);
            Assert.True(vm.CanSendFiles); // Home still has the stale session snapshot

            // An ended session that Home still lists fails through the host service.
            await controller.DisconnectAsync();
            await controller.DisposeAsync();
            await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 0, what: "session ended");
            await vm.SendFilesAsync(sessionId, [file]);
            Assert.Equal("File not sent: report.txt: That session is no longer active.", vm.Notice);
            Assert.False(vm.IsSendingFile);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task SendFiles_IgnoresEmptyQueueAndErrorsOnlyWhenNotSending()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("home-send-idle");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var (host, port) = await StartHostAsync(hostReceive);
            await using var _host = host;
            await using var controller = await ConnectDirectAsync(
                host,
                port,
                "Alice",
                controllerReceive,
                configure: c => c.HostFileOffered += offer => offer.Accept());
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Alice");
            var vm = CreateHome(host);
            vm.Refresh(host.Status, true, false);

            var file = Path.Combine(source, "item.bin");
            var payload = new byte[200_000];
            new Random(7).NextBytes(payload);
            await File.WriteAllBytesAsync(file, payload);

            // An empty queue is a no-op.
            await vm.SendFilesAsync(sessionId, []);
            Assert.Equal(string.Empty, vm.Notice);
            Assert.False(vm.IsSendingFile);

            // While a send is running the queue is busy and transient file errors are ignored.
            var sawSending = false;
            var canSendDuringSend = true;
            var ignoredError = false;
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(HomeViewModel.IsSendingFile) && vm.IsSendingFile && !sawSending)
                {
                    sawSending = true;
                    canSendDuringSend = vm.CanSendFiles;
                    vm.ShowFileError("ignored while sending");
                    ignoredError = vm.Notice == "File not sent: ignored while sending";
                }
            };

            await vm.SendFilesAsync(sessionId, [file]);
            Assert.True(sawSending);
            Assert.False(canSendDuringSend);
            Assert.False(ignoredError);
            Assert.Equal("File sent to Alice.", vm.Notice);
            Assert.False(vm.IsSendingFile);
            Assert.True(vm.CanSendFiles);

            // Once idle, file errors are shown in the notice area.
            vm.ShowFileError("disk full");
            Assert.Equal("File not sent: disk full", vm.Notice);
            Assert.True(vm.HasNotice);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }

    [Fact]
    public async Task SendFiles_CancelShowsProgressThenDismissClearsRetry()
    {
        TestUiDispatcher.WaitReady();

        var root = ViewModelTestHarness.NewTempDir("home-send-cancel");
        var hostReceive = Path.Combine(root, "host-received");
        var controllerReceive = Path.Combine(root, "controller-received");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);

        try
        {
            var (host, port) = await StartHostAsync(hostReceive);
            await using var _host = host;
            var offerSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var controller = await ConnectDirectAsync(
                host,
                port,
                "Alice",
                controllerReceive,
                configure: c => c.HostFileOffered += _ => offerSeen.TrySetResult());
            var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Alice");

            var vm = CreateHome(host);
            vm.Refresh(host.Status, true, false);
            var file = Path.Combine(source, "waiting.bin");
            await File.WriteAllBytesAsync(file, new byte[128_000]);

            var sendTask = vm.SendFilesAsync(sessionId, [file]);
            await ViewModelTestHarness.WaitUntilAsync(() => vm.IsSendingFile, what: "home send started");
            await offerSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(vm.HasFileSendProgress);
            Assert.True(vm.CanPauseFileSend);
            Assert.True(vm.CanCancelFileSend);
            Assert.Equal(0, vm.FileSendProgressPercent);

            vm.CancelFileSend();
            await sendTask;
            Assert.Equal("File send canceled.", vm.Notice);
            Assert.False(vm.IsSendingFile);
            Assert.False(vm.HasFileSendProgress);
            Assert.True(vm.CanRetryFileSend);
            Assert.True(vm.CanDismissFileSend);

            vm.DismissFileSend();
            Assert.Equal(string.Empty, vm.Notice);
            Assert.False(vm.HasNotice);
            Assert.False(vm.CanRetryFileSend);
            Assert.False(vm.CanDismissFileSend);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(root);
        }
    }
}
