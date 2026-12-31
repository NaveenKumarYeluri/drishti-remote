using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Tests.Services;

namespace DrishtiRemote.Tests.App;

public class UnattendedHostTests
{
    private sealed class HeadlessFixture : IAsyncDisposable
    {
        public HeadlessFixture(bool setPassword = true, bool configure = true)
        {
            Directory = ViewModelTestHarness.NewTempDir("headless");
            Store = new SettingsStore(Directory);
            Settings = AppSettings.CreateDefault();
            Settings.DeviceId = "123456789";
            Settings.DisplayName = "Headless Host";
            Settings.RelayUrl = "ws://127.0.0.1:47800";
            Settings.EnableRelay = false;
            Settings.EnableDirectListener = true;
            Settings.EnableLanDiscovery = false;
            Settings.AllowIncoming = true;
            Settings.AllowAttended = true;
            Port = TestPorts.GetFreeTcpPort();
            Settings.DirectPort = Port;
            if (setPassword)
            {
                Settings.SetUnattendedPassword("headless-pass-1");
            }

            if (configure)
            {
                Store.Save(Settings);
            }

            Host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
            Presence = new FakeHostPresence();
        }

        public string Directory { get; }
        public SettingsStore Store { get; }
        public AppSettings Settings { get; }
        public int Port { get; }
        public HostService Host { get; }
        public FakeHostPresence Presence { get; }

