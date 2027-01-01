using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;

namespace DrishtiRemote.App.Views;

public partial class RecordingWindow : Window
{
    private readonly RecordingPlayerViewModel _viewModel;
    private bool _disposed;

    public RecordingWindow(RecordingPlayerViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        WindowSizing.FitToWorkingArea(this);
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export recording as AVI",
                SuggestedFileName = Path.GetFileNameWithoutExtension(_viewModel.FilePath) + ".avi",
                DefaultExtension = "avi",
                FileTypeChoices = [new FilePickerFileType("AVI video (MJPEG)") { Patterns = ["*.avi"] }],
            });
            var destination = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(destination))
            {
                return;
            }

            await _viewModel.ExportAviAsync(destination);
        }
        catch (Exception ex)
        {
            _viewModel.ReportExportError($"Export failed: {ex.Message}");
        }
    }

    private async void OnExportMovClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export recording as MOV",
                SuggestedFileName = Path.GetFileNameWithoutExtension(_viewModel.FilePath) + ".mov",
                DefaultExtension = "mov",
                FileTypeChoices = [new FilePickerFileType("QuickTime movie (MJPEG, variable frame rate)") { Patterns = ["*.mov"] }],
            });
            var destination = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(destination))
            {
                return;
            }

            await _viewModel.ExportMovAsync(destination);
        }
        catch (Exception ex)
        {
            _viewModel.ReportExportError($"Export failed: {ex.Message}");
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_disposed)
        {
            _disposed = true;
            _viewModel.Dispose();
        }

        base.OnClosed(e);
    }
}
