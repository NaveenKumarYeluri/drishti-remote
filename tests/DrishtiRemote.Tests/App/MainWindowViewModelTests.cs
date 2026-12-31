using System.Collections.Concurrent;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;
using DrishtiRemote.Tests.Services;

namespace DrishtiRemote.Tests.App;

/// <summary>
/// Headless tests for <see cref="MainWindowViewModel"/>: navigation, hosting lifecycle, settings
/// apply/restart rules, consent/history flows, outgoing viewer creation, unread chat banner and
/// multi-session summaries.
/// </summary>
public class MainWindowViewModelTests
{
    private const string EmDash = "\u2014";

    private sealed class MainWindowTestEnvironment : IDisposable
    {
        public MainWindowTestEnvironment(
            IUpdateService? updateService = null,
            Action? requestAppExit = null,
            IHostPresence? hostPresence = null)
        {
            Directory = ViewModelTestHarness.NewTempDir("mvm");
            Store = new SettingsStore(Directory);
            Settings = AppSettings.CreateDefault();
            Settings.DeviceId = "123456789";
            Settings.DisplayName = "Test Host";
            Settings.ControllerName = "Test Controller";
            Settings.RelayUrl = "ws://127.0.0.1:47800";
            Settings.AllowIncoming = true;
            Settings.AllowAttended = true;
            Settings.EnableRelay = false;
            Settings.EnableDirectListener = true;
            Settings.EnableLanDiscovery = false;
            Port = TestPorts.GetFreeTcpPort();
            Settings.DirectPort = Port;
            Capture = new FakeScreenCapture();
            Input = new FakeInputSink();
            Clipboard = new FakeClipboard();
            Host = new HostService(Capture, Input, Clipboard);
            Window = new MainWindowViewModel(Store, Settings, Host, "1.0.0-test", updateService, requestAppExit, hostPresence);
        }

        public string Directory { get; }
        public SettingsStore Store { get; }
        public AppSettings Settings { get; }
        public FakeScreenCapture Capture { get; }
        public FakeInputSink Input { get; }
        public FakeClipboard Clipboard { get; }
        public HostService Host { get; }
        public int Port { get; }
        public MainWindowViewModel Window { get; }

        public void Dispose()
        {
            try
            {
                Window.Dispose();
            }
            finally
            {
                ViewModelTestHarness.TryDelete(Directory);
            }
        }
    }

    [Fact]
    public void Navigation_SwitchesPagesAndRefreshesOnSessionsSettingsAndHome()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;

        Assert.Equal("Home", mvm.SelectedPage);
        Assert.Same(mvm.Home, mvm.CurrentPage);
        Assert.True(mvm.IsHomeSelected);
        Assert.False(mvm.IsConnectSelected);

        mvm.NavigateCommand.Execute("Connect");
        Assert.Equal("Connect", mvm.SelectedPage);
        Assert.Same(mvm.Connect, mvm.CurrentPage);
        Assert.True(mvm.IsConnectSelected);
        Assert.False(mvm.IsHomeSelected);

        // Navigating to Sessions reloads persisted history.
        env.Settings.AddHistory(new SessionHistoryEntry
        {
            Direction = "incoming",
            PeerName = "Office PC",
            Mode = "direct",
            AuthMode = "code",
            Outcome = "completed",
            DurationSeconds = 5,
        });
        mvm.SelectedPage = "Sessions";
        Assert.Same(mvm.Sessions, mvm.CurrentPage);
        Assert.True(mvm.IsSessionsSelected);
        var row = Assert.Single(mvm.Sessions.Items);
        Assert.Equal("Office PC", row.PeerName);
        Assert.Equal("Incoming", row.DirectionLabel);
        Assert.Equal("Direct", row.ModeLabel);
        Assert.Equal("One-time code", row.AuthLabel);
        Assert.Equal("Completed", row.OutcomeLabel);

        // Navigating to Settings reloads fields from the current settings.
        env.Settings.DisplayName = "Renamed Host";
        mvm.SelectedPage = "Settings";
        Assert.Same(mvm.Settings, mvm.CurrentPage);
        Assert.True(mvm.IsSettingsSelected);
        Assert.Equal("Renamed Host", mvm.Settings.DisplayName);

        mvm.SelectedPage = "About";
        Assert.Same(mvm.About, mvm.CurrentPage);
        Assert.True(mvm.IsAboutSelected);
        Assert.False(mvm.IsSettingsSelected);

        // Navigating Home refreshes host-derived state.
        env.Settings.AllowIncoming = false;
        mvm.NavigateCommand.Execute("Home");
        Assert.Same(mvm.Home, mvm.CurrentPage);
        Assert.True(mvm.IsHomeSelected);
        Assert.False(mvm.Home.AllowIncoming);
        Assert.True(mvm.Home.IsPaused);
        Assert.Equal("Direct off", mvm.Home.DirectStateText);

