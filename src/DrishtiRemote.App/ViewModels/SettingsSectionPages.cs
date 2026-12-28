namespace DrishtiRemote.App.ViewModels;

/// <summary>Only one settings page is selected at a time, so each related feature gets its own sidebar page.</summary>
public abstract class SettingsSectionPageViewModel
{
    protected SettingsSectionPageViewModel(SettingsViewModel settings) => Settings = settings;

    public SettingsViewModel Settings { get; }
}

public sealed class RecordingsPageViewModel(SettingsViewModel settings) : SettingsSectionPageViewModel(settings);

public sealed class UpdatesPageViewModel(SettingsViewModel settings) : SettingsSectionPageViewModel(settings);

public sealed class LogsPageViewModel(SettingsViewModel settings) : SettingsSectionPageViewModel(settings);

public sealed class UnattendedPageViewModel(SettingsViewModel settings) : SettingsSectionPageViewModel(settings);

public sealed class AppearancePageViewModel(SettingsViewModel settings) : SettingsSectionPageViewModel(settings);
