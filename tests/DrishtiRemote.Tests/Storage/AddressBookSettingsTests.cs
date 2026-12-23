using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.Tests.Storage;

public class AddressBookSettingsTests
{
    [Fact]
    public void SavedDevice_NewAddressBookFieldsRoundTripThroughSettingsStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "drishti-addressbook-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(dir);
            var settings = store.Load();
            var connectedAt = new DateTime(2026, 12, 20, 10, 30, 0, DateTimeKind.Utc);
            settings.SavedDevices.Add(new SavedDevice
            {
                DeviceId = "987654321",
                Name = "Office Workstation",
                Mode = "relay",
                RelayUrl = "ws://relay.example.com:47800",
                Group = "Office",
                IsFavorite = true,
                LastConnectedUtc = connectedAt,
            });
            settings.SavedDevices.Add(new SavedDevice
            {
                DirectAddress = "192.168.1.50:47821",
                Name = "Desk PC",
                Mode = "direct",
                Group = "Home",
                IsFavorite = false,
            });

            store.Save(settings);
            var reloaded = new SettingsStore(dir).Load();

            Assert.Equal(2, reloaded.SavedDevices.Count);
            var relay = reloaded.SavedDevices.Single(d => d.Mode == "relay");
            Assert.Equal("987654321", relay.DeviceId);
            Assert.Equal("Office Workstation", relay.Name);
            Assert.Equal("ws://relay.example.com:47800", relay.RelayUrl);
            Assert.Equal("Office", relay.Group);
            Assert.True(relay.IsFavorite);
            Assert.Equal(connectedAt, relay.LastConnectedUtc);

            var direct = reloaded.SavedDevices.Single(d => d.Mode == "direct");
            Assert.Equal("192.168.1.50:47821", direct.DirectAddress);
            Assert.Equal("Desk PC", direct.Name);
            Assert.Equal("Home", direct.Group);
            Assert.False(direct.IsFavorite);
            Assert.Null(direct.RelayUrl);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public void NormalizeSavedDevices_TrimsSanitizesAndDropsInvalidOrDuplicateEntries()
    {
        var devices = new List<SavedDevice>
        {
            new()
            {
                DeviceId = " 123456789 ",
                Name = "  " + new string('A', 70) + "  ",
                Mode = "relay",
                Group = "  " + new string('G', 40) + "  ",
                RelayUrl = "  ws://relay.example.com:47800  ",
                IsFavorite = true,
            },
            new() { DeviceId = "123456789", Name = "Duplicate", Mode = "relay" },
            new() { DeviceId = "12345", Name = "Too short", Mode = "relay" },
            new() { DeviceId = "987654321", Name = "Blank relay URL", Mode = "relay", RelayUrl = "   " },
            new()
            {
                DirectAddress = " 192.168.1.50:47821 ",
                Name = " Direct PC ",
                Mode = "DIRECT",
                RelayUrl = "ws://ignored.example.com",
                Group = " Home ",
            },
            new() { DirectAddress = "   ", Name = "No address", Mode = "direct" },
            null!,
        };

        AppSettings.NormalizeSavedDevices(devices);

        Assert.Equal(3, devices.Count);
        Assert.Equal("123456789", devices[0].DeviceId);
        Assert.Equal(new string('A', AppSettings.MaxSavedDeviceNameLength), devices[0].Name);
        Assert.Equal(new string('G', AppSettings.MaxSavedDeviceGroupLength), devices[0].Group);
        Assert.Equal("ws://relay.example.com:47800", devices[0].RelayUrl);
        Assert.True(devices[0].IsFavorite);
        Assert.Equal("relay", devices[0].Mode);

        Assert.Equal("987654321", devices[1].DeviceId);
        Assert.Null(devices[1].RelayUrl);

        Assert.Equal("direct", devices[2].Mode);
        Assert.Equal("192.168.1.50:47821", devices[2].DirectAddress);
        Assert.Equal("Direct PC", devices[2].Name);
        Assert.Equal("Home", devices[2].Group);
        Assert.Null(devices[2].RelayUrl);
    }

    [Fact]
    public void Normalize_CapsSavedDevicesAtMaximum()
    {
        var settings = AppSettings.CreateDefault();
        settings.SavedDevices = Enumerable.Range(0, AppSettings.MaxSavedDevices + 10)
            .Select(i => new SavedDevice
            {
                DeviceId = (100000000 + i).ToString(),
                Name = $"Device {i}",
                Mode = "relay",
            })
            .ToList();

        settings.Normalize();

        Assert.Equal(AppSettings.MaxSavedDevices, settings.SavedDevices.Count);
        Assert.Equal("100000000", settings.SavedDevices[0].DeviceId);
        Assert.Equal("100000049", settings.SavedDevices[^1].DeviceId);
    }
}
