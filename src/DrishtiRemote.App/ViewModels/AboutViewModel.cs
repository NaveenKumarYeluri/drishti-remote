using System.Diagnostics;

namespace DrishtiRemote.App.ViewModels;

public sealed class AboutViewModel : ObservableObject
{
    public const string RepositoryUrl = "https://github.com/NaveenKumarYeluri/drishti-remote";

    public AboutViewModel(string version)
    {
        Version = version;
        OpenRepositoryCommand = new RelayCommand(() => OpenUrl(RepositoryUrl));
    }

    public string Version { get; }

    public string VersionText => $"Version {Version} · Preview";

    public RelayCommand OpenRepositoryCommand { get; }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Opening a browser is best effort.
        }
    }
}
