using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;

namespace DrishtiRemote.App.Views;

public partial class HostChatWindow : Window
{
    private readonly HostChatViewModel _viewModel;
    private bool _disposed;

    public HostChatWindow(HostChatViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        WindowSizing.FitToWorkingArea(this);

        Activated += (_, _) => _viewModel.SetWindowActive(true);
        Deactivated += (_, _) => _viewModel.SetWindowActive(false);
        MessageInput.KeyDown += OnMessageInputKeyDown;
        _viewModel.Lines.CollectionChanged += OnLinesChanged;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        MessageInput.Focus();
        ScrollToEnd();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_disposed)
        {
            _disposed = true;
            _viewModel.Lines.CollectionChanged -= OnLinesChanged;
            _viewModel.Dispose();
        }

        base.OnClosed(e);
    }

    private void OnMessageInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }

        if (_viewModel.SendCommand.CanExecute(null))
        {
            _viewModel.SendCommand.Execute(null);
        }

        e.Handled = true;
    }

    private void OnLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(ScrollToEnd, DispatcherPriority.Background);
    }

    private void ScrollToEnd()
    {
        if (!_disposed)
        {
            MessagesScroll.ScrollToEnd();
        }
    }
}
