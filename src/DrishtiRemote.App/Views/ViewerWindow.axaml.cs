using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;

namespace DrishtiRemote.App.Views;

public partial class ViewerWindow : Window
{
    private readonly ViewerViewModel _viewModel;
    private readonly Dictionary<Key, (int VirtualKey, bool Extended)> _downKeys = new();
    private readonly HashSet<Key> _pressedKeys = new();
    private WindowState _stateBeforeFullscreen = WindowState.Normal;
    private bool _disposed;
    private bool _formattingReconnectCode;

    public ViewerWindow(ViewerViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        WindowSizing.FitToWorkingArea(this);

        // Tunnel handlers forward remote input before toolbar controls can consume it.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnPreviewKeyUp, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, OnPreviewTextInput, RoutingStrategies.Tunnel);

        // Dropping files onto the viewer sends them to the host (queued one at a time).
        DragDrop.SetAllowDrop(this, true);
        DragDrop.SetAllowDrop(Surface, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);

        // Losing focus (e.g. Alt+Tab) must not leave keys stuck down on the remote host.
        Deactivated += (_, _) => ReleaseAllKeys();

        // Typing in chat must never reach the remote host; release held keys when focus moves there.
        ChatInputBox.GotFocus += (_, _) => ReleaseAllKeys();
        _viewModel.ChatLines.CollectionChanged += OnChatLinesChanged;
        _viewModel.CloseRequested += OnCloseRequested;
    }

    private void OnCloseRequested()
    {
        if (!_disposed)
        {
            Close();
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        WindowCaptureExclusion.TryExcludeFromCapture(this);
        Surface.Focus();
        _viewModel.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_disposed)
        {
            _disposed = true;
            _viewModel.ChatLines.CollectionChanged -= OnChatLinesChanged;
            _viewModel.CloseRequested -= OnCloseRequested;
            _ = _viewModel.DisposeAsync();
        }

        base.OnClosed(e);
    }

    // ----- Keyboard -----

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var key = e.Key;
        if (key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (key == Key.Escape && _viewModel.IsFullscreen)
        {
            SetFullscreen(false);
            e.Handled = true;
            return;
        }

        if (ChatInputBox.IsFocused)
        {
            // Let the chat text box handle every other key locally.
            return;
        }

        if (!_viewModel.IsConnected)
        {
            // The overlay (including the reconnect code prompt) handles input locally.
            return;
        }

        if (_viewModel.IsViewOnly || key == Key.None)
        {
            return;
        }

        _pressedKeys.Add(key);

        if (VirtualKeys.IsModifierKey(key))
        {
            // Send modifiers (Ctrl/Alt/Shift/Win) so shortcuts stay held on the host.
            if (VirtualKeys.TryGetVirtualKey(key, out var modVk, out var modExt))
            {
                SendKeyDownOnce(key, modVk, modExt);
            }

            e.Handled = true;
            return;
        }

        var ctrl = false;
        var alt = false;
        var win = false;
        foreach (var pressed in _pressedKeys)
        {
            ctrl |= VirtualKeys.IsControlKey(pressed);
            alt |= VirtualKeys.IsAltKey(pressed);
            win |= VirtualKeys.IsWindowsKey(pressed);
        }

        // Ctrl+Alt together is AltGr on many layouts: let TextInput deliver the character.
        var shortcut = (ctrl && !alt) || (alt && !ctrl) || win;
        if (VirtualKeys.IsTextKey(key) && !shortcut)
        {
            // The character arrives through TextInput. Do not mark KeyDown handled: Avalonia
            // suppresses text input generation for handled key presses, which would drop all
            // printable typing from physical keyboards.
            return;
        }

        if (VirtualKeys.TryGetVirtualKey(key, out var vk, out var extended))
        {
            if (SendKeyDownOnce(key, vk, extended))
            {
                e.Handled = true;
            }
        }
        else if (VirtualKeys.IsTextKey(key))
        {
            e.Handled = true;
        }
    }

