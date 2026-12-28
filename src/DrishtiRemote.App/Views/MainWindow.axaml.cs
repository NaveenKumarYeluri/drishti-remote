using Avalonia.Controls;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Services;

namespace DrishtiRemote.App.Views;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly Queue<ConsentPrompt> _consentQueue = new();
    private readonly Queue<HostFileOfferPrompt> _fileOfferQueue = new();
    private readonly Dictionary<Guid, HostChatWindow> _chatWindows = new();
    private readonly HashSet<ViewerWindow> _viewerWindows = new();
    private bool _showingConsent;
    private bool _showingFileOffer;

    public MainWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        WindowSizing.FitToWorkingArea(this);

        _viewModel.ConsentRequested += OnConsentRequested;
        _viewModel.HostFileOfferRequested += OnHostFileOfferRequested;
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

    private void OnHostFileOfferRequested(HostFileOfferPrompt prompt)
    {
        _fileOfferQueue.Enqueue(prompt);
        if (!_showingFileOffer)
        {
            WindowAttention.Request(this);
            _ = ShowQueuedFileOffersAsync();
        }
    }

    private async Task ShowQueuedFileOffersAsync()
    {
        _showingFileOffer = true;
        try
        {
            while (_fileOfferQueue.Count > 0)
            {
                var prompt = _fileOfferQueue.Dequeue();
                if (prompt.IsCompleted)
                {
                    continue;
                }

                var dialog = new FileOfferDialog(prompt);
                await dialog.ShowDialog(this);
                if (!prompt.IsCompleted)
                {
                    prompt.Decline();
                }
            }
        }
        finally
        {
            _showingFileOffer = false;
        }
    }

    private void OnViewerRequested(ViewerViewModel viewer)
    {
        // Show the viewer as an independent top-level window (not owned by MainWindow) so the
        // main app can still be brought forward from the taskbar while a session is active.
        var window = new ViewerWindow(viewer);
        _viewerWindows.Add(window);
        window.Closed += (_, _) => _viewerWindows.Remove(window);
        window.Show();
    }

    protected override void OnClosed(EventArgs e)
    {
        // Closing the main window still ends all open viewer sessions.
        foreach (var window in _viewerWindows.ToList())
        {
            window.Close();
        }

        _viewerWindows.Clear();
        base.OnClosed(e);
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
