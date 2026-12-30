using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.Tests.Storage;

public class SettingsTests : IDisposable
{
    private readonly string _dir;

    public SettingsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "drishti-tests-" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void Load_FirstRun_CreatesFileWithValidDefaults()
    {
        var store = new SettingsStore(_dir);
        var settings = store.Load();

        Assert.True(File.Exists(store.FilePath));
        Assert.True(AppSettings.IsValidDeviceId(settings.DeviceId));
        Assert.Equal(9, settings.DeviceId.Length);
        Assert.NotEqual('0', settings.DeviceId[0]);
        Assert.Equal(AppSettings.DefaultRelayUrl, settings.RelayUrl);
        Assert.Equal(string.Empty, settings.ProxyUrl);
        Assert.True(settings.AllowIncoming);
        Assert.True(settings.AllowAttended);
        Assert.True(settings.EnableDirectListener);
        Assert.True(settings.EnableLanDiscovery);
        Assert.True(settings.EnableP2P);
        Assert.False(settings.ShareAudio);
        Assert.False(settings.AutoAcceptFiles);
        Assert.Equal(AppSettings.DefaultRecordingListLimit, settings.RecordingListLimit);
        Assert.Equal(7, settings.LogDeleteDays);
        Assert.Equal(5, settings.LogKeepFiles);
        Assert.Equal(AppSettings.DefaultDirectPort, settings.DirectPort);
        Assert.False(settings.UnattendedEnabled);
        Assert.Equal("Dark", settings.Theme);
    }

    [Fact]
    public void SaveAndLoad_PreservesSettingsIncludingHistoryAndDevices()
    {
        var store = new SettingsStore(_dir);
        var settings = store.Load();
        settings.DisplayName = "My Studio PC";
        settings.DeviceId = "123456789";
        settings.RelayUrl = "wss://relay.example.com";
        settings.ProxyUrl = "http://127.0.0.1:8080";
        settings.DefaultJpegQuality = 60;
        settings.EnableP2P = false;
        settings.ShareAudio = true;
        settings.AutoAcceptFiles = true;
        settings.RecordingListLimit = 25;
        settings.LogDeleteDays = 14;
        settings.LogKeepFiles = 3;
        settings.AddHistory(new SessionHistoryEntry { PeerName = "Laptop", Direction = "incoming", Outcome = "completed" });
        settings.SavedDevices.Add(new SavedDevice { DeviceId = "987654321", Name = "Office PC" });
        settings.SetUnattendedPassword("super secret passphrase");

        store.Save(settings);
        var reloaded = new SettingsStore(_dir).Load();

        Assert.Equal("My Studio PC", reloaded.DisplayName);
        Assert.Equal("123456789", reloaded.DeviceId);
        Assert.Equal("wss://relay.example.com", reloaded.RelayUrl);
        Assert.Equal("http://127.0.0.1:8080", reloaded.ProxyUrl);
        Assert.Equal(60, reloaded.DefaultJpegQuality);
        Assert.False(reloaded.EnableP2P);
        Assert.True(reloaded.ShareAudio);
        Assert.True(reloaded.AutoAcceptFiles);
        Assert.Equal(25, reloaded.RecordingListLimit);
        Assert.Equal(14, reloaded.LogDeleteDays);
        Assert.Equal(3, reloaded.LogKeepFiles);
        Assert.Single(reloaded.History);
        Assert.Equal("Laptop", reloaded.History[0].PeerName);
        Assert.Single(reloaded.SavedDevices);
        Assert.Equal("Office PC", reloaded.SavedDevices[0].Name);
        Assert.True(reloaded.UnattendedEnabled);
        Assert.NotNull(reloaded.GetUnattendedVerifier());

        // The plaintext password must never be written to the settings file.
        var raw = File.ReadAllText(store.FilePath);
        Assert.DoesNotContain("super secret passphrase", raw);
    }

