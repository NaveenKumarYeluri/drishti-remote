using Avalonia.Controls;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Services;

namespace DrishtiRemote.App.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly Queue<ConsentPrompt> _consentQueue = new();
    private readonly Dictionary<Guid, HostChatWindow> _chatWindows = new();
    private bool _showingConsent;

    public MainWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        WindowSizing.FitToWorkingArea(this);

        _viewModel.ConsentRequested += OnConsentRequested;
        _viewModel.ViewerRequested += OnViewerRequested;
        _viewModel.HostChatRequested += OnHostChatRequested;
    }

    private void OnConsentRequested(ConsentPrompt prompt)
    {
        _consentQueue.Enqueue(prompt);
        if (!_showingConsent)
        {
            // Restore/foreground the app and flash the taskbar so an unexpected request is noticed.
            WindowAttention.Request(this);
            _ = ShowQueuedConsentsAsync();
        }
    }

    private async Task ShowQueuedConsentsAsync()
    {
        _showingConsent = true;
        try
        {
            while (_consentQueue.Count > 0)
            {
                var prompt = _consentQueue.Dequeue();
                if (prompt.IsCompleted)
                {
                    continue;
                }

                var dialog = new ConsentDialog(prompt);
                await dialog.ShowDialog(this);

                // Closing the dialog without pressing Allow denies the request.
                if (!prompt.IsCompleted)
                {
                    prompt.Deny();
                }
            }
        }
        finally
        {
            _showingConsent = false;
        }
    }

    private void OnViewerRequested(ViewerViewModel viewer)
    {
        var window = new ViewerWindow(viewer);
        window.Show(this);
    }

    private void OnHostChatRequested(HostChatViewModel chat)
    {
        if (_chatWindows.TryGetValue(chat.SessionId, out var existing))
        {
            chat.Dispose();
            existing.Activate();
            return;
        }

        var window = new HostChatWindow(chat);
        _chatWindows[chat.SessionId] = window;
        window.Closed += (_, _) => _chatWindows.Remove(chat.SessionId);
        window.Show(this);
    }
}