    private void OnPreviewKeyUp(object? sender, KeyEventArgs e)
    {
        if (_disposed || ChatInputBox.IsFocused || !_viewModel.IsConnected)
        {
            return;
        }

        var key = e.Key;
        if (key == Key.F11 || _viewModel.IsViewOnly)
        {
            e.Handled = key == Key.F11;
            return;
        }

        _pressedKeys.Remove(key);

        if (_downKeys.Remove(key, out var entry))
        {
            _viewModel.SendKey(entry.VirtualKey, false, entry.Extended);
            e.Handled = true;
        }
        else if (VirtualKeys.IsTextKey(key) || VirtualKeys.IsModifierKey(key))
        {
            e.Handled = true;
        }
    }

    private void OnPreviewTextInput(object? sender, TextInputEventArgs e)
    {
        if (_disposed || _viewModel.IsViewOnly || ChatInputBox.IsFocused || !_viewModel.IsConnected || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        // Ignore Ctrl+letter shortcuts; AltGr (Ctrl+Alt) still produces text.
        var ctrl = false;
        var alt = false;
        foreach (var pressed in _pressedKeys)
        {
            ctrl |= VirtualKeys.IsControlKey(pressed);
            alt |= VirtualKeys.IsAltKey(pressed);
        }

        if (ctrl && !alt)
        {
            e.Handled = true;
            return;
        }

        var text = e.Text;
        if (text.Any(char.IsControl))
        {
            var filtered = new string(text.Where(c => !char.IsControl(c)).ToArray());
            if (filtered.Length == 0)
            {
                e.Handled = true;
                return;
            }

            text = filtered;
        }

        _viewModel.SendText(text);
        e.Handled = true;
    }

    private bool SendKeyDownOnce(Key key, int virtualKey, bool extended)
    {
        if (_viewModel.IsViewOnly || !_downKeys.TryAdd(key, (virtualKey, extended)))
        {
            return false;
        }

        _viewModel.SendKey(virtualKey, true, extended);
        return true;
    }

    private void ReleaseAllKeys()
    {
        if (_disposed)
        {
            return;
        }

        if (_viewModel.IsViewOnly)
        {
            _pressedKeys.Clear();
            _downKeys.Clear();
            return;
        }

        _pressedKeys.Clear();
        foreach (var entry in _downKeys.Values)
        {
            _viewModel.SendKey(entry.VirtualKey, false, entry.Extended);
        }

        _downKeys.Clear();
    }

    // ----- Mouse -----

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_disposed || _viewModel.IsViewOnly || !_viewModel.IsVideoVisible)
        {
            return;
        }

        if (TryMapPoint(e.GetPosition(Surface), clamp: false, out var nx, out var ny))
        {
            _viewModel.SendMouseMove(nx, ny);
        }
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _viewModel.HideSidePanelIfUnpinned();

        if (_viewModel.IsViewOnly || !_viewModel.IsVideoVisible)
        {
            Surface.Focus();
            return;
        }

