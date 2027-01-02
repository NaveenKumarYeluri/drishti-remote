using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Services;

namespace DrishtiRemote.App.Views.Pages;

public partial class HomePage : UserControl
{
    public HomePage()
    {
        InitializeComponent();
    }

    private async void OnShowQrClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not HomeViewModel viewModel || !viewModel.CanShowQr)
        {
            return;
        }

        var dialog = new QrPairingDialog(viewModel);
        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.Show();
        }
    }

    private void OnTogglePauseFileSendClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is HomeViewModel viewModel)
        {
            viewModel.ToggleFileSendPause();
        }
    }

    private void OnCancelFileSendClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is HomeViewModel viewModel)
        {
            viewModel.CancelFileSend();
        }
    }

    private void OnDismissFileSendClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is HomeViewModel viewModel)
        {
            viewModel.DismissFileSend();
        }
    }

    private async void OnRetryFileSendClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not HomeViewModel viewModel)
        {
            return;
        }

        try
        {
            await viewModel.RetryFileSendAsync();
        }
        catch (Exception ex)
        {
            viewModel.ShowFileError(ex.Message);
        }
    }

    private async void OnSendFileClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ActiveHostSession session } ||
            DataContext is not HomeViewModel viewModel ||
            viewModel.IsSendingFile)
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return;
        }

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Send files to {session.ControllerName}",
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
                    viewModel.ShowFileError("The selected files cannot be read from local disk.");
                }

                return;
            }

            await viewModel.SendFilesAsync(session.Id, paths);
        }
        catch (Exception ex)
        {
            viewModel.ShowFileError(ex.Message);
        }
    }
}