        public UnattendedHostRunner CreateRunner(
            Func<int, bool>? isProcessAlive = null,
            TimeSpan? pollInterval = null) =>
            new(
                Store,
                Host,
                Presence,
                "1.0.0-test",
                pollInterval ?? TimeSpan.FromMilliseconds(30),
                isProcessAlive);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Host.DisposeAsync();
            }
            finally
            {
                ViewModelTestHarness.TryDelete(Directory);
            }
        }
    }

    [Fact]
    public async Task RunAsync_StartsWithUnattendedOnlyConnectsWithPasswordAndPersistsHistory()
    {
        await using var fixture = new HeadlessFixture();
        var runner = fixture.CreateRunner();
        using var cts = new CancellationTokenSource();
        var runTask = runner.RunAsync(cts.Token);

        try
        {
            await ViewModelTestHarness.WaitUntilAsync(
                () => fixture.Host.IsRunning && fixture.Host.Status.DirectListening,
                what: "headless host listening");
            Assert.True(fixture.Presence.IsActive);

            // Attended one-time-code requests are refused immediately because headless mode has no approval UI.
            var attended = new ControllerService();
            await using var _attended = attended;
            var attendedResult = await attended.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{fixture.Port}",
                Secret = "ABCD-EFGH",
                AuthMode = ControlTypes.AuthCode,
                ControllerName = "Attended Controller",
            });
            Assert.False(attendedResult.Success);
            Assert.Equal(HandshakeErrors.ConnectionsDisabled, attendedResult.ErrorCode);

            // Unattended password still connects and gets an encrypted session.
            var controller = new ControllerService();
            await using var _controller = controller;
            var result = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{fixture.Port}",
                Secret = "headless-pass-1",
                AuthMode = ControlTypes.AuthPassword,
                ControllerName = "Unattended Controller",
            });
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("Headless Host", result.Info!.HostName);
            await ViewModelTestHarness.WaitUntilAsync(
                () => fixture.Host.Status.Sessions.Count == 1,
                what: "headless host session active");

            await controller.DisconnectAsync();
            await ViewModelTestHarness.WaitUntilAsync(
                () => fixture.Host.Status.Sessions.Count == 0,
                what: "headless host session ended");
            await ViewModelTestHarness.WaitUntilAsync(
                () =>
                {
                    var persisted = fixture.Store.Load();
                    return persisted.History.Any(entry =>
                        entry.Direction == "incoming" &&
                        entry.AuthMode == ControlTypes.AuthPassword &&
                        entry.Outcome == "completed");
                },
                what: "headless history persisted");
        }
        finally
        {
            cts.Cancel();
            var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(UnattendedHostRunner.ExitOk, exitCode);
        }

        Assert.False(fixture.Host.IsRunning);
        Assert.False(fixture.Presence.IsActive);
        Assert.Equal(1, fixture.Presence.ReleaseCount);
        Assert.Equal(1, fixture.Presence.AcquireCount);
    }

    [Fact]
    public async Task RunAsync_ReloadsSettingsAndRestartsHostWithoutReacquiringPresence()
    {
        await using var fixture = new HeadlessFixture();
        var runner = fixture.CreateRunner();
        using var cts = new CancellationTokenSource();
        var runTask = runner.RunAsync(cts.Token);
        try
        {
            await ViewModelTestHarness.WaitUntilAsync(
                () => fixture.Host.IsRunning && fixture.Host.Status.DirectListening,
                what: "headless host listening");

            var updated = fixture.Store.Load();
            updated.DisplayName = "Renamed Headless";
            updated.AllowIncoming = false;
            fixture.Store.Save(updated);

            await ViewModelTestHarness.WaitUntilAsync(
                () => fixture.Host.Status.DisplayName == "Renamed Headless" && !fixture.Host.Status.AcceptingConnections,
                what: "headless host reloaded settings");
            Assert.True(fixture.Presence.IsActive);
            Assert.Equal(1, fixture.Presence.AcquireCount);
            Assert.Equal(0, fixture.Presence.ReleaseCount);
        }
        finally
        {
            cts.Cancel();
            Assert.Equal(UnattendedHostRunner.ExitOk, await runTask.WaitAsync(TimeSpan.FromSeconds(8)));
        }

        Assert.False(fixture.Presence.IsActive);
    }

    [Fact]
    public async Task RunAsync_StopsWhenParentProcessEnds()
    {
        await using var fixture = new HeadlessFixture();
        var parentAlive = 1;
        var runner = fixture.CreateRunner(isProcessAlive: _ => Volatile.Read(ref parentAlive) != 0);
        var runTask = runner.RunAsync(CancellationToken.None, parentProcessId: 43210);

        await ViewModelTestHarness.WaitUntilAsync(
            () => fixture.Host.IsRunning,
            what: "headless host started");
        Volatile.Write(ref parentAlive, 0);

        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(UnattendedHostRunner.ExitOk, exitCode);
        Assert.False(fixture.Host.IsRunning);
        Assert.False(fixture.Presence.IsActive);
    }

    [Fact]
    public async Task RunAsync_ReturnsAlreadyRunningWhenAnotherHostOwnsTheSession()
    {
        await using var fixture = new HeadlessFixture(setPassword: false);
        fixture.Presence.ExternalActive = true;
        var runner = fixture.CreateRunner();

        var exitCode = await runner.RunAsync(CancellationToken.None);

        Assert.Equal(UnattendedHostRunner.ExitAlreadyRunning, exitCode);
        Assert.False(fixture.Host.IsRunning);
        Assert.Equal(0, fixture.Presence.AcquireCount);
        Assert.Empty(fixture.Host.Status.Sessions);
    }

    [Fact]
    public async Task NamedHostPresence_AllowsOneOwnerAndClearsOnDispose()
    {
        var name = $@"Local\DrishtiRemoteTest-{Guid.NewGuid():N}";
        var first = new NamedHostPresence(name);
        Assert.False(first.IsActive);
        using (var lease = first.TryAcquire())
        {
            Assert.NotNull(lease);
            Assert.True(first.IsActive);
            var second = new NamedHostPresence(name);
            Assert.True(second.IsActive);
            Assert.Null(second.TryAcquire());
        }

        Assert.False(first.IsActive);
        using var next = first.TryAcquire();
        Assert.NotNull(next);
        await Task.CompletedTask;
    }

    [Fact]
    public void AppCommandLine_ParsesModesAndOptions()
    {
        var host = AppCommandLine.Parse(
            ["--host", "--settings-directory", "C:\\Temp\\settings", "--log-directory", "C:\\Temp\\logs", "--parent-pid", "42"]);
        Assert.Null(host.Error);
        Assert.Equal(AppLaunchMode.HeadlessHost, host.Mode);
        Assert.Equal(Path.GetFullPath("C:\\Temp\\settings"), host.SettingsDirectory);
        Assert.Equal(Path.GetFullPath("C:\\Temp\\logs"), host.LogDirectory);
        Assert.Equal(42, host.ParentProcessId);

        var service = AppCommandLine.Parse(["--service", "--service-name", "MyDrishti"]);
        Assert.Null(service.Error);
        Assert.Equal(AppLaunchMode.WindowsService, service.Mode);
        Assert.Equal("MyDrishti", service.ServiceName);

        var gui = AppCommandLine.Parse(["--wait-for-pid", "99"]);
        Assert.Null(gui.Error);
        Assert.Equal(AppLaunchMode.Gui, gui.Mode);
        Assert.Equal(99, gui.WaitForProcessId);

        Assert.Equal(AppLaunchMode.Help, AppCommandLine.Parse(["--help"]).Mode);
        Assert.Equal("DrishtiRemoteHost", AppCommandLine.Parse([]).ServiceName);
    }

    [Fact]
    public void AppCommandLine_RejectsInvalidArguments()
    {
        Assert.NotNull(AppCommandLine.Parse(["--host", "--service"]).Error);
        Assert.NotNull(AppCommandLine.Parse(["--host", "--parent-pid", "0"]).Error);
        Assert.NotNull(AppCommandLine.Parse(["--host", "--parent-pid", "abc"]).Error);
        Assert.NotNull(AppCommandLine.Parse(["--host", "--settings-directory"]).Error);
        Assert.NotNull(AppCommandLine.Parse(["--bogus"]).Error);
    }
}