        Surface.Focus();
        var point = e.GetCurrentPoint(Surface);
        var button = point.Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => MouseButtons.Left,
            PointerUpdateKind.RightButtonPressed => MouseButtons.Right,
            PointerUpdateKind.MiddleButtonPressed => MouseButtons.Middle,
            _ => null,
        };

        if (button is not null && TryMapPoint(point.Position, clamp: true, out var nx, out var ny))
        {
            _viewModel.SendMouseButton(button, true, nx, ny);
            e.Handled = true;
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_disposed || _viewModel.IsViewOnly || !_viewModel.IsVideoVisible)
        {
            return;
        }

        var point = e.GetCurrentPoint(Surface);
        var button = point.Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonReleased => MouseButtons.Left,
            PointerUpdateKind.RightButtonReleased => MouseButtons.Right,
            PointerUpdateKind.MiddleButtonReleased => MouseButtons.Middle,
            _ => null,
        };

        if (button is not null && TryMapPoint(point.Position, clamp: true, out var nx, out var ny))
        {
            _viewModel.SendMouseButton(button, false, nx, ny);
            e.Handled = true;
        }
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_disposed || _viewModel.IsViewOnly || !_viewModel.IsVideoVisible)
        {
            return;
        }

        var delta = (int)Math.Round(e.Delta.Y * 120);
        if (delta != 0)
        {
            _viewModel.SendMouseWheel(delta);
            e.Handled = true;
        }
    }

    /// <summary>Maps a point on the letterboxed image surface to normalized (0..1) display coordinates.</summary>
    private bool TryMapPoint(Point point, bool clamp, out double nx, out double ny)
    {
        nx = 0;
        ny = 0;
        var frameWidth = _viewModel.FrameWidth;
        var frameHeight = _viewModel.FrameHeight;
        var boundsW = Surface.Bounds.Width;
        var boundsH = Surface.Bounds.Height;
        if (frameWidth <= 0 || frameHeight <= 0 || boundsW <= 0 || boundsH <= 0)
        {
            return false;
        }

        var scale = Math.Min(boundsW / frameWidth, boundsH / frameHeight);
        var renderedW = frameWidth * scale;
        var renderedH = frameHeight * scale;
        var offsetX = (boundsW - renderedW) / 2.0;
        var offsetY = (boundsH - renderedH) / 2.0;

        var x = (point.X - offsetX) / renderedW;
        var y = (point.Y - offsetY) / renderedH;

        if (clamp)
        {
            nx = Math.Clamp(x, 0, 1);
            ny = Math.Clamp(y, 0, 1);
            return true;
        }

        if (x is < 0 or > 1 || y is < 0 or > 1)
        {
            return false;
        }

        nx = x;
        ny = y;
        return true;
    }

    // ----- Toolbar -----

    private async void OnSendFileClick(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanSendFile)
        {
            return;
        }

        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Send files to the remote PC",
                AllowMultiple = true,
            });

            var paths = new List<string>();
            foreach (var file in files)
            {
                var localPath = file.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(localPath))
                {
                    paths.Add(localPath);
                }
            }

            if (paths.Count == 0)
            {
                if (files.Count > 0)
                {
                    _viewModel.ShowFileError("The selected files cannot be read from local disk.");
                }

                return;
            }

            await _viewModel.SendFilesAsync(paths);
        }
        catch (Exception ex)
        {
            _viewModel.ShowFileError(ex.Message);
        }
    }

    private void OnCancelFileSendClick(object? sender, RoutedEventArgs e) => _viewModel.CancelFileSend();

    private void OnTogglePauseFileSendClick(object? sender, RoutedEventArgs e) => _viewModel.ToggleFileSendPause();

    private void OnDismissFileSendClick(object? sender, RoutedEventArgs e) => _viewModel.DismissFileSend();

    private async void OnRetryFileSendClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.RetryFileSendAsync();
        }
        catch (Exception ex)
        {
            _viewModel.ShowFileError(ex.Message);
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = _viewModel.CanSendFile && e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (!_viewModel.CanSendFile)
        {
            return;
        }

        var paths = new List<string>();
        foreach (var item in e.DataTransfer.TryGetFiles() ?? [])
        {
            if (item is not IStorageFile)
            {
                continue;
            }

            var localPath = item.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath))
            {
                paths.Add(localPath);
            }
        }

        e.Handled = true;
        if (paths.Count == 0)
        {
            _viewModel.ShowFileError("Drop files from local disk to send them.");
            return;
        }

        await _viewModel.SendFilesAsync(paths);
    }

    private void OnAcceptFileOfferClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.AcceptIncomingFileOffer(AutoAcceptOfferCheckBox.IsChecked == true);
        AutoAcceptOfferCheckBox.IsChecked = false;
    }

    private void OnDeclineFileOfferClick(object? sender, RoutedEventArgs e)
    {
        AutoAcceptOfferCheckBox.IsChecked = false;
        _viewModel.DeclineIncomingFileOffer();
    }

    private void OnOfferBannerPointerPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;

    private void OnCopyDiagnosticsClick(object? sender, RoutedEventArgs e) => _viewModel.CopyDiagnostics();

    private void OnToggleChatClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.ToggleChat();
        if (_viewModel.IsChatPanelVisible)
        {
            ChatInputBox.Focus();
            ScrollChatToEnd();
        }
        else
        {
            Surface.Focus();
        }
    }

    private void OnToggleFilesClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.ToggleFilesPanel();
        if (!_viewModel.IsSidePanelVisible)
        {
            Surface.Focus();
        }
    }

    private void OnShowChatTabClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.OpenChatPanel();
        ChatInputBox.Focus();
        ScrollChatToEnd();
    }

    private void OnShowFilesTabClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.OpenFilesPanel();
        Surface.Focus();
    }

    private void OnToggleSidePanelPinClick(object? sender, RoutedEventArgs e) => _viewModel.ToggleSidePanelPin();

    private void OnCloseSidePanelClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.CloseSidePanel();
        Surface.Focus();
    }

    private void OnCloseChatClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.CloseChat();
        Surface.Focus();
    }

    private void OnChatInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift) || e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return;
        }

        if (_viewModel.SendChatCommand.CanExecute(null))
        {
            _viewModel.SendChatCommand.Execute(null);
        }

        e.Handled = true;
    }

    private void OnChatLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(ScrollChatToEnd, DispatcherPriority.Background);
    }

    private void ScrollChatToEnd()
    {
        if (!_disposed && _viewModel.IsChatPanelVisible)
        {
            ChatScroll.ScrollToEnd();
        }
    }

    private void OnFullscreenClick(object? sender, RoutedEventArgs e) => ToggleFullscreen();

    private void OnReconnectCodeTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_formattingReconnectCode || sender is not TextBox box || !_viewModel.UsesReconnectCode)
        {
            return;
        }

        var text = box.Text ?? string.Empty;
        var formatted = OneTimeCode.FormatInput(text);
        if (string.Equals(formatted, text, StringComparison.Ordinal))
        {
            return;
        }

        _formattingReconnectCode = true;
        try
        {
            box.Text = formatted;
            box.CaretIndex = formatted.Length;
        }
        finally
        {
            _formattingReconnectCode = false;
        }
    }

    private void OnReconnectClick(object? sender, RoutedEventArgs e)
    {
        _ = ReconnectSafelyAsync();
    }

    private async Task ReconnectSafelyAsync()
    {
        try
        {
            await _viewModel.ReconnectAsync();
        }
        catch
        {
            // Reconnect failures keep the overlay open with the error message.
        }
    }

    private void OnDisconnectClick(object? sender, RoutedEventArgs e) => _ = DisconnectSafelyAsync();

    private async Task DisconnectSafelyAsync()
    {
        try
        {
            await _viewModel.DisconnectAsync();
        }
        catch
        {
            // The session is already gone; the overlay reflects it.
        }
        finally
        {
            Surface.Focus();
        }
    }

    private void OnCloseWindowClick(object? sender, RoutedEventArgs e) => Close();

    private void ToggleFullscreen() => SetFullscreen(!_viewModel.IsFullscreen);

    private void SetFullscreen(bool fullscreen)
    {
        _viewModel.IsFullscreen = fullscreen;
        if (fullscreen)
        {
            if (WindowState != WindowState.FullScreen)
            {
                _stateBeforeFullscreen = WindowState;
            }

            WindowState = WindowState.FullScreen;
        }
        else
        {
            WindowState = _stateBeforeFullscreen == WindowState.FullScreen
                ? WindowState.Normal
                : _stateBeforeFullscreen;
        }

        Surface.Focus();
    }
}
