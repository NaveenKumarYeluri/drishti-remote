using Avalonia;
using DrishtiRemote.Platform.Windows;

namespace DrishtiRemote.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Physical pixels for capture, monitors, and SendInput on scaled displays.
        WindowsPlatform.EnablePerMonitorDpiAwareness();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
