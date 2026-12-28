using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;

namespace DrishtiRemote.App.Views.Pages;

public partial class RecordingsPage : UserControl
{
    public RecordingsPage()
    {
        InitializeComponent();
    }

    private void OnPlayRecordingClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RecordingsPageViewModel page ||
            sender is not Button { Tag: string path } ||
            string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var player = new RecordingPlayerViewModel(path);
            var window = new RecordingWindow(player);
            if (TopLevel.GetTopLevel(this) is Window owner)
            {
                window.Show(owner);
            }
            else
            {
                window.Show();
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Warn("Recording", "Could not open recording.");
            page.Settings.Recordings.ReportPlaybackError(
                ex is InvalidDataException ? ex.Message : "Could not open the recording file.");
        }
    }

    private async void OnDeleteRecordingClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RecordingsPageViewModel page ||
            sender is not Button { Tag: string path } ||
            string.IsNullOrWhiteSpace(path) ||
            TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var fileName = Path.GetFileName(path);
        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            "Delete recording?",
            $"{fileName} will be permanently deleted from this PC.",
            "Delete");
        if (confirmed)
        {
            page.Settings.Recordings.DeleteRecording(path);
        }
    }

    private void OnOpenRecordingsFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RecordingsPageViewModel page)
        {
            return;
        }

        try
        {
            var directory = page.Settings.Recordings.EnsureDirectory();
            Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AppLog.Warn("Recording", "Could not open the recordings folder.");
            page.Settings.Recordings.ReportFolderError("Could not open the recordings folder.");
        }
    }
}
