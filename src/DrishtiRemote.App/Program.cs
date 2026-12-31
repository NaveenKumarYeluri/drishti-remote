using Avalonia;
using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Platform.Windows;

namespace DrishtiRemote.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var commandLine = AppCommandLine.Parse(args);
        if (commandLine.Mode == AppLaunchMode.Help)
        {
            TryWriteLine(AppCommandLine.HelpText);
            return 0;
        }

        if (commandLine.Error is not null)
        {
            AppLog.Initialize();
            AppLog.Error("App", $"Invalid command line: {commandLine.Error}");
            TryWriteError(commandLine.Error);
            return 2;
        }

        if (commandLine.LogDirectory is not null)
        {
            AppLog.Initialize(commandLine.LogDirectory);
        }
        else
        {
            AppLog.Initialize();
        }

        if (commandLine.Mode == AppLaunchMode.HeadlessHost)
        {
            return RunHeadlessHostAsync(commandLine).GetAwaiter().GetResult();
        }

        if (commandLine.Mode == AppLaunchMode.WindowsService)
        {
            return RunWindowsService(commandLine);
        }

        AppLog.Info("App", $"Starting {AppInfo.Name} {AppInfo.Version}.");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error("App", "Unhandled exception", e.ExceptionObject as Exception);

        try
        {
            if (commandLine.WaitForProcessId is int waitForPid)
            {
                WaitForProcessExit(waitForPid, TimeSpan.FromSeconds(15));
            }

            // Physical pixels for capture, monitors, and SendInput on scaled displays.
            WindowsPlatform.EnablePerMonitorDpiAwareness();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return 0;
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

    private static async Task<int> RunHeadlessHostAsync(AppCommandLine commandLine)
    {
        AppLog.Info("App", $"Starting headless host {AppInfo.Version}.");
        try
        {
            WindowsPlatform.EnablePerMonitorDpiAwareness();
            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler onCancel = (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
            Console.CancelKeyPress += onCancel;
            try
            {
                var store = new SettingsStore(commandLine.SettingsDirectory);
                await using var host = new HostService(
                    WindowsPlatform.CreateScreenCapture(),
                    WindowsPlatform.CreateInputSink(),
                    WindowsPlatform.CreateClipboard(),
                    () => WindowsPlatform.CreateAudioCapture());
                var runner = new UnattendedHostRunner(store, host, new NamedHostPresence(), AppInfo.Version);
                return await runner.RunAsync(cts.Token, commandLine.ParentProcessId).ConfigureAwait(false);
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Host", "Headless host fatal error", ex);
            return 1;
        }
        finally
        {
            AppLog.Info("App", "Headless host process exiting.");
        }
    }

    private static int RunWindowsService(AppCommandLine commandLine)
    {
        // Implemented in the Windows service supervisor commit.
        AppLog.Error("Service", "Windows service mode is not available in this build.");
        return 1;
    }

    private static void WaitForProcessExit(int pid, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                return;
            }
            catch
            {
                // Keep waiting on transient query failures.
            }

            Thread.Sleep(100);
        }
    }

    private static void TryWriteLine(string text)
    {
        try
        {
            Console.WriteLine(text);
        }
        catch
        {
            // GUI-subsystem process may not have a console.
        }
    }

    private static void TryWriteError(string text)
    {
        try
        {
            Console.Error.WriteLine(text);
        }
        catch
        {
            // GUI-subsystem process may not have a console.
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
