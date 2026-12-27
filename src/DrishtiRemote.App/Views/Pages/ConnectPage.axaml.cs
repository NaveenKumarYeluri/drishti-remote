using Avalonia.Controls;
using Avalonia.Input;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Security;

namespace DrishtiRemote.App.Views.Pages;

public partial class ConnectPage : UserControl
{
    private bool _formattingSecret;

    public ConnectPage()
    {
        InitializeComponent();
    }

    private void OnSecretTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_formattingSecret || sender is not TextBox box || DataContext is not ConnectViewModel vm || !vm.UseCode)
        {
            return;
        }

        var text = box.Text ?? string.Empty;
        var formatted = OneTimeCode.FormatInput(text);
        if (string.Equals(formatted, text, StringComparison.Ordinal))
        {
            return;
        }

        _formattingSecret = true;
        try
        {
            box.Text = formatted;
            box.CaretIndex = formatted.Length;
        }
        finally
        {
            _formattingSecret = false;
        }
    }

    private void OnFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not ConnectViewModel vm)
        {
            return;
        }

        e.Handled = true;
        if (vm.ConnectCommand.CanExecute(null))
        {
            vm.ConnectCommand.Execute(null);
        }
    }
}
