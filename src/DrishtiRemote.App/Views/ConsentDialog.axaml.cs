using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.App.Views;

public partial class ConsentDialog : Window
{
    private readonly ConsentPrompt _prompt;
    private readonly DispatcherTimer _timer;
    private readonly double _totalSeconds;
    private bool _decided;

    public ConsentDialog(ConsentPrompt prompt)
    {
        _prompt = prompt;
        InitializeComponent();

        _totalSeconds = Math.Max(1, (prompt.ExpiresAtUtc - DateTimeOffset.UtcNow).TotalSeconds);
        Title = prompt.ViewOnly ? "Connection request — view only" : "Connection request";
        SubtitleText.Text = prompt.ViewOnly ? "Someone wants to view this PC (view only)" : "Someone wants to control this PC";
        ExplanationText.Text = prompt.ViewOnly
            ? "If you allow this request, they will be able to see your screen only. They cannot use your mouse or keyboard, read or change your clipboard, or transfer files. Only allow people you trust."
            : "If you allow this request, they will be able to see your screen and control your mouse and keyboard until you end the session. Only allow people you trust.";
        NameText.Text = string.IsNullOrWhiteSpace(prompt.ControllerName) ? "Unknown device" : prompt.ControllerName;
        AuthText.Text = prompt.AuthMode == ControlTypes.AuthPassword
            ? "Unattended password"
            : "One-time security code";
        TransportText.Text = prompt.TransportKind switch
        {
            TransportKind.Relay => "Relay (internet)",
            TransportKind.DirectUdp => "Direct P2P (hole-punched)",
            _ => "Direct (local network)",
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => UpdateCountdown();
        UpdateCountdown();
        _timer.Start();

        // The host may cancel the prompt (approval timeout or the host stopping); close the dialog then.
        _prompt.Decision.ContinueWith(
            _ => Dispatcher.UIThread.Post(() =>
            {
                if (!_decided)
                {
                    _decided = true;
                    Close();
                }
            }),
            TaskScheduler.Default);
    }

    public void Allow() => OnAllowClick(this, new RoutedEventArgs());

    public void Deny() => OnDenyClick(this, new RoutedEventArgs());

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // Deny is the safe default for an unexpected request.
        DenyButton.Focus();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_decided)
        {
            _decided = true;
            _prompt.Deny();
        }

        _timer.Stop();
        base.OnClosing(e);
    }

    private void OnAllowClick(object? sender, RoutedEventArgs e)
    {
        if (_decided)
        {
            return;
        }

        _decided = true;
        _timer.Stop();
        _prompt.Allow();
        Close();
    }

    private void OnDenyClick(object? sender, RoutedEventArgs e)
    {
        if (_decided)
        {
            return;
        }

        _decided = true;
        _timer.Stop();
        _prompt.Deny();
        Close();
    }

    private void UpdateCountdown()
    {
        if (_decided)
        {
            return;
        }

        var remaining = Math.Max(0, (_prompt.ExpiresAtUtc - DateTimeOffset.UtcNow).TotalSeconds);
        var seconds = (int)Math.Ceiling(remaining);
        CountdownText.Text = seconds <= 0
            ? "The request will be denied automatically."
            : $"Automatically denied in {seconds / 60}:{seconds % 60:00}";
        CountdownBar.Value = Math.Clamp(remaining / _totalSeconds, 0, 1);
    }
}
