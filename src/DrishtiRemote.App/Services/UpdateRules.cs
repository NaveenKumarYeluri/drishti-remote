using System.Globalization;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.App.Services;

/// <summary>Pure update scheduling and formatting rules shared by the updater UI and tests.</summary>
public static class UpdateRules
{
    public static TimeSpan GetInterval(string? frequency, int customDays) => frequency switch
    {
        AppSettings.UpdateFrequencyDaily => TimeSpan.FromDays(1),
        AppSettings.UpdateFrequencyMonthly => TimeSpan.FromDays(30),
        AppSettings.UpdateFrequencyCustomDays => TimeSpan.FromDays(
            Math.Clamp(customDays, AppSettings.MinUpdateCustomDays, AppSettings.MaxUpdateCustomDays)),
        _ => TimeSpan.FromDays(7),
    };

    public static bool IsDue(DateTimeOffset? lastCheckedUtc, string? frequency, int customDays, DateTimeOffset nowUtc)
    {
        if (lastCheckedUtc is null)
        {
            return true;
        }

        return nowUtc - lastCheckedUtc.Value >= GetInterval(frequency, customDays);
    }

    public static string FormatLastChecked(DateTimeOffset? lastCheckedUtc) =>
        lastCheckedUtc is null
            ? "Never checked"
            : $"Last checked {lastCheckedUtc.Value.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.InvariantCulture)}";
}