    [Fact]
    public void UnattendedVerifier_MatchesPasswordAndRejectsWrongOne()
    {
        var settings = AppSettings.CreateDefault();
        settings.SetUnattendedPassword("correct horse");

        var verifier = settings.GetUnattendedVerifier();
        Assert.NotNull(verifier);
        Assert.True(DrishtiRemote.Core.Security.Srp.VerifySecret(verifier!, SrpIdentity, "correct horse"));
        Assert.False(DrishtiRemote.Core.Security.Srp.VerifySecret(verifier!, SrpIdentity, "wrong horse"));

        settings.ClearUnattendedPassword();
        Assert.Null(settings.GetUnattendedVerifier());
        Assert.False(settings.UnattendedEnabled);
        Assert.Null(settings.UnattendedSalt);
        Assert.Null(settings.UnattendedVerifier);
    }

    private const string SrpIdentity = DrishtiRemote.Core.Security.Srp.DefaultIdentity;

    [Fact]
    public void Load_CorruptFile_BacksUpAndFallsBackToDefaults()
    {
        var store = new SettingsStore(_dir);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(store.FilePath, "{ this is not valid json");

        var settings = store.Load();

        Assert.True(AppSettings.IsValidDeviceId(settings.DeviceId));
        Assert.Single(Directory.GetFiles(_dir, "settings.corrupt.*.json"));
        // The repaired settings are written back so the next load is clean.
        var reloaded = store.Load();
        Assert.Equal(settings.DeviceId, reloaded.DeviceId);
    }

    [Fact]
    public void Normalize_RepairsOutOfRangeValues()
    {
        var settings = new AppSettings
        {
            DeviceId = "bad",
            DisplayName = "   ",
            ControllerName = null!,
            RelayUrl = null!,
            DirectPort = 80,
            DefaultJpegQuality = 500,
            DefaultMaxFps = 1,
            DefaultScale = double.NaN,
            Theme = "Neon",
            UnattendedEnabled = true,
            UnattendedSalt = "!!!not base64!!!",
            UnattendedVerifier = "also bad",
            RecordingListLimit = 0,
            LogDeleteDays = 999,
            LogKeepFiles = 0,
            History = null!,
            SavedDevices = null!,
        };

        settings.Normalize();

        Assert.True(AppSettings.IsValidDeviceId(settings.DeviceId));
        Assert.False(string.IsNullOrWhiteSpace(settings.DisplayName));
        Assert.Equal(string.Empty, settings.ControllerName);
        Assert.Equal(AppSettings.DefaultRelayUrl, settings.RelayUrl);
        Assert.Equal(AppSettings.DefaultDirectPort, settings.DirectPort);
        Assert.Equal(95, settings.DefaultJpegQuality);
        Assert.Equal(5, settings.DefaultMaxFps);
        Assert.Equal(1.0, settings.DefaultScale);
        Assert.Equal("Dark", settings.Theme);
        Assert.Equal(AppSettings.MinRecordingListLimit, settings.RecordingListLimit);
        Assert.Equal(365, settings.LogDeleteDays);
        Assert.Equal(1, settings.LogKeepFiles);
        Assert.False(settings.UnattendedEnabled);
        Assert.Null(settings.UnattendedSalt);
        Assert.NotNull(settings.History);
        Assert.NotNull(settings.SavedDevices);
    }

    [Fact]
    public void History_IsTrimmedToMaximum()
    {
        var settings = AppSettings.CreateDefault();
        for (var i = 0; i < 150; i++)
        {
            settings.AddHistory(new SessionHistoryEntry { PeerName = $"Peer {i}" });
        }

        Assert.Equal(100, settings.History.Count);
        Assert.Equal("Peer 149", settings.History[0].PeerName);
        Assert.Equal("Peer 50", settings.History[^1].PeerName);
    }

    [Theory]
    [InlineData("123456789", true)]
    [InlineData("000000000", true)]
    [InlineData("12345678", false)]
    [InlineData("1234567890", false)]
    [InlineData("12345678a", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidDeviceId_RequiresNineDigits(string? id, bool expected)
    {
        Assert.Equal(expected, AppSettings.IsValidDeviceId(id));
    }

    [Fact]
    public void GenerateDeviceId_ProducesVariedNineDigitIds()
    {
        var ids = Enumerable.Range(0, 50).Select(_ => AppSettings.GenerateDeviceId()).ToArray();
        Assert.All(ids, id => Assert.True(AppSettings.IsValidDeviceId(id)));
        Assert.All(ids, id => Assert.NotEqual('0', id[0]));
        Assert.True(ids.Distinct().Count() > 40);
    }
}
