using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Services;

namespace DrishtiRemote.App.Views;

public partial class FileOfferDialog : Window
{
    private readonly HostFileOfferPrompt _prompt;
    private readonly DispatcherTimer _timer;
    private readonly double _totalSeconds;
    private bool _decided;

    public FileOfferDialog(HostFileOfferPrompt prompt)
    {
        _prompt = prompt;
        InitializeComponent();

        _totalSeconds = Math.Max(1, (prompt.ExpiresAtUtc - DateTimeOffset.UtcNow).TotalSeconds);
        SubtitleText.Text = "A controller wants to send a file to this PC";
        NameText.Text = string.IsNullOrWhiteSpace(prompt.ControllerName) ? "Unknown controller" : prompt.ControllerName;
        FileText.Text = $"{prompt.FileName} \u00B7 {SessionDiagnostics.FormatBytes(prompt.FileSize)}";
        if (prompt.IsResume && prompt.FileSize > 0)
        {
            ResumeText.Text = $"Resuming at {(double)prompt.ResumeOffset / prompt.FileSize * 100:0}% " +
                $"({SessionDiagnostics.FormatBytes(prompt.ResumeOffset)} already received)";
            ResumeText.IsVisible = true;
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => UpdateCountdown();
        UpdateCountdown();
        _timer.Start();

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

    public void Accept(bool autoAcceptForSession = false) => AcceptInternal(autoAcceptForSession);

    public void Decline() => DeclineInternal();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        DeclineButton.Focus();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_decided)
        {
            _decided = true;
            _prompt.Decline();
        }

        _timer.Stop();
        base.OnClosing(e);
    }

    private void OnReceiveClick(object? sender, RoutedEventArgs e) =>
        AcceptInternal(AutoAcceptCheckBox.IsChecked == true);

    private void OnDeclineClick(object? sender, RoutedEventArgs e) => DeclineInternal();

    private void AcceptInternal(bool autoAcceptForSession)
    {
        if (_decided)
        {
            return;
        }

        _decided = true;
        _timer.Stop();
        _prompt.Accept(autoAcceptForSession);
        Close();
    }

    private void DeclineInternal()
    {
        if (_decided)
        {
            return;
        }

        _decided = true;
        _timer.Stop();
        _prompt.Decline();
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
            ? "The offer will be declined automatically."
            : $"Automatically declined in {seconds / 60}:{seconds % 60:00}";
        CountdownBar.Value = Math.Clamp(remaining / _totalSeconds, 0, 1);
    }
}
