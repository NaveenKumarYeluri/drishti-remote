using Avalonia;
using DrishtiRemote.App.Services;
using DrishtiRemote.Platform.Windows;

namespace DrishtiRemote.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        AppLog.Initialize();
        AppLog.Info("App", $"Starting {AppInfo.Name} {AppInfo.Version}.");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error("App", "Unhandled exception", e.ExceptionObject as Exception);

        try
        {
            // Physical pixels for capture, monitors, and SendInput on scaled displays.
            WindowsPlatform.EnablePerMonitorDpiAwareness();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            AppLog.Error("App", "Fatal startup error", ex);
            throw;
        }
        finally
        {
            AppLog.Info("App", "Exiting.");
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
