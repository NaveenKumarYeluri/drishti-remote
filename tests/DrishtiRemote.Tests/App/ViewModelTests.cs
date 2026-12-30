using System.Net;
using System.Text.Json;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;
using DrishtiRemote.Tests.Services;

namespace DrishtiRemote.Tests.App;

public class SettingsViewModelTests
{
    private static (SettingsViewModel Vm, AppSettings Settings, Func<int> ApplyCount, Func<int> SaveCount) Create()
    {
        var settings = AppSettings.CreateDefault();
        settings.DisplayName = "Desk PC";
        settings.DeviceId = "123456789";
        var applyCount = 0;
        var saveCount = 0;
        var vm = new SettingsViewModel(
            () => settings,
            () =>
            {
                applyCount++;
                return Task.CompletedTask;
            },
            () => saveCount++);
        return (vm, settings, () => applyCount, () => saveCount);
    }

    private static async Task RunAsync(AsyncRelayCommand command, object? parameter = null)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EventArgs e)
        {
            if (!command.IsRunning)
            {
                finished.TrySetResult();
            }
        }

        command.CanExecuteChanged += OnChanged;
        try
        {
            command.Execute(parameter);
            if (!command.IsRunning)
            {
                return;
            }

            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            command.CanExecuteChanged -= OnChanged;
        }
    }

    [Fact]
    public void LoadFromSettings_PopulatesFieldsAndLabels()
    {
        var settings = AppSettings.CreateDefault();
        settings.DeviceId = "123456789";
        settings.DisplayName = "Desk PC";
        settings.ControllerName = "Laptop";
        settings.RelayUrl = "ws://127.0.0.1:47800";
        settings.ProxyUrl = "http://127.0.0.1:8080";
        settings.DirectPort = 49000;
        settings.DefaultJpegQuality = 82;
        settings.DefaultMaxFps = 24;
        settings.DefaultScale = 0.75;
        settings.Theme = "Light";

        var vm = new SettingsViewModel(() => settings, () => Task.CompletedTask, () => { });

        Assert.Equal("123456789", vm.DeviceId);
        Assert.Equal("123 456 789", vm.FormattedDeviceId);
        Assert.Equal("Desk PC", vm.DisplayName);
        Assert.Equal("Laptop", vm.ControllerName);
        Assert.Equal("ws://127.0.0.1:47800", vm.RelayUrl);
        Assert.Equal("http://127.0.0.1:8080", vm.ProxyUrl);
        Assert.Equal("49000", vm.DirectPortText);
        Assert.Equal("82", vm.QualityLabel);
        Assert.Equal("24 fps", vm.MaxFpsLabel);
        Assert.Equal("75%", vm.ScaleLabel);
        Assert.Equal("Light", vm.SelectedTheme);
        Assert.Equal(new[] { "Dark", "Light", "System" }, vm.Themes);
        Assert.False(vm.UnattendedEnabled);
        Assert.Contains("OFF", vm.UnattendedStatusText);
    }

    [Fact]
    public async Task Save_RejectsEmptyDisplayName()
    {
        var (vm, settings, applyCount, _) = Create();
        vm.DisplayName = "   ";

        await RunAsync(vm.SaveCommand);

        Assert.True(vm.IsStatusError);
        Assert.Contains("Display name cannot be empty", vm.StatusMessage);
        Assert.Equal(0, applyCount());
        Assert.Equal("Desk PC", settings.DisplayName);
    }

    [Fact]
    public async Task Save_RejectsInvalidProxyUrl()
    {
        var (vm, settings, applyCount, _) = Create();
        vm.ProxyUrl = "http://proxy.example.com:8080/path";

        await RunAsync(vm.SaveCommand);

        Assert.True(vm.IsStatusError);
        Assert.Contains("Proxy URL is not valid", vm.StatusMessage);
        Assert.Equal(0, applyCount());
        Assert.Equal(string.Empty, settings.ProxyUrl);
    }

    [Fact]
    public async Task Save_RejectsInvalidRelayUrlWhenRelayEnabled()
    {
        var (vm, settings, applyCount, _) = Create();
        vm.EnableRelay = true;
        vm.RelayUrl = "ftp://example.com";

        await RunAsync(vm.SaveCommand);

        Assert.True(vm.IsStatusError);
        Assert.Contains("Relay URL is not valid", vm.StatusMessage);
        Assert.Equal(0, applyCount());
        Assert.Equal(AppSettings.DefaultRelayUrl, settings.RelayUrl);
    }

    [Theory]
    [InlineData("80")]
    [InlineData("70000")]
    [InlineData("not-a-number")]
    [InlineData("")]
    public async Task Save_RejectsInvalidDirectPortWhenListenerEnabled(string portText)
    {
        var (vm, settings, applyCount, _) = Create();
        vm.EnableDirectListener = true;
        vm.DirectPortText = portText;

        await RunAsync(vm.SaveCommand);

        Assert.True(vm.IsStatusError);
        Assert.Contains("Direct port must be a number between 1024 and 65535", vm.StatusMessage);
        Assert.Equal(0, applyCount());
        Assert.Equal(AppSettings.DefaultDirectPort, settings.DirectPort);
    }

    [Fact]
    public async Task Save_TrimsNormalizesAndClampsValues()
    {
        var (vm, settings, applyCount, _) = Create();
        vm.DisplayName = "  " + new string('A', 80) + "  ";
        vm.ControllerName = "  My Laptop  ";
        vm.RelayUrl = " https://relay.example.com/ ";
        vm.ProxyUrl = " 127.0.0.1:3128 ";
        vm.DirectPortText = " 49000 ";
        vm.Quality = 300;
        vm.MaxFps = 1;
        vm.ScalePercent = 1;
        vm.SelectedTheme = "Unknown";
        vm.EnableLanDiscovery = false;
        vm.EnableP2P = false;
        vm.ShareAudio = true;
        vm.AutoAcceptFiles = true;
        vm.RecordingListLimit = 25;
        vm.Logs.DeleteDays = 14;
        vm.Logs.KeepFiles = 3;

        await RunAsync(vm.SaveCommand);

        Assert.True(vm.IsStatusSuccess, vm.StatusMessage);
        Assert.False(vm.IsStatusError);
        Assert.Equal("Settings saved and applied.", vm.StatusMessage);
        Assert.Equal(1, applyCount());
        Assert.Equal(new string('A', 64), settings.DisplayName);
        Assert.Equal("My Laptop", settings.ControllerName);
        Assert.Equal("wss://relay.example.com", settings.RelayUrl);
        Assert.Equal("http://127.0.0.1:3128", settings.ProxyUrl);
        Assert.Equal(49000, settings.DirectPort);
        Assert.Equal(95, settings.DefaultJpegQuality);
        Assert.Equal(5, settings.DefaultMaxFps);
        Assert.Equal(0.25, settings.DefaultScale);
        Assert.Equal("Dark", settings.Theme);
        Assert.False(settings.EnableLanDiscovery);
        Assert.False(settings.EnableP2P);
        Assert.True(settings.ShareAudio);
        Assert.True(settings.AutoAcceptFiles);
        Assert.Equal(25, settings.RecordingListLimit);
        Assert.Equal(14, settings.LogDeleteDays);
        Assert.Equal(3, settings.LogKeepFiles);
        Assert.Equal("95", vm.QualityLabel);
        Assert.Equal("5 fps", vm.MaxFpsLabel);
        Assert.Equal("25%", vm.ScaleLabel);
        Assert.Equal("Dark", vm.SelectedTheme);
    }

    [Fact]
    public void LoadFromSettings_ReflectsShareAudio()
    {
        var (vm, settings, _, _) = Create();
        Assert.False(vm.ShareAudio);

        settings.ShareAudio = true;
        vm.LoadFromSettings();

        Assert.True(vm.ShareAudio);
    }

    [Fact]
    public void LoadFromSettings_ReflectsEnableP2P()
    {
        var (vm, settings, _, _) = Create();
        Assert.True(vm.EnableP2P);

        settings.EnableP2P = false;
        vm.LoadFromSettings();

        Assert.False(vm.EnableP2P);
    }

    [Fact]
    public void LoadFromSettings_ReflectsAutoAcceptFilesAndRecordingLimit()
    {
        var (vm, settings, _, _) = Create();
        Assert.False(vm.AutoAcceptFiles);
        Assert.Equal(AppSettings.DefaultRecordingListLimit, vm.RecordingListLimit);

        settings.AutoAcceptFiles = true;
        settings.RecordingListLimit = 35;
        settings.LogDeleteDays = 10;
        settings.LogKeepFiles = 2;
        vm.LoadFromSettings();

        Assert.True(vm.AutoAcceptFiles);
        Assert.Equal(35, vm.RecordingListLimit);
        Assert.Equal(35, vm.Recordings.VisibleLimit);
        Assert.Equal(10, vm.Logs.DeleteDays);
        Assert.Equal(2, vm.Logs.KeepFiles);
    }

    [Fact]
    public async Task Save_WhenRelayAndListenerDisabled_IgnoresBadInputAndKeepsExistingEndpoints()
    {
        var (vm, settings, applyCount, _) = Create();
        settings.RelayUrl = "ws://relay.example.com:47800";
        settings.DirectPort = 47999;
        vm.EnableRelay = false;
        vm.EnableDirectListener = false;
        vm.RelayUrl = "ftp://bad";
        vm.DirectPortText = "not-a-port";

        await RunAsync(vm.SaveCommand);

        Assert.True(vm.IsStatusSuccess, vm.StatusMessage);
        Assert.Equal(1, applyCount());
        Assert.Equal("ws://relay.example.com:47800", settings.RelayUrl);
        Assert.Equal(47999, settings.DirectPort);
        Assert.False(settings.EnableRelay);
        Assert.False(settings.EnableDirectListener);
        Assert.Equal("47999", vm.DirectPortText);
    }

    [Fact]
    public async Task SetPassword_ValidatesLengthAndConfirmation()
    {
        var (vm, settings, applyCount, _) = Create();

        vm.NewPassword = "short";
        vm.ConfirmPassword = "short";
        await RunAsync(vm.SetPasswordCommand);
        Assert.True(vm.IsStatusError);
        Assert.Contains("at least 8 characters", vm.StatusMessage);
        Assert.Null(settings.UnattendedVerifier);
        Assert.Equal(0, applyCount());

        vm.NewPassword = "correct horse";
        vm.ConfirmPassword = "different horse";
        await RunAsync(vm.SetPasswordCommand);
        Assert.True(vm.IsStatusError);
        Assert.Contains("do not match", vm.StatusMessage);
        Assert.Null(settings.UnattendedVerifier);
        Assert.Equal(0, applyCount());
    }

    [Fact]
    public async Task SetPassword_StoresOnlyVerifierAndClearsInputs()
    {
        var (vm, settings, applyCount, _) = Create();
        var password = "correct horse battery";
        vm.NewPassword = password;
        vm.ConfirmPassword = password;

        await RunAsync(vm.SetPasswordCommand);

        Assert.True(vm.IsStatusSuccess, vm.StatusMessage);
        Assert.Equal(1, applyCount());
        Assert.True(vm.UnattendedEnabled);
        Assert.Contains("ON", vm.UnattendedStatusText);
        Assert.Equal(string.Empty, vm.NewPassword);
        Assert.Equal(string.Empty, vm.ConfirmPassword);
        Assert.True(settings.UnattendedEnabled);
        Assert.False(string.IsNullOrWhiteSpace(settings.UnattendedSalt));
        Assert.False(string.IsNullOrWhiteSpace(settings.UnattendedVerifier));
        Assert.NotNull(settings.GetUnattendedVerifier());

        var json = JsonSerializer.Serialize(settings);
        Assert.DoesNotContain(password, json);
    }

    [Fact]
    public async Task RemovePassword_ClearsVerifierAndDisablesUnattended()
    {
        var (vm, settings, applyCount, _) = Create();
        vm.NewPassword = "correct horse battery";
        vm.ConfirmPassword = "correct horse battery";
        await RunAsync(vm.SetPasswordCommand);

        await RunAsync(vm.RemovePasswordCommand);

        Assert.True(vm.IsStatusSuccess, vm.StatusMessage);
        Assert.Equal(2, applyCount());
        Assert.False(vm.UnattendedEnabled);
        Assert.Contains("OFF", vm.UnattendedStatusText);
        Assert.False(settings.UnattendedEnabled);
        Assert.Null(settings.UnattendedSalt);
        Assert.Null(settings.UnattendedVerifier);
        Assert.Null(settings.GetUnattendedVerifier());
    }

    [Fact]
    public async Task RegenerateDeviceId_ReplacesIdAndPersists()
    {
        var (vm, settings, applyCount, saveCount) = Create();
        var original = settings.DeviceId;

        await RunAsync(vm.RegenerateDeviceIdCommand);

        Assert.True(vm.IsStatusSuccess, vm.StatusMessage);
        Assert.Equal(1, saveCount());
        Assert.Equal(1, applyCount());
        Assert.NotEqual(original, settings.DeviceId);
        Assert.True(AppSettings.IsValidDeviceId(settings.DeviceId));
        Assert.Equal(settings.DeviceId, vm.DeviceId);
        Assert.Equal(2, vm.FormattedDeviceId.Count(c => c == ' '));
        Assert.Equal(11, vm.FormattedDeviceId.Length);
    }
}