        // Unknown, empty, or non-string page names are ignored.
        mvm.NavigateCommand.Execute("Bogus");
        mvm.SelectedPage = string.Empty;
        mvm.SelectedPage = null!;
        mvm.NavigateCommand.Execute(null);
        mvm.NavigateCommand.Execute(42);
        Assert.Equal("Home", mvm.SelectedPage);
        Assert.Same(mvm.Home, mvm.CurrentPage);
    }

    [Fact]
    public async Task StartAsync_StartsHostingAndPopulatesHome()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;

        await mvm.StartAsync();

        Assert.True(env.Host.IsRunning);
        Assert.True(env.Host.Status.DirectListening);
        Assert.True(mvm.Home.DirectOnline);
        Assert.Equal("Direct ready", mvm.Home.DirectStateText);
        Assert.Equal($"Listening for direct connections on TCP port {env.Port}.", mvm.Home.DirectDetail);
        Assert.Equal("123456789", mvm.Home.DeviceId);
        Assert.Equal("123 456 789", mvm.Home.FormattedDeviceId);
        Assert.Equal(env.Host.CurrentCode, mvm.Home.SecurityCode);
        Assert.True(mvm.Home.AllowIncoming);
        Assert.False(mvm.Home.IsPaused);
        Assert.Equal("Relay off", mvm.Home.RelayStateText);
        Assert.True(mvm.Home.RelayDisabled);
        Assert.Equal("LAN discovery off", mvm.Home.LanStateText);
        Assert.False(mvm.Home.UnattendedEnabled);
        Assert.Equal("Every connection needs the one-time code and your approval.", mvm.Home.UnattendedText);
        Assert.False(mvm.Home.HasActiveSessions);
        Assert.Equal("0 remote sessions active", mvm.Home.ActiveSessionsSummary);
        Assert.False(mvm.Home.CanSendFiles);
        Assert.False(mvm.HasActiveSession);
        Assert.Equal(string.Empty, mvm.ActiveSessionText);
        Assert.False(mvm.HasUnreadChat);
        Assert.Equal(string.Empty, mvm.UnreadChatText);
        Assert.False(mvm.EndSessionsCommand.CanExecute(null));
        Assert.False(mvm.OpenUnreadChatCommand.CanExecute(null));

        var oldCode = env.Host.CurrentCode;
        mvm.Home.RefreshCodeCommand.Execute(null);
        var newCode = env.Host.CurrentCode;
        Assert.NotEqual(oldCode, newCode);
        Assert.Equal(newCode, mvm.Home.SecurityCode);
        Assert.Equal("New security code generated. The previous code no longer works.", mvm.Home.Notice);

        // Start saved the settings and synced the controller name.
        var loaded = env.Store.Load();
        Assert.Equal("123456789", loaded.DeviceId);
        Assert.Equal("Test Host", loaded.DisplayName);
        Assert.Equal("Test Controller", mvm.Connect.ControllerName);
    }

    [Fact]
    public async Task ApplySettingsAsync_PersistsAndRestartsOnlyWhenHostOptionsChange()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();

        var initialCode = env.Host.CurrentCode;
        var stateChanges = 0;
        env.Host.StateChanged += () => Interlocked.Increment(ref stateChanges);
        var changesBefore = Volatile.Read(ref stateChanges);

        // Theme-only change is persisted and applied without restarting hosting.
        env.Settings.Theme = "Light";
        await mvm.ApplySettingsAsync();
        Assert.Equal("Light", env.Store.Load().Theme);
        Assert.True(env.Host.IsRunning);
        Assert.Equal(initialCode, env.Host.CurrentCode);
        Assert.Equal(changesBefore, Volatile.Read(ref stateChanges));

        // Connect.SyncFromSettings fills a blank controller name only.
        mvm.Connect.ControllerName = string.Empty;
        env.Settings.ControllerName = "Synced Controller";
        await mvm.ApplySettingsAsync();
        Assert.Equal("Synced Controller", mvm.Connect.ControllerName);
        Assert.Equal(initialCode, env.Host.CurrentCode);

        mvm.Connect.ControllerName = "Custom Controller";
        env.Settings.ControllerName = "Another Name";
        await mvm.ApplySettingsAsync();
        Assert.Equal("Custom Controller", mvm.Connect.ControllerName);
        Assert.Equal(initialCode, env.Host.CurrentCode);

        // Host-relevant changes restart hosting and rotate the code.
        env.Settings.DefaultJpegQuality = 80;
        env.Settings.DisplayName = "Renamed Host";
        await mvm.ApplySettingsAsync();
        var saved = env.Store.Load();
        Assert.Equal("Renamed Host", saved.DisplayName);
        Assert.Equal(80, saved.DefaultJpegQuality);
        Assert.True(env.Host.IsRunning);
        Assert.NotEqual(initialCode, env.Host.CurrentCode);
        await TestPorts.WaitUntilAsync(() => env.Host.Status.DirectListening, what: "direct listener restarted");
        Assert.Equal("Renamed Host", mvm.Settings.DisplayName);
        Assert.Equal(env.Host.CurrentCode, mvm.Home.SecurityCode);
        Assert.True(Volatile.Read(ref stateChanges) > changesBefore);

        // Toggling system-audio sharing also restarts hosting (it is a host option).
        var codeBeforeAudio = env.Host.CurrentCode;
        env.Settings.ShareAudio = true;
        await mvm.ApplySettingsAsync();
        Assert.True(env.Store.Load().ShareAudio);
        Assert.True(env.Host.IsRunning);
        Assert.NotEqual(codeBeforeAudio, env.Host.CurrentCode);
        await TestPorts.WaitUntilAsync(() => env.Host.Status.DirectListening, what: "direct listener restarted for audio");

        // Toggling direct P2P hole punching likewise restarts hosting.
        var codeBeforeP2P = env.Host.CurrentCode;
        env.Settings.EnableP2P = false;
        await mvm.ApplySettingsAsync();
        Assert.False(env.Store.Load().EnableP2P);
        Assert.True(env.Host.IsRunning);
        Assert.NotEqual(codeBeforeP2P, env.Host.CurrentCode);
        await TestPorts.WaitUntilAsync(() => env.Host.Status.DirectListening, what: "direct listener restarted for P2P");
    }

    [Fact]
    public async Task ApplySettingsAsync_StartsHostingWhenHostIsStopped()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        Assert.False(env.Host.IsRunning);

        await mvm.ApplySettingsAsync();

        Assert.True(env.Host.IsRunning);
        await TestPorts.WaitUntilAsync(() => env.Host.Status.DirectListening, what: "direct listener started");
        Assert.True(mvm.Home.DirectOnline);
        Assert.Equal("Direct ready", mvm.Home.DirectStateText);
        Assert.Equal(env.Host.CurrentCode, mvm.Home.SecurityCode);
        Assert.Equal("Test Host", env.Store.Load().DisplayName);
    }

    [Fact]
    public async Task SettingsSaveCommand_PersistsEditsAndRestartsHost()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();
        var initialCode = env.Host.CurrentCode;

        mvm.SelectedPage = "Settings";
        mvm.Settings.DisplayName = "Desk PC";
        mvm.Settings.ControllerName = "Laptop";
        mvm.Settings.SelectedTheme = "Light";
        mvm.Settings.Quality = 84;
        mvm.Settings.MaxFps = 20;
        mvm.Settings.ScalePercent = 80;

        await ViewModelTestHarness.RunAsync(mvm.Settings.SaveCommand);

        Assert.True(mvm.Settings.IsStatusSuccess);
        Assert.Equal("Settings saved and applied.", mvm.Settings.StatusMessage);
        var saved = env.Store.Load();
        Assert.Equal("Desk PC", saved.DisplayName);
        Assert.Equal("Laptop", saved.ControllerName);
        Assert.Equal("Light", saved.Theme);
        Assert.Equal(84, saved.DefaultJpegQuality);
        Assert.Equal(20, saved.DefaultMaxFps);
        Assert.Equal(0.8, saved.DefaultScale);
        Assert.Equal("Desk PC", env.Settings.DisplayName);
        Assert.NotEqual(initialCode, env.Host.CurrentCode);
        Assert.True(env.Host.IsRunning);
    }

    [Fact]
    public async Task SettingsPassword_EnablesUnattendedAndAllowsPasswordConnection()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();
        var initialCode = env.Host.CurrentCode;
        const string password = "correct horse battery";

        mvm.SelectedPage = "Settings";
        mvm.Settings.NewPassword = password;
        mvm.Settings.ConfirmPassword = "different password";
        await ViewModelTestHarness.RunAsync(mvm.Settings.SetPasswordCommand);
        Assert.True(mvm.Settings.IsStatusError);
        Assert.Contains("do not match", mvm.Settings.StatusMessage);
        Assert.False(env.Settings.UnattendedEnabled);

        mvm.Settings.NewPassword = password;
        mvm.Settings.ConfirmPassword = password;
        await ViewModelTestHarness.RunAsync(mvm.Settings.SetPasswordCommand);

        Assert.True(mvm.Settings.IsStatusSuccess);
        Assert.Contains("Unattended access enabled", mvm.Settings.StatusMessage);
        Assert.Equal(string.Empty, mvm.Settings.NewPassword);
        Assert.Equal(string.Empty, mvm.Settings.ConfirmPassword);
        Assert.True(mvm.Settings.UnattendedEnabled);
        Assert.True(env.Settings.UnattendedEnabled);
        Assert.NotNull(env.Settings.GetUnattendedVerifier());
        var saved = env.Store.Load();
        Assert.True(saved.UnattendedEnabled);
        Assert.NotNull(saved.GetUnattendedVerifier());
        Assert.NotEqual(initialCode, env.Host.CurrentCode);
        Assert.True(mvm.Home.UnattendedEnabled);
        Assert.Equal($"Unattended access is ON {EmDash} the saved password allows connections without approval.", mvm.Home.UnattendedText);

        // No consent handler is registered: the saved password must connect without approval.
        var controller = new ControllerService();
        controller.VideoFrameReceived += _ => { };
        try
        {
            var result = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{env.Port}",
                Secret = password,
                AuthMode = ControlTypes.AuthPassword,
                ControllerName = "Password Controller",
            });
            Assert.True(result.Success, result.ErrorMessage);

            await ViewModelTestHarness.WaitUntilAsync(() => mvm.HasActiveSession, what: "unattended session banner");
            Assert.Equal("Password Controller is controlling this PC via direct (unattended password).", mvm.ActiveSessionText);
            await controller.DisconnectAsync();
        }
        finally
        {
            await controller.DisposeAsync();
        }

        await ViewModelTestHarness.WaitUntilAsync(
            () => !mvm.HasActiveSession && env.Settings.History.Count == 1,
            what: "unattended session history recorded");
        var entry = env.Settings.History[0];
        Assert.Equal("incoming", entry.Direction);
        Assert.Equal("Password Controller", entry.PeerName);
        Assert.Equal(ControlTypes.AuthPassword, entry.AuthMode);
        Assert.Equal("completed", entry.Outcome);
    }

    [Fact]
    public async Task HomeAllowIncomingToggle_PersistsAndRestartsHost()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();
        Assert.True(env.Host.Status.AcceptingConnections);

        TestUiDispatcher.Invoke(() => mvm.Home.AllowIncoming = false);

        await ViewModelTestHarness.WaitUntilAsync(
            () => !env.Store.Load().AllowIncoming &&
                  env.Host.IsRunning &&
                  !env.Host.Status.AcceptingConnections &&
                  !env.Host.Status.DirectListening &&
                  !mvm.Settings.AllowIncoming &&
                  mvm.Home.IsPaused &&
                  mvm.Home.DirectStateText == "Direct off",
            what: "allow incoming persisted and host restarted");
        Assert.False(env.Settings.AllowIncoming);
        Assert.False(mvm.Home.AllowIncoming);
        Assert.False(mvm.Home.DirectOnline);
        Assert.Equal("Direct TCP listener is disabled in Settings.", mvm.Home.DirectDetail);

        TestUiDispatcher.Invoke(() => mvm.Home.AllowIncoming = true);
        await ViewModelTestHarness.WaitUntilAsync(
            () => env.Store.Load().AllowIncoming &&
                  env.Host.IsRunning &&
                  env.Host.Status.AcceptingConnections &&
                  env.Host.Status.DirectListening &&
                  mvm.Settings.AllowIncoming &&
                  mvm.Home.DirectOnline &&
                  mvm.Home.DirectStateText == "Direct ready",
            what: "allow incoming re-enabled and listener restarted");
        Assert.True(env.Settings.AllowIncoming);
        Assert.True(mvm.Home.AllowIncoming);
        Assert.False(mvm.Home.IsPaused);
        Assert.Equal($"Listening for direct connections on TCP port {env.Port}.", mvm.Home.DirectDetail);
    }

    [Fact]
    public async Task Consent_AllowsConnectionRecordsIncomingHistoryAndSessionBanner()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();

        var prompts = new ConcurrentQueue<ConsentPrompt>();
        mvm.ConsentRequested += prompt =>
        {
            prompts.Enqueue(prompt);
            prompt.Allow();
        };

        var controller = await ViewModelTestHarness.ConnectDirectAsync(env.Host, env.Port, "Alice");
        try
        {
            await ViewModelTestHarness.WaitUntilAsync(() => prompts.Count == 1, what: "consent prompt raised");
            Assert.True(prompts.TryDequeue(out var prompt));
            Assert.Equal("Alice", prompt!.ControllerName);
            Assert.Equal(ControlTypes.AuthCode, prompt.AuthMode);
            Assert.Equal(TransportKind.DirectTcp, prompt.TransportKind);
            Assert.False(prompt.ViewOnly);
            Assert.True(await prompt.Decision);

            await ViewModelTestHarness.WaitUntilAsync(
                () => mvm.HasActiveSession && mvm.Home.ActiveSessions.Count == 1 && mvm.Home.ActiveSessionsSummary.Length > 0,
                what: "active session banner and home list");
            Assert.Equal("Alice is controlling this PC via direct (one-time code).", mvm.ActiveSessionText);
            Assert.Equal("Alice connected via direct", mvm.Home.ActiveSessionsSummary);
            Assert.True(mvm.Home.CanSendFiles);
            Assert.True(mvm.EndSessionsCommand.CanExecute(null));
            Assert.True(mvm.Home.HasActiveSessions);
            Assert.Equal("Chat", mvm.Home.ActiveSessions[0].ChatButtonText);

            await controller.DisconnectAsync();
        }
        finally
        {
            await controller.DisposeAsync();
        }

        await ViewModelTestHarness.WaitUntilAsync(
            () => !mvm.HasActiveSession &&
                  mvm.Sessions.Items.Count == 1 &&
                  mvm.Home.ActiveSessions.Count == 0 &&
                  env.Store.Load().History.Count == 1,
            what: "incoming history persisted and banner cleared");

        var entry = env.Settings.History[0];
        Assert.Equal("incoming", entry.Direction);
        Assert.Equal("Alice", entry.PeerName);
        Assert.Equal("direct", entry.Mode);
        Assert.Equal(ControlTypes.AuthCode, entry.AuthMode);
        Assert.Equal("completed", entry.Outcome);
        var row = Assert.Single(mvm.Sessions.Items);
        Assert.Equal("Incoming", row.DirectionLabel);
        Assert.Equal("Alice", row.PeerName);
        Assert.Equal("Direct", row.ModeLabel);
        Assert.Equal("One-time code", row.AuthLabel);
        Assert.Equal("Completed", row.OutcomeLabel);
        Assert.Equal(string.Empty, mvm.ActiveSessionText);
        Assert.False(mvm.EndSessionsCommand.CanExecute(null));
        Assert.Equal("0 remote sessions active", mvm.Home.ActiveSessionsSummary);
    }

    [Fact]
    public async Task Consent_WithoutHandlerDeniesConnection()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();

        var controller = new ControllerService();
        controller.VideoFrameReceived += _ => { };
        try
        {
            var result = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{env.Port}",
                Secret = env.Host.CurrentCode,
                AuthMode = ControlTypes.AuthCode,
                ControllerName = "Denied Controller",
                ConnectTimeout = TimeSpan.FromSeconds(10),
            });

            Assert.False(result.Success);
            Assert.Contains("denied", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await controller.DisposeAsync();
        }

        Assert.False(mvm.HasActiveSession);
        Assert.Empty(env.Host.Status.Sessions);
    }

    [Fact]
    public async Task OutgoingConnect_OpensViewerSavesDeviceAndRecordsHistory()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();

        var remoteRoot = ViewModelTestHarness.NewTempDir("mvm-remote");
        var remotePort = TestPorts.GetFreeTcpPort();
        await using var remoteHost = await ViewModelTestHarness.StartHostAsync(
            ViewModelTestHarness.DirectHostOptions(remotePort, Path.Combine(remoteRoot, "received")),
            new FakeClipboard { Text = "remote" });

        try
        {
            ViewerViewModel? viewer = null;
            mvm.ViewerRequested += v => viewer = v;

            mvm.Connect.SelectDirectModeCommand.Execute(null);
            Assert.False(mvm.Connect.IsRelayMode);
            mvm.Connect.Target = $"127.0.0.1:{remotePort}";
            mvm.Connect.Secret = remoteHost.CurrentCode;
            mvm.Connect.ControllerName = "Test Controller";

            await ViewModelTestHarness.RunAsync(mvm.Connect.ConnectCommand);

            Assert.False(mvm.Connect.HasError, mvm.Connect.Error);
            Assert.Equal("Connected.", mvm.Connect.StatusText);
            Assert.Equal(string.Empty, mvm.Connect.Secret);
            Assert.NotNull(viewer);
            Assert.Equal("Test Host", viewer!.HostName);
            Assert.Equal("Direct connection", viewer.TransportLabel);
            Assert.Equal("One-time code", viewer.AuthLabel);
            Assert.True(viewer.IsConnected);

            var savedDevice = Assert.Single(env.Settings.SavedDevices);
            Assert.Equal("Test Host", savedDevice.Name);
            Assert.Equal("direct", savedDevice.Mode);
            Assert.Equal($"127.0.0.1:{remotePort}", savedDevice.DirectAddress);
            Assert.Single(mvm.Connect.SavedDevices);

            await viewer.DisposeAsync();
            await ViewModelTestHarness.WaitUntilAsync(
                () => mvm.Sessions.Items.Count == 1 && env.Store.Load().History.Count == 1,
                what: "outgoing history persisted");

            var entry = env.Settings.History[0];
            Assert.Equal("outgoing", entry.Direction);
            Assert.Equal("Test Host", entry.PeerName);
            Assert.Equal("direct", entry.Mode);
            Assert.Equal(ControlTypes.AuthCode, entry.AuthMode);
            Assert.Equal("completed", entry.Outcome);
            var row = Assert.Single(mvm.Sessions.Items);
            Assert.Equal("Outgoing", row.DirectionLabel);
            Assert.Equal("Test Host", row.PeerName);
            Assert.Equal("Direct", row.ModeLabel);
            Assert.Equal("One-time code", row.AuthLabel);
            Assert.Equal("Completed", row.OutcomeLabel);
        }
        finally
        {
            ViewModelTestHarness.TryDelete(remoteRoot);
        }
    }

    [Fact]
    public async Task OutgoingConnect_WithoutViewerHandlerDisposesViewerAndRecordsHistory()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();

        var remoteRoot = ViewModelTestHarness.NewTempDir("mvm-remote-nohandler");
        var remotePort = TestPorts.GetFreeTcpPort();
        await using var remoteHost = await ViewModelTestHarness.StartHostAsync(
            ViewModelTestHarness.DirectHostOptions(remotePort, Path.Combine(remoteRoot, "received")),
            new FakeClipboard { Text = "remote" });

        try
        {
            // No ViewerRequested subscriber: the created viewer is disposed right away.
            mvm.Connect.SelectDirectModeCommand.Execute(null);
            mvm.Connect.Target = $"127.0.0.1:{remotePort}";
            mvm.Connect.Secret = remoteHost.CurrentCode;
            await ViewModelTestHarness.RunAsync(mvm.Connect.ConnectCommand);

            Assert.False(mvm.Connect.HasError, mvm.Connect.Error);
            Assert.Equal("Connected.", mvm.Connect.StatusText);

            await ViewModelTestHarness.WaitUntilAsync(
                () => mvm.Sessions.Items.Count == 1 && env.Store.Load().History.Count == 1,
                what: "history recorded after auto-disposed viewer");
            Assert.Equal("Outgoing", mvm.Sessions.Items[0].DirectionLabel);
            Assert.Equal("completed", env.Settings.History[0].Outcome);
            await TestPorts.WaitUntilAsync(
                () => remoteHost.Status.Sessions.Count == 0,
                what: "remote session closed after auto-disposed viewer");
        }
        finally
        {
            ViewModelTestHarness.TryDelete(remoteRoot);
        }
    }

    [Fact]
    public async Task UnreadChatBanner_UpdatesAndOpensHostChat()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();
        mvm.ConsentRequested += prompt => prompt.Allow();

        await using var controller = await ViewModelTestHarness.ConnectDirectAsync(env.Host, env.Port, "Alice");
        var sessionId = await ViewModelTestHarness.WaitForSessionAsync(env.Host, "Alice");
        await ViewModelTestHarness.WaitUntilAsync(
            () => mvm.HasActiveSession && mvm.Home.ActiveSessions.Count == 1,
            what: "active session visible");

        Assert.False(mvm.HasUnreadChat);
        Assert.Equal(string.Empty, mvm.UnreadChatText);
        Assert.False(mvm.OpenUnreadChatCommand.CanExecute(null));
        Assert.Equal(string.Empty, mvm.Home.Notice);

        var first = await controller.SendChatAsync("hello");
        Assert.True(first.Success, first.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => mvm.HasUnreadChat &&
                  mvm.UnreadChatText.Length > 0 &&
                  mvm.Home.Notice.Length > 0 &&
                  mvm.Home.ActiveSessions[0].UnreadChatCount == 1,
            what: "unread chat banner and home notice");
        Assert.Equal("Alice sent a new chat message.", mvm.UnreadChatText);
        Assert.Equal("New chat message from Alice.", mvm.Home.Notice);
        Assert.Equal("Chat (1)", mvm.Home.ActiveSessions[0].ChatButtonText);
        Assert.True(mvm.OpenUnreadChatCommand.CanExecute(null));

        var second = await controller.SendChatAsync("again");
        Assert.True(second.Success, second.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => mvm.UnreadChatText == "Alice sent 2 chat messages.",
            what: "unread chat text updated to two messages");
        Assert.Equal(2, env.Host.GetUnreadChatCount(sessionId));
        Assert.Equal("Chat (2)", mvm.Home.ActiveSessions[0].ChatButtonText);

        HostChatViewModel? opened = null;
        mvm.HostChatRequested += chat => opened = chat;

        // Single unread session opens its chat window without changing pages.
        mvm.NavigateCommand.Execute("Connect");
        mvm.OpenUnreadChatCommand.Execute(null);
        Assert.NotNull(opened);
        Assert.Equal("Chat - Alice", opened!.WindowTitle);
        Assert.Equal(string.Empty, mvm.Home.Notice);
        Assert.Equal("Connect", mvm.SelectedPage);
        await ViewModelTestHarness.WaitUntilAsync(() => !mvm.HasUnreadChat, what: "opening chat clears unread banner");
        Assert.Equal(string.Empty, mvm.UnreadChatText);
        Assert.Equal(0, env.Host.GetUnreadChatCount(sessionId));
        Assert.Equal(2, opened.Lines.Count);
        Assert.Equal("hello", opened.Lines[0].Text);
        Assert.Equal("again", opened.Lines[1].Text);
        Assert.False(mvm.OpenUnreadChatCommand.CanExecute(null));
        opened.Dispose();
    }

    [Fact]
    public async Task ChatNotice_ClearsWhenSessionDisconnects()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();
        mvm.ConsentRequested += prompt => prompt.Allow();

        var controller = await ViewModelTestHarness.ConnectDirectAsync(env.Host, env.Port, "Alice");
        await ViewModelTestHarness.WaitUntilAsync(
            () => mvm.HasActiveSession,
            what: "active session visible");
        var sent = await controller.SendChatAsync("hello");
        Assert.True(sent.Success, sent.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => mvm.Home.Notice == "New chat message from Alice.",
            what: "incoming chat notice shown");

        await controller.DisconnectAsync();
        await controller.DisposeAsync();
        await ViewModelTestHarness.WaitUntilAsync(
            () => !mvm.HasActiveSession && env.Host.Status.Sessions.Count == 0,
            what: "session disconnected");
        await ViewModelTestHarness.WaitUntilAsync(
            () => !mvm.Home.HasNotice && mvm.Home.Notice == string.Empty,
            what: "chat notice cleared after disconnect");
        Assert.False(mvm.HasUnreadChat);
        Assert.Equal(string.Empty, mvm.UnreadChatText);
    }

    [Fact]
    public async Task MultipleSessions_SummariesUnreadBannerAndEndAll()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();
        mvm.ConsentRequested += prompt => prompt.Allow();

        await using var alice = await ViewModelTestHarness.ConnectDirectAsync(env.Host, env.Port, "Alice");
        await using var bob = await ViewModelTestHarness.ConnectDirectAsync(env.Host, env.Port, "Bob");
        await ViewModelTestHarness.WaitUntilAsync(
            () => env.Host.Status.Sessions.Count == 2 &&
                  mvm.HasActiveSession &&
                  mvm.Home.ActiveSessions.Count == 2 &&
                  mvm.ActiveSessionText.Length > 0,
            what: "two sessions visible");

        Assert.Equal("2 remote sessions are active on this PC: Alice, Bob.", mvm.ActiveSessionText);
        Assert.Equal("2 remote sessions active", mvm.Home.ActiveSessionsSummary);
        Assert.True(mvm.EndSessionsCommand.CanExecute(null));
        Assert.All(mvm.Home.ActiveSessions, session => Assert.True(session.CanOfferFiles));

        var first = await alice.SendChatAsync("from alice");
        Assert.True(first.Success, first.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => mvm.HasUnreadChat && mvm.UnreadChatText == "Alice sent a new chat message.",
            what: "alice unread banner");

        var bobFirst = await bob.SendChatAsync("b1");
        Assert.True(bobFirst.Success, bobFirst.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => mvm.UnreadChatText == "2 sessions have unread chat messages: Alice (1), Bob (1).",
            what: "multi-session unread banner");

        var bobSecond = await bob.SendChatAsync("b2");
        Assert.True(bobSecond.Success, bobSecond.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => mvm.UnreadChatText == "2 sessions have unread chat messages: Alice (1), Bob (2).",
            what: "multi-session unread counts updated");

        // Multiple unread sessions cannot be resolved to one chat window, so Home is shown.
        mvm.NavigateCommand.Execute("Connect");
        var chatRequested = 0;
        mvm.HostChatRequested += _ => chatRequested++;
        mvm.OpenUnreadChatCommand.Execute(null);
        Assert.Equal(0, chatRequested);
        Assert.Equal("Home", mvm.SelectedPage);
        Assert.Same(mvm.Home, mvm.CurrentPage);

        mvm.EndSessionsCommand.Execute(null);
        await ViewModelTestHarness.WaitUntilAsync(
            () => env.Host.Status.Sessions.Count == 0 &&
                  !mvm.HasActiveSession &&
                  mvm.Home.ActiveSessions.Count == 0 &&
                  mvm.Sessions.Items.Count == 2 &&
                  env.Store.Load().History.Count == 2,
            what: "all sessions ended and both history entries persisted");

        var rows = mvm.Sessions.Items.ToArray();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row =>
        {
            Assert.Equal("Incoming", row.DirectionLabel);
            Assert.Equal("Direct", row.ModeLabel);
            Assert.Equal("One-time code", row.AuthLabel);
            Assert.Equal("Completed", row.OutcomeLabel);
        });
        Assert.Contains(rows, row => row.PeerName == "Alice");
        Assert.Contains(rows, row => row.PeerName == "Bob");
        Assert.Equal(string.Empty, mvm.ActiveSessionText);
        Assert.False(mvm.HasUnreadChat);
        Assert.Equal(string.Empty, mvm.UnreadChatText);
        Assert.False(mvm.EndSessionsCommand.CanExecute(null));
        Assert.Equal("0 remote sessions active", mvm.Home.ActiveSessionsSummary);
    }

    private sealed class FakeUpdateService : IUpdateService
    {
        public string CurrentVersion => "1.0.0-test";
        public string UpdatesDirectory => "C:\\fake-updates";
        public int CheckCalls { get; private set; }
        public int CleanupCalls { get; private set; }

        public Task<UpdateCheckResult> CheckForUpdatesAsync(bool includePrereleases, CancellationToken cancellationToken = default)
        {
            CheckCalls++;
            var release = new UpdateRelease
            {
                Version = "1.1.0",
                TagName = "v1.1.0",
                Notes = "New release",
                SizeBytes = 2048,
                DownloadUrl = $"https://github.com/NaveenKumarYeluri/drishti-remote/releases/download/v1.1.0/{UpdateConstants.WindowsAssetName}",
                ChecksumUrl = $"https://github.com/NaveenKumarYeluri/drishti-remote/releases/download/v1.1.0/{UpdateConstants.ChecksumAssetName}",
            };
            return Task.FromResult(UpdateCheckResult.UpdateAvailable(release, "Version 1.1.0 is available."));
        }

        public Task<UpdateStageResult> DownloadAndStageAsync(
            UpdateRelease release,
            IProgress<UpdateDownloadProgress>? progress,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(UpdateStageResult.Ok(release.Version, "zip", "payload", new string('a', 64)));

        public UpdateInstallResult LaunchInstaller(UpdateRelease release, UpdateStageResult staged) => UpdateInstallResult.Ok();

        public void CleanupOldUpdates() => CleanupCalls++;
    }

    [Fact]
    public async Task StartAsync_RunsOptInUpdateCheckAndRestartInstallerRequestsExit()
    {
        TestUiDispatcher.WaitReady();
        var service = new FakeUpdateService();
        var exits = 0;
        using var env = new MainWindowTestEnvironment(service, () => exits++);
        env.Settings.AutoCheckUpdates = true;

        await env.Window.StartAsync();

        await ViewModelTestHarness.WaitUntilAsync(
            () => service.CheckCalls == 1 &&
                  env.Window.Settings.Update.HasAvailableUpdate &&
                  env.Store.Load().LastUpdateCheckUtc is not null,
            what: "startup update check ran and was persisted");
        Assert.Equal(1, service.CleanupCalls);
        Assert.Equal("1.0.0-test", env.Window.Settings.Update.CurrentVersion);
        Assert.Equal("1.1.0", env.Window.Settings.Update.AvailableVersion);
        Assert.True(env.Store.Load().AutoCheckUpdates);

        await env.Window.Settings.Update.DownloadUpdateAsync();
        Assert.True(env.Window.Settings.Update.HasStagedUpdate);
        env.Window.Settings.Update.RestartAndInstallCommand.Execute(null);
        Assert.Equal(1, exits);
        Assert.Equal("Restarting to install version 1.1.0\u2026", env.Window.Settings.Update.StatusText);
    }

    [Fact]
    public async Task StartAsync_DoesNotRunUpdateChecksByDefault()
    {
        TestUiDispatcher.WaitReady();
        var service = new FakeUpdateService();
        using var env = new MainWindowTestEnvironment(service, () => { });
        Assert.False(env.Settings.AutoCheckUpdates);

        await env.Window.StartAsync();
        await Task.Delay(150);

        Assert.Equal(0, service.CheckCalls);
        Assert.Equal(1, service.CleanupCalls);
        Assert.False(env.Window.Settings.Update.HasAvailableUpdate);
        Assert.Equal("Never checked", env.Window.Settings.Update.LastCheckedText);
    }

    [Fact]
    public async Task StartAsync_SkipsHostingWhenExternalHostActiveAndResumesAfterItStops()
    {
        TestUiDispatcher.WaitReady();
        var presence = new FakeHostPresence { ExternalActive = true };
        using var env = new MainWindowTestEnvironment(hostPresence: presence);
        var mvm = env.Window;

        await mvm.StartAsync();

        Assert.False(env.Host.IsRunning);
        Assert.True(mvm.Home.IsManagedExternally);
        Assert.Contains("managed by the Windows service", mvm.Home.ExternalHostMessage);
        Assert.Equal("123456789", mvm.Home.DeviceId);
        Assert.Equal("123 456 789", mvm.Home.FormattedDeviceId);
        Assert.Equal("Managed by the external host", mvm.Home.CodeExpiresText);
        Assert.False(mvm.Home.CanCheckRelay);
        Assert.Equal(0, presence.AcquireCount);

        // Settings changes while externally hosted are saved for the external host and do not start a second host.
        env.Settings.DisplayName = "Edited While Headless";
        await mvm.ApplySettingsAsync();
        Assert.False(env.Host.IsRunning);
        Assert.True(mvm.Home.IsManagedExternally);
        Assert.Equal("Edited While Headless", env.Store.Load().DisplayName);

        // Once the external host ends, applying settings starts hosting in this window.
        presence.ExternalActive = false;
        await mvm.ApplySettingsAsync();
        Assert.True(env.Host.IsRunning);
        Assert.False(mvm.Home.IsManagedExternally);
        Assert.Equal(1, presence.AcquireCount);
        Assert.True(presence.IsActive);

        mvm.Dispose();
        Assert.False(env.Host.IsRunning);
        Assert.False(presence.IsActive);
        Assert.Equal(1, presence.ReleaseCount);
    }

    [Fact]
    public async Task Dispose_StopsHostAndIsIdempotent()
    {
        TestUiDispatcher.WaitReady();
        using var env = new MainWindowTestEnvironment();
        var mvm = env.Window;
        await mvm.StartAsync();
        Assert.True(env.Host.IsRunning);

        mvm.Dispose();
        Assert.False(env.Host.IsRunning);
        mvm.Dispose();
        Assert.False(env.Host.IsRunning);
    }
}
