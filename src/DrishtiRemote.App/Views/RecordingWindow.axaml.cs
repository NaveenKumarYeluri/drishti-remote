using Avalonia.Controls;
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
