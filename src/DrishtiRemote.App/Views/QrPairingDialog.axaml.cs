using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Net;

namespace DrishtiRemote.App.Views;

/// <summary>Renders a <see cref="QrCodeMatrix"/> with a crisp 4-module white quiet zone.</summary>
public sealed class QrCodeView : Control
{
    private const int QuietZoneModules = 4;
    private QrCodeMatrix? _matrix;

    public QrCodeMatrix? Matrix
    {
        get => _matrix;
        set
        {
            _matrix = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = Bounds;
        context.FillRectangle(Brushes.White, new Rect(bounds.Size));

        var matrix = _matrix;
        if (matrix is null || matrix.Size <= 0)
        {
            return;
        }

        var totalModules = matrix.Size + QuietZoneModules * 2;
        var side = Math.Min(bounds.Width, bounds.Height);
        var moduleSize = side / totalModules;
        var offsetX = (bounds.Width - moduleSize * totalModules) / 2.0;
        var offsetY = (bounds.Height - moduleSize * totalModules) / 2.0;

        for (var y = 0; y < matrix.Size; y++)
        {
            for (var x = 0; x < matrix.Size; x++)
            {
                if (!matrix[x, y])
                {
                    continue;
                }

                // Slightly overlap adjacent modules to avoid hairline antialiasing seams at fractional DPI.
                var rx = offsetX + (x + QuietZoneModules) * moduleSize;
                var ry = offsetY + (y + QuietZoneModules) * moduleSize;
                context.FillRectangle(
                    Brushes.Black,
                    new Rect(rx, ry, moduleSize + 0.35, moduleSize + 0.35));
            }
        }
    }
}

public partial class QrPairingDialog : Window
{
    private readonly HomeViewModel _home;

    public QrPairingDialog(HomeViewModel home)
    {
        _home = home;
        InitializeComponent();
        _home.PropertyChanged += OnHomePropertyChanged;
        UpdateQr();
    }

    protected override void OnClosed(EventArgs e)
    {
        _home.PropertyChanged -= OnHomePropertyChanged;
        base.OnClosed(e);
    }

    private void OnHomePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HomeViewModel.DeviceId) or nameof(HomeViewModel.HasLocalDirectAddresses) ||
            (e.PropertyName == nameof(HomeViewModel.SecurityCode) && IncludeCodeToggle.IsChecked == true))
        {
            UpdateQr();
        }
    }

    private void OnIncludeCodeChanged(object? sender, RoutedEventArgs e) => UpdateQr();

    private void OnCopyLinkClick(object? sender, RoutedEventArgs e)
    {
        var includeCode = IncludeCodeToggle.IsChecked == true;
        var copied = _home.CopyPairingLink(includeCode);
        StatusText.Text = copied
            ? (includeCode ? "Pairing link (with one-time code) copied." : "Pairing link copied to clipboard.")
            : "Could not copy pairing link.";
        StatusText.IsVisible = true;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void UpdateQr()
    {
        var includeCode = IncludeCodeToggle.IsChecked == true;
        var info = _home.BuildPairingInfo(includeCode);
        DeviceIdText.Text = string.IsNullOrEmpty(info.DeviceId)
            ? "Direct LAN only"
            : $"Device ID: {_home.FormattedDeviceId}";
        RelayText.Text = string.IsNullOrEmpty(info.RelayUrl)
            ? "Relay: off"
            : $"Relay: {info.RelayUrl}";
        DirectText.Text = string.IsNullOrEmpty(info.DirectAddress)
            ? "Direct: off"
            : $"Direct: {info.DirectAddress}";

        var link = _home.BuildPairingLink(includeCode);
        if (link is null)
        {
            QrView.Matrix = null;
            StatusText.Text = "No valid device ID or direct address is ready yet.";
            StatusText.IsVisible = true;
            return;
        }

        try
        {
            QrView.Matrix = QrCodeEncoder.Encode(link);
            StatusText.IsVisible = false;
        }
        catch (ArgumentException ex)
        {
            QrView.Matrix = null;
            StatusText.Text = ex.Message;
            StatusText.IsVisible = true;
        }
    }
}
