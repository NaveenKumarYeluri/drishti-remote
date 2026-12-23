using System.Net;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;
using DrishtiRemote.Tests.Server;
using DrishtiRemote.Tests.Services;

namespace DrishtiRemote.Tests.App;

public class AddressBookViewModelTests
{
    private static (ConnectViewModel Vm, AppSettings Settings, Func<int> SaveCount) Create(
        Action<AppSettings>? configure = null)
    {
        var settings = AppSettings.CreateDefault();
        settings.RelayUrl = "ws://127.0.0.1:47800";
        configure?.Invoke(settings);
        var saves = 0;
        var vm = new ConnectViewModel(() => settings, () => saves++, (_, _, _) => { });
        return (vm, settings, () => saves);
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

    private static List<SavedDevice> SampleDevices(DateTime now) =>
    [
        new SavedDevice
        {
            DeviceId = "111111111",
            Name = "Office Tower",
            Mode = "relay",
            Group = "Office",
            LastConnectedUtc = now.AddHours(-1),
        },
        new SavedDevice
        {
            DeviceId = "222222222",
            Name = "Home Lab",
            Mode = "relay",
            LastConnectedUtc = now,
        },
        new SavedDevice
        {
            DeviceId = "333333333",
            Name = "Favorite Box",
            Mode = "relay",
            Group = "Office",
            IsFavorite = true,
            RelayUrl = "wss://relay.example.com",
            LastConnectedUtc = now.AddHours(-2),
        },
        new SavedDevice
        {
            DirectAddress = "192.168.1.50:47821",
            Name = "Desk Direct",
            Mode = "direct",
            Group = "Lab",
            LastConnectedUtc = now.AddHours(-3),
        },
    ];

    [Fact]
    public void SavedDevices_SortFavoritesThenGroupsThenRecentAndBuildFilterPills()
    {
        var now = DateTime.UtcNow;
        var (vm, _, _) = Create(s => s.SavedDevices = SampleDevices(now));

        Assert.True(vm.HasSavedDevices);
        Assert.True(vm.HasVisibleSavedDevices);
        Assert.False(vm.ShowSavedDevicesEmpty);
        Assert.Equal(
            ["Favorite Box", "Desk Direct", "Office Tower", "Home Lab"],
            vm.SavedDevices.Select(r => r.Name));

        var favorite = vm.SavedDevices[0];
        Assert.True(favorite.IsFavorite);
        Assert.Equal("\uE735", favorite.FavoriteGlyph);
        Assert.Equal("Remove from favorites", favorite.FavoriteTooltip);
        Assert.Equal("relay", favorite.Mode);
        Assert.Equal("\uE774", favorite.Glyph);
        Assert.Equal("Office", favorite.Group);
        Assert.Equal("Office", favorite.GroupLabel);
        Assert.True(favorite.HasGroup);
        Assert.True(favorite.HasRelayOverride);
        Assert.Contains("wss://relay.example.com", favorite.RelayOverrideLabel);
        Assert.Contains("333333333", favorite.Subtitle);
        Assert.Contains("Relay", favorite.Subtitle);

        var direct = vm.SavedDevices[1];
        Assert.Equal("direct", direct.Mode);
        Assert.Equal("\uE7F4", direct.Glyph);
        Assert.Equal("\uE734", direct.FavoriteGlyph);
        Assert.Equal("Add to favorites", direct.FavoriteTooltip);
        Assert.False(direct.HasRelayOverride);
        Assert.Equal(string.Empty, direct.RelayOverrideLabel);

        var ungrouped = vm.SavedDevices[3];
        Assert.False(ungrouped.HasGroup);
        Assert.Equal("Ungrouped", ungrouped.GroupLabel);

        Assert.Equal(["All", "Favorites", "Lab", "Office", "Ungrouped"], vm.GroupFilters.Select(f => f.Label));
        Assert.True(vm.GroupFilters.Single(f => f.Value == "All").IsSelected);
        Assert.False(vm.GroupFilters.Single(f => f.Value == "Favorites").IsSelected);
        Assert.Equal("All", vm.SelectedGroupFilter);
        Assert.False(vm.HasActiveSavedDeviceFilter);
    }

    [Fact]
    public void GroupFilters_FavoritesAndUngroupedNarrowRows()
    {
        var now = DateTime.UtcNow;
        var (vm, _, _) = Create(s => s.SavedDevices = SampleDevices(now));

        vm.SetGroupFilterCommand.Execute(vm.GroupFilters.Single(f => f.Value == "Favorites"));
        Assert.Equal("Favorites", vm.SelectedGroupFilter);
        Assert.True(vm.HasActiveSavedDeviceFilter);
        Assert.Equal(["Favorite Box"], vm.SavedDevices.Select(r => r.Name));
        Assert.True(vm.GroupFilters.Single(f => f.Value == "Favorites").IsSelected);
        Assert.False(vm.GroupFilters.Single(f => f.Value == "All").IsSelected);

        vm.SetGroupFilterCommand.Execute("Office");
        Assert.Equal("Office", vm.SelectedGroupFilter);
        Assert.Equal(["Favorite Box", "Office Tower"], vm.SavedDevices.Select(r => r.Name));

        vm.SetGroupFilterCommand.Execute(vm.GroupFilters.Single(f => f.Value == "Ungrouped"));
        Assert.Equal("Ungrouped", vm.SelectedGroupFilter);
        Assert.Equal(["Home Lab"], vm.SavedDevices.Select(r => r.Name));

        vm.SetGroupFilterCommand.Execute("All");
        Assert.Equal("All", vm.SelectedGroupFilter);
        Assert.Equal(4, vm.SavedDevices.Count);
    }

    [Fact]
    public void Search_MatchesNameTargetGroupAndRelayUrl()
    {
        var now = DateTime.UtcNow;
        var (vm, _, _) = Create(s => s.SavedDevices = SampleDevices(now));

        vm.SavedDeviceSearch = "  office ";
        Assert.Equal(["Favorite Box", "Office Tower"], vm.SavedDevices.Select(r => r.Name));
        Assert.True(vm.HasActiveSavedDeviceFilter);

        vm.SavedDeviceSearch = "192.168.1.50";
        Assert.Equal(["Desk Direct"], vm.SavedDevices.Select(r => r.Name));

        vm.SavedDeviceSearch = "222222";
        Assert.Equal(["Home Lab"], vm.SavedDevices.Select(r => r.Name));

        vm.SavedDeviceSearch = "relay.example.com";
        Assert.Equal(["Favorite Box"], vm.SavedDevices.Select(r => r.Name));

        vm.SavedDeviceSearch = "missing";
        Assert.Empty(vm.SavedDevices);
        Assert.False(vm.HasVisibleSavedDevices);
        Assert.True(vm.HasSavedDevices);
        Assert.True(vm.ShowSavedDevicesEmpty);
        Assert.Contains("match", vm.SavedDevicesEmptyText, StringComparison.OrdinalIgnoreCase);

        vm.SavedDeviceSearch = string.Empty;
        Assert.Equal(4, vm.SavedDevices.Count);
        Assert.False(vm.ShowSavedDevicesEmpty);
        Assert.False(vm.HasActiveSavedDeviceFilter);
    }

    [Fact]
    public void GroupFilter_ResetsToAllWhenTheOnlyGroupedDeviceIsRemoved()
    {
        var (vm, settings, saves) = Create(s => s.SavedDevices =
        [
            new SavedDevice { DeviceId = "111111111", Name = "Office PC", Mode = "relay", Group = "Office" },
            new SavedDevice { DeviceId = "222222222", Name = "Home PC", Mode = "relay" },
        ]);

        vm.SetGroupFilterCommand.Execute("Office");
        var officeRow = Assert.Single(vm.SavedDevices);
        Assert.Equal("Office PC", officeRow.Name);

        vm.RemoveSavedDeviceCommand.Execute(officeRow);

        Assert.Equal(1, saves());
        Assert.Equal("All", vm.SelectedGroupFilter);
        Assert.Equal(["All", "Favorites", "Ungrouped"], vm.GroupFilters.Select(f => f.Label));
        Assert.Equal(["Home PC"], vm.SavedDevices.Select(r => r.Name));
        Assert.Single(settings.SavedDevices);
    }

    [Fact]
    public void ToggleFavorite_PersistsAndMovesRowToTop()
    {
        var (vm, settings, saves) = Create(s => s.SavedDevices = SampleDevices(DateTime.UtcNow));
        var target = vm.SavedDevices.Single(r => r.Name == "Desk Direct");

        vm.ToggleFavoriteSavedDeviceCommand.Execute(target);

        Assert.Equal(1, saves());
        Assert.True(settings.SavedDevices.Single(d => d.Name == "Desk Direct").IsFavorite);
        Assert.Equal("Desk Direct", vm.SavedDevices[0].Name);
        Assert.True(vm.SavedDevices[0].IsFavorite);
        Assert.Equal("\uE735", vm.SavedDevices[0].FavoriteGlyph);

        vm.ToggleFavoriteSavedDeviceCommand.Execute(vm.SavedDevices[0]);
        Assert.Equal(2, saves());
        Assert.False(settings.SavedDevices.Single(d => d.Name == "Desk Direct").IsFavorite);
        Assert.Equal(1, vm.SavedDevices.Count(r => r.IsFavorite));
    }

    [Fact]
    public void EditSavedDevice_ValidatesAndPersistsCustomFields()
    {
        var (vm, settings, saves) = Create(s => s.SavedDevices =
        [
            new SavedDevice
            {
                DeviceId = "123456789",
                Name = "Old Name",
                Mode = "relay",
                RelayUrl = "ws://old.example.com:47800",
                Group = "Old",
                LastConnectedUtc = DateTime.UtcNow,
            },
            new SavedDevice
            {
                DirectAddress = "192.168.1.50:47821",
                Name = "Direct PC",
                Mode = "direct",
            },
        ]);

        var row = vm.SavedDevices.Single(r => r.Mode == "relay");
        vm.EditSavedDeviceCommand.Execute(row);
        Assert.True(row.IsEditing);
        Assert.False(row.IsNotEditing);
        Assert.True(row.CanEditRelayUrl);
        Assert.Equal("Old Name", row.EditName);
        Assert.Equal("Old", row.EditGroup);
        Assert.Equal("ws://old.example.com:47800", row.EditRelayUrl);
        Assert.False(row.EditIsFavorite);

        row.EditName = new string('n', AppSettings.MaxSavedDeviceNameLength + 1);
        vm.SaveSavedDeviceCommand.Execute(row);
        Assert.True(row.HasEditError);
        Assert.Contains(AppSettings.MaxSavedDeviceNameLength.ToString(), row.EditError);
        Assert.True(row.IsEditing);
        Assert.Equal(0, saves());

        row.EditName = "My Workstation";
        row.EditGroup = new string('g', AppSettings.MaxSavedDeviceGroupLength + 1);
        vm.SaveSavedDeviceCommand.Execute(row);
        Assert.True(row.HasEditError);
        Assert.Contains(AppSettings.MaxSavedDeviceGroupLength.ToString(), row.EditError);
        Assert.Equal(0, saves());

        row.EditGroup = "Office";
        row.EditRelayUrl = "ftp://not-a-relay.example.com";
        vm.SaveSavedDeviceCommand.Execute(row);
        Assert.True(row.HasEditError);
        Assert.Contains("Relay URL is not valid", row.EditError);
        Assert.Equal(0, saves());
        Assert.Equal("Old Name", settings.SavedDevices.Single(d => d.DeviceId == "123456789").Name);

        row.EditRelayUrl = " https://relay.example.com/ ";
        row.EditIsFavorite = true;
        vm.SaveSavedDeviceCommand.Execute(row);

        Assert.Equal(1, saves());
        var stored = settings.SavedDevices.Single(d => d.DeviceId == "123456789");
        Assert.Equal("My Workstation", stored.Name);
        Assert.Equal("Office", stored.Group);
        Assert.Equal("wss://relay.example.com", stored.RelayUrl);
        Assert.True(stored.IsFavorite);

        var saved = vm.SavedDevices[0];
        Assert.Equal("My Workstation", saved.Name);
        Assert.False(saved.IsEditing);
        Assert.Equal("Office", saved.GroupLabel);
        Assert.True(saved.HasRelayOverride);
        Assert.Contains("wss://relay.example.com", saved.RelayOverrideLabel);
        Assert.True(saved.IsFavorite);
        Assert.Equal(["All", "Favorites", "Office", "Ungrouped"], vm.GroupFilters.Select(f => f.Label));

        // Clearing the relay URL override returns the device to the default relay URL.
        vm.EditSavedDeviceCommand.Execute(saved);
        saved.EditRelayUrl = "   ";
        vm.SaveSavedDeviceCommand.Execute(saved);
        Assert.Equal(2, saves());
        Assert.Null(settings.SavedDevices.Single(d => d.DeviceId == "123456789").RelayUrl);

        // Direct devices cannot have a relay URL override and editing ignores that field.
        var directRow = vm.SavedDevices.Single(r => r.Mode == "direct");
        Assert.False(directRow.CanEditRelayUrl);
        vm.EditSavedDeviceCommand.Execute(directRow);
        directRow.EditName = "Renamed Direct";
        directRow.EditRelayUrl = "ws://ignored.example.com";
        vm.SaveSavedDeviceCommand.Execute(directRow);
        var storedDirect = settings.SavedDevices.Single(d => d.Mode == "direct");
        Assert.Equal("Renamed Direct", storedDirect.Name);
        Assert.Null(storedDirect.RelayUrl);
    }

    [Fact]
    public void EditSavedDevice_CancelDiscardsChangesAndOnlyOneRowEditsAtATime()
    {
        var (vm, settings, saves) = Create(s => s.SavedDevices = SampleDevices(DateTime.UtcNow));
        var first = vm.SavedDevices[0];
        var second = vm.SavedDevices[1];

        vm.EditSavedDeviceCommand.Execute(first);
        first.EditGroup = new string('x', AppSettings.MaxSavedDeviceGroupLength + 1);
        vm.SaveSavedDeviceCommand.Execute(first);
        Assert.True(first.HasEditError);

        // Starting an edit on another row collapses the first one.
        vm.EditSavedDeviceCommand.Execute(second);
        Assert.False(first.IsEditing);
        Assert.False(first.HasEditError);
        Assert.True(second.IsEditing);

        second.EditName = "Changed but not saved";
        second.EditGroup = "Temp";
        vm.CancelSavedDeviceCommand.Execute(second);
        Assert.False(second.IsEditing);
        Assert.Equal(0, saves());
        Assert.Equal("Favorite Box", settings.SavedDevices.Single(d => d.DeviceId == "333333333").Name);
        Assert.Equal("Office", settings.SavedDevices.Single(d => d.DeviceId == "333333333").Group);
    }

    [Fact]
    public void RelayRouteHint_ShowsSavedOverrideOnlyForMatchingRelayTargets()
    {
        var (vm, _, _) = Create(s => s.SavedDevices =
        [
            new SavedDevice
            {
                DeviceId = "123456789",
                Name = "Branch Office",
                Mode = "relay",
                RelayUrl = "wss://branch-relay.example.com",
            },
            new SavedDevice { DeviceId = "987654321", Name = "Default Relay PC", Mode = "relay" },
        ]);

        Assert.False(vm.HasRelayRouteHint);
        Assert.Equal(string.Empty, vm.RelayRouteHint);

        vm.Target = "123456789";
        Assert.True(vm.HasRelayRouteHint);
        Assert.Contains("wss://branch-relay.example.com", vm.RelayRouteHint);

        vm.Target = "123 456 789";
        Assert.False(vm.HasRelayRouteHint);

        vm.Target = "987654321";
        Assert.False(vm.HasRelayRouteHint);

        vm.Target = "123456789";
        vm.SelectDirectModeCommand.Execute(null);
        Assert.False(vm.HasRelayRouteHint);
        Assert.Equal(string.Empty, vm.RelayRouteHint);

        vm.SelectRelayModeCommand.Execute(null);
        Assert.True(vm.HasRelayRouteHint);

        // Using a saved device prefills its address and shows the override hint.
        vm.SelectDirectModeCommand.Execute(null);
        vm.UseSavedDeviceCommand.Execute(vm.SavedDevices.Single(r => r.Target == "123456789"));
        Assert.True(vm.IsRelayMode);
        Assert.Equal("123456789", vm.Target);
        Assert.True(vm.HasRelayRouteHint);
    }

    [Fact]
    public async Task RelayConnect_UsesPerDeviceRelayUrlAndPreservesAddressBookFields()
    {
        await using var fixture = new RelayServerFixture();
        await fixture.InitializeAsync();

        var hostId = Random.Shared.Next(100000000, 999999999).ToString();
        var hostOptions = new HostOptions
        {
            DeviceId = hostId,
            DisplayName = "Relay Lab Host",
            ListenAddress = IPAddress.Loopback,
            DirectPort = TestPorts.GetFreeTcpPort(),
            EnableRelay = true,
            EnableDirectListener = false,
            EnableLanDiscovery = false,
            RelayUrl = fixture.WsUrl(string.Empty),
            AllowIncoming = true,
            AllowAttended = true,
            ApprovalTimeout = TimeSpan.FromSeconds(5),
            CodeRotationInterval = TimeSpan.FromMinutes(10),
        };

        await using var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
        host.ConsentRequested += prompt => prompt.Allow();
        await host.StartAsync(hostOptions);
        await TestPorts.WaitUntilAsync(() => host.Status.RelayState == RelayConnectionState.Online, 8000, "host registered on relay");

        var settings = AppSettings.CreateDefault();
        settings.RelayUrl = "ws://127.0.0.1:1";
        settings.SavedDevices =
        [
            new SavedDevice
            {
                DeviceId = hostId,
                Name = "Relay Lab",
                Mode = "relay",
                RelayUrl = fixture.WsUrl(string.Empty),
                Group = "Lab",
                IsFavorite = true,
                LastConnectedUtc = DateTime.UtcNow.AddDays(-2),
            },
        ];

        var saves = 0;
        ControllerService? connectedController = null;
        ControllerConnectRequest? capturedRequest = null;
        var vm = new ConnectViewModel(
            () => settings,
            () => saves++,
            (controller, _, request) =>
            {
                connectedController = controller;
                capturedRequest = request;
            });

        try
        {
            vm.Target = hostId;
            vm.Secret = host.CurrentCode;
            Assert.True(vm.HasRelayRouteHint);
            Assert.Contains(fixture.WsUrl(string.Empty), vm.RelayRouteHint);

            await RunAsync(vm.ConnectCommand);

            Assert.False(vm.HasError, vm.Error);
            Assert.Equal("Connected.", vm.StatusText);
            Assert.NotNull(capturedRequest);
            Assert.Equal(fixture.WsUrl(string.Empty), capturedRequest!.RelayUrl);
            Assert.NotNull(connectedController);
            Assert.NotNull(connectedController!.Info);
            Assert.Equal(TransportKind.Relay, connectedController.Info!.TransportKind);
            Assert.True(saves >= 1);
            await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "relay session established");

            var saved = settings.SavedDevices.Single(d => d.DeviceId == hostId);
            Assert.Equal("Relay Lab", saved.Name);
            Assert.Equal("Lab", saved.Group);
            Assert.True(saved.IsFavorite);
            Assert.Equal(fixture.WsUrl(string.Empty), saved.RelayUrl);
            Assert.True(saved.LastConnectedUtc > DateTime.UtcNow.AddMinutes(-1));
        }
        finally
        {
            if (connectedController is not null)
            {
                await connectedController.DisposeAsync();
            }
        }
    }
}