public class ConnectViewModelTests
{
    private static (ConnectViewModel Vm, AppSettings Settings, Func<int> SaveCount) Create()
    {
        var settings = AppSettings.CreateDefault();
        settings.DirectPort = 47821;
        var saveCount = 0;
        var vm = new ConnectViewModel(
            () => settings,
            () => saveCount++,
            (_, _, _) => { });
        return (vm, settings, () => saveCount);
    }

    private static async Task RunAsync(AsyncRelayCommand command, object? parameter = null)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EventArgs e)
        {
            if (!command.IsRunning)
            {
                finished.TrySetResult();
            }
        }

        command.CanExecuteChanged += OnChanged;
        try
        {
            command.Execute(parameter);
            if (!command.IsRunning)
            {
                return;
            }

            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            command.CanExecuteChanged -= OnChanged;
        }
    }

    [Fact]
    public void Constructor_PopulatesControllerNameAndSavedDevices()
    {
        var settings = AppSettings.CreateDefault();
        settings.ControllerName = "";
        var now = DateTime.UtcNow;
        settings.SavedDevices =
        [
            new SavedDevice { DeviceId = "111111111", Name = "Old relay", Mode = "relay", LastConnectedUtc = now.AddHours(-2) },
            new SavedDevice { DeviceId = "", DirectAddress = "192.168.1.50:47821", Name = "", Mode = "direct", LastConnectedUtc = now.AddMinutes(-5) },
            new SavedDevice { DeviceId = "222222222", Name = "New relay", Mode = "relay", LastConnectedUtc = now.AddHours(-1) },
            new SavedDevice { DeviceId = "333333333", Name = "Bad direct", Mode = "direct", DirectAddress = null, LastConnectedUtc = now },
        ];

        var vm = new ConnectViewModel(() => settings, () => { }, (_, _, _) => { });

        Assert.Equal(settings.EffectiveControllerName, vm.ControllerName);
        Assert.True(vm.HasSavedDevices);
        Assert.Equal(3, vm.SavedDevices.Count);
        Assert.Equal("192.168.1.50:47821", vm.SavedDevices[0].Target);
        Assert.Equal("direct", vm.SavedDevices[0].Mode);
        Assert.Equal("Direct", vm.SavedDevices[0].ModeLabel);
        Assert.Equal("192.168.1.50:47821", vm.SavedDevices[0].Name);
        Assert.Equal("222222222", vm.SavedDevices[1].Target);
        Assert.Equal("relay", vm.SavedDevices[1].Mode);
        Assert.Equal("Relay", vm.SavedDevices[1].ModeLabel);
        Assert.Equal("New relay", vm.SavedDevices[1].Name);
        Assert.Equal("111111111", vm.SavedDevices[2].Target);
    }

    [Fact]
    public void ModeSelection_UpdatesLabelsAndWatermark()
    {
        var (vm, _, _) = Create();

        Assert.True(vm.IsRelayMode);
        Assert.False(vm.IsDirectMode);
        Assert.Equal("Remote device ID", vm.TargetLabel);
        Assert.Equal("9-digit ID, e.g. 123456789", vm.TargetWatermark);

        vm.SelectDirectModeCommand.Execute(null);
        Assert.False(vm.IsRelayMode);
        Assert.True(vm.IsDirectMode);
        Assert.Equal("Host address", vm.TargetLabel);
        Assert.Contains("192.168.1.20:47821", vm.TargetWatermark);

        vm.SelectRelayModeCommand.Execute(null);
        Assert.True(vm.IsRelayMode);
    }

    [Fact]
    public void AuthSelection_UpdatesHintsAndClearsSecret()
    {
        var (vm, _, _) = Create();
        vm.Secret = "ABCD1234";
        Assert.Equal("ABCD-1234", vm.Secret);

        vm.SelectPasswordCommand.Execute(null);
        Assert.True(vm.UsePassword);
        Assert.False(vm.UseCode);
        Assert.Equal("Unattended password", vm.SecretWatermark);
        Assert.Equal('\u25CF', vm.SecretMaskChar);
        Assert.Contains("unattended access", vm.AuthHint, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, vm.Secret);

        vm.SelectCodeCommand.Execute(null);
        Assert.False(vm.UsePassword);
        Assert.True(vm.UseCode);
        Assert.Equal("XXXX-XXXX", vm.SecretWatermark);
        Assert.Equal('\0', vm.SecretMaskChar);
        Assert.Contains("8-character", vm.AuthHint);
    }

    [Fact]
    public void CodeSecret_AutoFormatsUppercaseHyphenAndLength()
    {
        var (vm, _, _) = Create();

        vm.Secret = "abcd";
        Assert.Equal("ABCD", vm.Secret);
        vm.Secret = "abcd2";
        Assert.Equal("ABCD-2", vm.Secret);
        vm.Secret = "abcd2345";
        Assert.Equal("ABCD-2345", vm.Secret);
        vm.Secret = "abcd23456";
        Assert.Equal("ABCD-2345", vm.Secret);
        vm.Secret = " abcd-2345 ";
        Assert.Equal("ABCD-2345", vm.Secret);
        vm.Secret = "ab!cd@2345";
        Assert.Equal("ABCD-2345", vm.Secret);
        vm.Secret = "";
        Assert.Equal(string.Empty, vm.Secret);
    }

    [Fact]
    public void PasswordSecret_IsNotAutoFormattedOrLimited()
    {
        var (vm, _, _) = Create();
        vm.SelectPasswordCommand.Execute(null);

        vm.Secret = "  My long-Password 123  ";

        Assert.Equal("  My long-Password 123  ", vm.Secret);
    }

    [Fact]
    public void PrefillDirect_SetsDirectModeAndClearsSecretAndError()
    {
        var (vm, _, _) = Create();
        vm.Secret = "ABCD1234";

        vm.PrefillDirect("192.168.1.20:49000");

        Assert.True(vm.IsDirectMode);
        Assert.Equal("192.168.1.20:49000", vm.Target);
        Assert.Equal(string.Empty, vm.Secret);
        Assert.Equal(string.Empty, vm.Error);
        Assert.False(vm.HasError);
    }

    [Fact]
    public void SavedDeviceCommands_PrefillAndRemoveEntries()
    {
        var settings = AppSettings.CreateDefault();
        settings.SavedDevices =
        [
            new SavedDevice { DeviceId = "123456789", Name = "Office PC", Mode = "relay" },
            new SavedDevice { DeviceId = "", DirectAddress = "192.168.1.50:47821", Name = "Home PC", Mode = "direct" },
        ];
        var saves = 0;
        var vm = new ConnectViewModel(() => settings, () => saves++, (_, _, _) => { });

        var directRow = vm.SavedDevices.Single(r => r.Mode == "direct");
        vm.UseSavedDeviceCommand.Execute(directRow);
        Assert.True(vm.IsDirectMode);
        Assert.Equal("192.168.1.50:47821", vm.Target);
        Assert.Equal("Home PC", directRow.Name);

        var relayRow = vm.SavedDevices.Single(r => r.Mode == "relay");
        vm.UseSavedDeviceCommand.Execute(relayRow);
        Assert.True(vm.IsRelayMode);
        Assert.Equal("123456789", vm.Target);

        vm.RemoveSavedDeviceCommand.Execute(directRow);
        Assert.Equal(1, saves);
        Assert.Single(settings.SavedDevices);
        Assert.Equal("123456789", settings.SavedDevices[0].DeviceId);
        Assert.Single(vm.SavedDevices);
        Assert.Equal("relay", vm.SavedDevices[0].Mode);
    }

    [Fact]
    public void SyncFromSettings_FillsBlankControllerNameOnly()
    {
        var settings = AppSettings.CreateDefault();
        settings.ControllerName = "First";
        var vm = new ConnectViewModel(() => settings, () => { }, (_, _, _) => { });
        Assert.Equal("First", vm.ControllerName);

        vm.ControllerName = "";
        settings.ControllerName = "Second";
        vm.SyncFromSettings();
        Assert.Equal("Second", vm.ControllerName);

        vm.ControllerName = "Custom";
        settings.ControllerName = "Third";
        vm.SyncFromSettings();
        Assert.Equal("Custom", vm.ControllerName);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("12345678a")]
    [InlineData("123 456 78")]
    [InlineData("1234567890")]
    public async Task Connect_RejectsInvalidRelayDeviceId(string target)
    {
        var (vm, _, saveCount) = Create();
        vm.Target = target;
        vm.Secret = "ABCD1234";

        await RunAsync(vm.ConnectCommand);

        Assert.True(vm.HasError);
        Assert.Contains("9-digit ID", vm.Error);
        Assert.Equal(string.Empty, vm.StatusText);
        Assert.Equal(0, saveCount());
    }

    [Fact]
    public async Task Connect_RejectsMissingCodeOrPassword()
    {
        var (vm, _, saveCount) = Create();
        vm.Target = "123 456 789";
        vm.Secret = "   ";

        await RunAsync(vm.ConnectCommand);
        Assert.True(vm.HasError);
        Assert.Contains("8-character security code", vm.Error);
        Assert.Equal(0, saveCount());

        vm.Target = "123 456 789";
        vm.SelectPasswordCommand.Execute(null);
        await RunAsync(vm.ConnectCommand);
        Assert.True(vm.HasError);
        Assert.Contains("unattended password", vm.Error);
        Assert.Equal(0, saveCount());
    }

    [Theory]
    [InlineData("")]
    [InlineData("host with spaces")]
    [InlineData("host:99999")]
    [InlineData("ftp://host:47821")]
    public async Task Connect_RejectsInvalidDirectAddress(string target)
    {
        var (vm, _, saveCount) = Create();
        vm.SelectDirectModeCommand.Execute(null);
        vm.Target = target;
        vm.Secret = "ABCD1234";

        await RunAsync(vm.ConnectCommand);

        Assert.True(vm.HasError);
        Assert.Contains("valid host address", vm.Error);
        Assert.Equal(string.Empty, vm.StatusText);
        Assert.Equal(0, saveCount());
    }

    [Fact]
    public async Task TargetChange_ClearsError()
    {
        var (vm, _, _) = Create();
        vm.Target = "123";
        vm.Secret = "ABCD1234";
        await RunAsync(vm.ConnectCommand);
        Assert.True(vm.HasError);

        vm.Target = "123456789";
        Assert.False(vm.HasError);
        Assert.Equal(string.Empty, vm.Error);
    }

    [Fact]
    public async Task ViewOnly_ToggleDefaultsOffAndClearsError()
    {
        var (vm, _, _) = Create();
        Assert.False(vm.IsViewOnly);

        vm.Target = "123";
        vm.Secret = "ABCD1234";
        await RunAsync(vm.ConnectCommand);
        Assert.True(vm.HasError);

        vm.IsViewOnly = true;
        Assert.True(vm.IsViewOnly);
        Assert.False(vm.HasError);
        Assert.Equal(string.Empty, vm.Error);
    }

    [Fact]
    public async Task ViewOnly_ConnectRequestCarriesFlagAndResultsInViewOnlySession()
    {
        var port = TestPorts.GetFreeTcpPort();
        await using var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
        host.ConsentRequested += prompt => prompt.Allow();
        await host.StartAsync(new HostOptions
        {
            DeviceId = "123456789",
            DisplayName = "Test Host",
            ListenAddress = IPAddress.Loopback,
            DirectPort = port,
            EnableRelay = false,
            EnableLanDiscovery = false,
            EnableDirectListener = true,
            AllowIncoming = true,
            AllowAttended = true,
            ApprovalTimeout = TimeSpan.FromSeconds(5),
            CodeRotationInterval = TimeSpan.FromMinutes(10),
        });
        await TestPorts.WaitUntilAsync(() => host.Status.DirectListening, what: "direct listener started");

        var settings = AppSettings.CreateDefault();
        settings.DirectPort = port;
        var saves = 0;
        ControllerService? connectedController = null;
        ControllerSessionInfo? connectedInfo = null;
        ControllerConnectRequest? connectRequest = null;
        var vm = new ConnectViewModel(
            () => settings,
            () => saves++,
            (controller, info, request) =>
            {
                connectedController = controller;
                connectedInfo = info;
                connectRequest = request;
            });

        try
        {
            vm.SelectDirectModeCommand.Execute(null);
            vm.Target = $"127.0.0.1:{port}";
            vm.Secret = host.CurrentCode;
            vm.IsViewOnly = true;

            await RunAsync(vm.ConnectCommand);

            Assert.False(vm.HasError, vm.Error);
            Assert.Equal("Connected.", vm.StatusText);
            Assert.True(vm.IsViewOnly);
            Assert.Equal(1, saves);
            Assert.NotNull(connectRequest);
            Assert.True(connectRequest!.ViewOnly);
            Assert.NotNull(connectedInfo);
            Assert.True(connectedInfo!.ViewOnly);
            Assert.False(connectedInfo.SupportsClipboard);
            Assert.False(connectedInfo.SupportsFileTransfer);
            Assert.NotNull(connectedController);
            Assert.True(connectedController!.IsViewOnly);
        }
        finally
        {
            if (connectedController is not null)
            {
                await connectedController.DisposeAsync();
            }
        }
    }

    [Fact]
    public void ActiveHostSession_ViewOnly_ReportsSubtitleAndHidesFileOffer()
    {
        var session = new ActiveHostSession(
            Guid.NewGuid(),
            "Viewer",
            ControlTypes.AuthCode,
            TransportKind.DirectTcp,
            DateTimeOffset.UtcNow,
            ViewOnly: true);

        Assert.False(session.CanOfferFiles);
        Assert.Contains("View only", session.Subtitle);
        Assert.Contains("One-time code", session.Subtitle);

        var full = session with { ViewOnly = false };
        Assert.True(full.CanOfferFiles);
        Assert.DoesNotContain("View only", full.Subtitle);
    }
}

