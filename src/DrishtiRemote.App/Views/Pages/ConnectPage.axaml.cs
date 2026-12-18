using Avalonia.Controls;
using Avalonia.Input;
using DrishtiRemote.App.ViewModels;

namespace DrishtiRemote.App.Views.Pages;

public partial class ConnectPage : UserControl
{
    public ConnectPage()
    {
        InitializeComponent();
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
