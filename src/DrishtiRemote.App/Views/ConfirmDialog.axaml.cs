using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DrishtiRemote.App.Views;

public partial class ConfirmDialog : Window
{
    private bool _confirmed;

    public ConfirmDialog()
    {
        InitializeComponent();
    }

    public static async Task<bool> ShowAsync(
        Window owner,
        string title,
        string message,
        string confirmText = "Delete")
    {
        var dialog = new ConfirmDialog
        {
            Title = title,
        };
        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.ConfirmButton.Content = confirmText;
        await dialog.ShowDialog(owner);
        return dialog._confirmed;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        CancelButton.Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_confirmed)
        {
            _confirmed = false;
        }

        base.OnClosed(e);
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        _confirmed = true;
        Close();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        _confirmed = false;
        Close();
    }
}