public class SessionsViewModelTests
{
    private static SessionHistoryEntry Entry() => new()
    {
        Direction = "incoming",
        PeerName = "Office PC",
        Mode = "direct",
        AuthMode = "password",
        Outcome = "completed",
        DurationSeconds = 75,
        TimestampUtc = new DateTime(2026, 12, 20, 10, 30, 0, DateTimeKind.Utc),
    };

    [Fact]
    public void Refresh_MapsRowFields()
    {
        var vm = new SessionsViewModel(() => { });
        var entry = Entry();
        entry.TimestampUtc = new DateTime(2026, 12, 20, 10, 30, 0, DateTimeKind.Utc);

        vm.Refresh([entry]);

        var row = Assert.Single(vm.Items);
        Assert.Equal("Office PC", row.PeerName);
        Assert.Equal("Incoming", row.DirectionLabel);
        Assert.Equal("Direct", row.ModeLabel);
        Assert.Equal("Password", row.AuthLabel);
        Assert.Equal("Completed", row.OutcomeLabel);
        Assert.Equal("1m 15s", row.DurationText);
        Assert.Equal("\uE896", row.Glyph);
        Assert.True(row.IsSuccess);
        Assert.False(row.IsFailure);
        Assert.Equal("Incoming · Direct · Password", row.DetailLine);
        Assert.Equal(
            DateTime.SpecifyKind(entry.TimestampUtc, DateTimeKind.Utc).ToLocalTime().ToString("MMM d, HH:mm"),
            row.WhenText);
    }

