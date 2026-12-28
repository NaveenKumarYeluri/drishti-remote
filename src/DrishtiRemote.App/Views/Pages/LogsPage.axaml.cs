using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;

namespace DrishtiRemote.App.Views.Pages;

public partial class LogsPage : UserControl
{
    public LogsPage()
    {
        InitializeComponent();
    }

    private async void OnExportLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LogsPageViewModel page)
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
            page.Settings.Logs.ReportLogExported(destination);
        }
        catch (Exception ex)
        {
            AppLog.Error("Logs", "Log export failed", ex);
            page.Settings.Logs.ReportLogExportError(ex.Message);
        }
    }

    private void OnOpenLogsFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LogsPageViewModel page)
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
            page.Settings.Logs.ReportLogFolderError(ex.Message);
        }
    }

    private async void OnDeleteOlderLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LogsPageViewModel page || TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var days = page.Settings.Logs.DeleteDays;
        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            "Delete older logs?",
            $"Rotated log files older than {days} day{(days == 1 ? string.Empty : "s")} will be deleted and older lines will be removed from the active log.",
            "Delete");
        if (confirmed)
        {
            page.Settings.Logs.DeleteOlder();
        }
    }

    private async void OnKeepLatestLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LogsPageViewModel page || TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var keep = page.Settings.Logs.KeepFiles;
        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            "Delete extra log files?",
            $"Only the latest {keep} log file{(keep == 1 ? string.Empty : "s")} will be kept; older rotated files will be deleted.",
            "Delete");
        if (confirmed)
        {
            page.Settings.Logs.KeepLatest();
        }
    }

    private async void OnDeleteAllLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LogsPageViewModel page || TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            "Delete all logs?",
            "All retained diagnostic log files will be permanently deleted from this PC.",
            "Delete all");
        if (confirmed)
        {
            page.Settings.Logs.DeleteAll();
        }
    }

    private async void OnDeleteLogFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LogsPageViewModel page ||
            sender is not Button { Tag: string path } ||
            string.IsNullOrWhiteSpace(path) ||
            TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            "Delete log file?",
            $"{Path.GetFileName(path)} will be permanently deleted from this PC.",
            "Delete");
        if (confirmed)
        {
            page.Settings.Logs.DeleteFile(path);
        }
    }
}
