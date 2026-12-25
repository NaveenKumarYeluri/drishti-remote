using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.Tests.Storage;

public class UpdateSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "drishti-update-settings-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort test cleanup.
        }
    }

    [Fact]
    public void Defaults_AutoCheckIsOffAndWeeklyStable()
    {
        var settings = AppSettings.CreateDefault();

        Assert.False(settings.AutoCheckUpdates);
        Assert.Equal(AppSettings.UpdateFrequencyWeekly, settings.UpdateFrequency);
        Assert.Equal(AppSettings.DefaultUpdateCustomDays, settings.UpdateCustomDays);
        Assert.False(settings.UpdateIncludePrereleases);
        Assert.False(settings.AutoDownloadUpdates);
        Assert.Null(settings.LastUpdateCheckUtc);
        Assert.Null(settings.SkippedUpdateVersion);
    }

    [Fact]
    public void Load_FirstRun_WritesUpdateDefaults()
    {
        var store = new SettingsStore(_dir);
        var loaded = store.Load();

        Assert.False(loaded.AutoCheckUpdates);
        Assert.Equal(AppSettings.UpdateFrequencyWeekly, loaded.UpdateFrequency);
        Assert.Equal(14, loaded.UpdateCustomDays);
        Assert.False(loaded.UpdateIncludePrereleases);
        Assert.False(loaded.AutoDownloadUpdates);
        Assert.Null(loaded.LastUpdateCheckUtc);
        Assert.Null(loaded.SkippedUpdateVersion);
    }

    [Fact]
    public void SaveAndLoad_PreservesUpdatePreferences()
    {
        var store = new SettingsStore(_dir);
        var settings = store.Load();
        var lastChecked = new DateTimeOffset(2026, 12, 25, 10, 30, 0, TimeSpan.FromHours(5.5));
        settings.AutoCheckUpdates = true;
        settings.UpdateFrequency = AppSettings.UpdateFrequencyCustomDays;
        settings.UpdateCustomDays = 21;
        settings.UpdateIncludePrereleases = true;
        settings.AutoDownloadUpdates = true;
        settings.LastUpdateCheckUtc = lastChecked;
        settings.SkippedUpdateVersion = "0.2.0-preview.2";

        store.Save(settings);
        var reloaded = new SettingsStore(_dir).Load();

        Assert.True(reloaded.AutoCheckUpdates);
        Assert.Equal(AppSettings.UpdateFrequencyCustomDays, reloaded.UpdateFrequency);
        Assert.Equal(21, reloaded.UpdateCustomDays);
        Assert.True(reloaded.UpdateIncludePrereleases);
        Assert.True(reloaded.AutoDownloadUpdates);
        Assert.Equal(lastChecked.ToUniversalTime(), reloaded.LastUpdateCheckUtc);
        Assert.Equal("0.2.0-preview.2", reloaded.SkippedUpdateVersion);
    }

    [Fact]
    public void Normalize_RepairsInvalidUpdateValues()
    {
        var settings = AppSettings.CreateDefault();
        settings.AutoCheckUpdates = true;
        settings.UpdateFrequency = "Hourly";
        settings.UpdateCustomDays = 0;
        settings.LastUpdateCheckUtc = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.FromHours(2));
        settings.SkippedUpdateVersion = "   " + new string('9', 80) + "   ";

        settings.Normalize();

        Assert.True(settings.AutoCheckUpdates);
        Assert.Equal(AppSettings.UpdateFrequencyWeekly, settings.UpdateFrequency);
        Assert.Equal(AppSettings.DefaultUpdateCustomDays, settings.UpdateCustomDays);
        Assert.Equal(TimeSpan.Zero, settings.LastUpdateCheckUtc!.Value.Offset);
        Assert.Null(settings.SkippedUpdateVersion);

        settings.UpdateFrequency = AppSettings.UpdateFrequencyMonthly;
        settings.UpdateCustomDays = 999;
        settings.SkippedUpdateVersion = "  0.3.0  ";
        settings.Normalize();
        Assert.Equal(AppSettings.UpdateFrequencyMonthly, settings.UpdateFrequency);
        Assert.Equal(AppSettings.DefaultUpdateCustomDays, settings.UpdateCustomDays);
        Assert.Equal("0.3.0", settings.SkippedUpdateVersion);
    }
}