    [Fact]
    public void Refresh_MapsDirectP2PMode()
    {
        var vm = new SessionsViewModel(() => { });
        var entry = Entry();
        entry.Mode = "p2p";

        vm.Refresh([entry]);

        Assert.Equal("Direct P2P", Assert.Single(vm.Items).ModeLabel);
    }

    [Fact]
    public void Refresh_HandlesMissingPeerAndDefaults()
    {
        var vm = new SessionsViewModel(() => { });

        vm.Refresh(
        [
            new SessionHistoryEntry
            {
                Direction = "outgoing",
                PeerName = "  ",
                Mode = "relay",
                AuthMode = "code",
                Outcome = "connection_lost",
                DurationSeconds = 0,
            },
        ]);

        var row = Assert.Single(vm.Items);
        Assert.Equal("Unknown device", row.PeerName);
        Assert.Equal("Outgoing", row.DirectionLabel);
        Assert.Equal("Relay", row.ModeLabel);
        Assert.Equal("One-time code", row.AuthLabel);
        Assert.Equal("Connection lost", row.OutcomeLabel);
        Assert.Equal(string.Empty, row.DurationText);
        Assert.Equal("\uE898", row.Glyph);
        Assert.False(row.IsSuccess);
        Assert.True(row.IsFailure);
    }

