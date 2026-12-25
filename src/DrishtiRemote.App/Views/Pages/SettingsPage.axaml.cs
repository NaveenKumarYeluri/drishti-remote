using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.App.Views;

namespace DrishtiRemote.App.Views.Pages;

public partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
    }

    private async void OnExportLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
        {
            return;
        }

        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null)
            {
                return;
            }

            AppLog.EnsureLogDirectory();
            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export Drishti Remote logs",
                SuggestedFileName = $"drishti-logs-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                DefaultExtension = "txt",
                FileTypeChoices = [new FilePickerFileType("Text log file") { Patterns = ["*.txt"] }],
            });

            var destination = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(destination))
            {
                return;
            }

            AppLog.Export(destination);
            AppLog.Info("Logs", "Logs exported to a user-selected file.");
            viewModel.ReportLogExported(destination);
        }
        catch (Exception ex)
        {
            AppLog.Error("Logs", "Log export failed", ex);
            viewModel.ReportLogExportError(ex.Message);
        }
    }

    private void OnPlayRecordingClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel ||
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
            viewModel.Recordings.ReportPlaybackError(ex is InvalidDataException ? ex.Message : "Could not open the recording file.");
        }
    }

    private void OnOpenRecordingsFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
        {
            return;
        }

        try
        {
            var directory = viewModel.Recordings.EnsureDirectory();
            Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AppLog.Warn("Recording", "Could not open the recordings folder.");
            viewModel.Recordings.ReportFolderError("Could not open the recordings folder.");
        }
    }

    private void OnOpenLogsFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
        {
            return;
        }

        try
        {
            var directory = AppLog.EnsureLogDirectory();
            Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Error("Logs", "Could not open the logs folder", ex);
            viewModel.ReportLogFolderError(ex.Message);
        }
    }
}
