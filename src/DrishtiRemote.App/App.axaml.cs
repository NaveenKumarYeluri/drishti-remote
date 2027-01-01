using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.App.Views;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.App;

public partial class App : Application
{
    private MainWindowViewModel? _viewModel;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var store = new SettingsStore();
            var settings = store.Load();
            var host = AppPlatform.CreateHostService();

            var updateService = AppPlatform.CreateUpdateService(AppInfo.Version);
            _viewModel = new MainWindowViewModel(
                store,
                settings,
                host,
                AppInfo.Version,
                updateService,
                () => desktop.Shutdown(),
                new NamedHostPresence(),
                AppPlatform.CreateElevationService());
            var window = new MainWindow(_viewModel);
            desktop.MainWindow = window;

            desktop.Exit += (_, _) =>
            {
                _viewModel?.Dispose();
            };

            window.Opened += async (_, _) =>
            {
                await _viewModel.StartAsync();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