    [Theory]
    [InlineData("completed", "Completed", true, false)]
    [InlineData("closed", "Closed", true, false)]
    [InlineData("disconnected", "Disconnected", true, false)]
    [InlineData("error", "Failed", false, true)]
    [InlineData("rejected", "Declined", false, true)]
    [InlineData("approval_timeout", "Timed out", false, true)]
    [InlineData("auth_failed", "Wrong credentials", false, true)]
    [InlineData("connection_closed", "Disconnected", true, false)]
    [InlineData("unattended_disabled", "Unattended off", false, true)]
    [InlineData("connections_disabled", "Host not accepting", false, true)]
    [InlineData("connection_lost", "Connection lost", false, true)]
    [InlineData("security_error", "Security error", false, true)]
    [InlineData("custom_outcome", "custom_outcome", false, false)]
    public void Refresh_MapsOutcomeLabels(string outcome, string expectedLabel, bool success, bool failure)
    {
        var vm = new SessionsViewModel(() => { });
        var entry = Entry();
        entry.Outcome = outcome;

        vm.Refresh([entry]);

        var row = Assert.Single(vm.Items);
        Assert.Equal(expectedLabel, row.OutcomeLabel);
        Assert.Equal(success, row.IsSuccess);
        Assert.Equal(failure, row.IsFailure);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(-5, "")]
    [InlineData(45, "45s")]
    [InlineData(60, "1m")]
    [InlineData(61, "1m 1s")]
    [InlineData(3600, "1h")]
    [InlineData(3660, "1h 1m")]
    [InlineData(7200, "2h")]
    public void Refresh_FormatsDurationText(int seconds, string expected)
    {
        var vm = new SessionsViewModel(() => { });
        var entry = Entry();
        entry.DurationSeconds = seconds;

        vm.Refresh([entry]);

        Assert.Equal(expected, Assert.Single(vm.Items).DurationText);
    }

    [Fact]
    public void ClearCommand_OnlyEnabledWhenItemsExist()
    {
        var cleared = 0;
        var vm = new SessionsViewModel(() => cleared++);

        Assert.True(vm.IsEmpty);
        Assert.False(vm.HasItems);
        Assert.False(vm.ClearCommand.CanExecute(null));

        vm.Refresh([Entry(), Entry()]);
        Assert.False(vm.IsEmpty);
        Assert.True(vm.HasItems);
        Assert.Equal(2, vm.Items.Count);
        Assert.True(vm.ClearCommand.CanExecute(null));

        vm.ClearCommand.Execute(null);
        Assert.Equal(1, cleared);

        vm.Refresh([]);
        Assert.True(vm.IsEmpty);
        Assert.False(vm.HasItems);
        Assert.Empty(vm.Items);
        Assert.False(vm.ClearCommand.CanExecute(null));
    }
}

public class RelayCommandTests
{
    [Fact]
    public void RelayCommand_UsesCanExecuteAndPassesParameter()
    {
        object? received = null;
        var enabled = false;
        var command = new RelayCommand(p => received = p, _ => enabled);

        Assert.False(command.CanExecute("x"));
        command.Execute("first");
        Assert.Equal("first", received);

        enabled = true;
        Assert.True(command.CanExecute("x"));
    }

    [Fact]
    public async Task AsyncRelayCommand_PreventsConcurrentExecution()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        var command = new AsyncRelayCommand(async () =>
        {
            executions++;
            await gate.Task;
        });

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        command.CanExecuteChanged += (_, _) =>
        {
            if (!command.IsRunning)
            {
                finished.TrySetResult();
            }
        };

        command.Execute(null);
        Assert.True(command.IsRunning);
        Assert.False(command.CanExecute(null));

        command.Execute(null);
        Assert.Equal(1, executions);

        gate.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(command.IsRunning);
        Assert.True(command.CanExecute(null));
    }

    [Fact]
    public async Task AsyncRelayCommand_ReportsErrorsAndResetsState()
    {
        Exception? captured = null;
        var command = new AsyncRelayCommand(
            () => Task.FromException(new InvalidOperationException("boom")),
            onError: ex => captured = ex);

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        command.CanExecuteChanged += (_, _) =>
        {
            if (!command.IsRunning)
            {
                finished.TrySetResult();
            }
        };

        command.Execute(null);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var error = Assert.IsType<InvalidOperationException>(captured);
        Assert.Equal("boom", error.Message);
        Assert.False(command.IsRunning);
    }
}
