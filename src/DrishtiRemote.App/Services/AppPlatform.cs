using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Services;
#if WINDOWS
using DrishtiRemote.Platform.Windows;
#else
using DrishtiRemote.Platform.Linux;
#endif

namespace DrishtiRemote.App.Services;

/// <summary>Routes the shared Avalonia/headless app to the OS-specific platform implementation.</summary>
internal static class AppPlatform
{
#if WINDOWS
    public const bool SupportsElevation = true;

    public static void InitializeDesktop() => WindowsPlatform.EnablePerMonitorDpiAwareness();

    public static HostService CreateHostService() => new(
        WindowsPlatform.CreateScreenCapture(),
        WindowsPlatform.CreateInputSink(),
        WindowsPlatform.CreateClipboard(),
        () => WindowsPlatform.CreateAudioCapture());

    public static IClipboardAccess CreateClipboard() => new WindowsClipboard();

    public static IAudioPlayback CreateAudioPlayback() => new WindowsAudioPlayback();

    public static IElevationService CreateElevationService() => new WindowsElevationService();

    public static bool SetStartupEnabled(bool enabled) => StartupManager.SetEnabled(enabled);

    public static IUpdateService CreateUpdateService(string version) => new GitHubUpdateService(version);
#else
    public const bool SupportsElevation = false;

    public static void InitializeDesktop() => LinuxPlatform.InitializeDesktop();

    public static HostService CreateHostService() => new(
        LinuxPlatform.CreateScreenCapture(),
        LinuxPlatform.CreateInputSink(),
        LinuxPlatform.CreateClipboard(),
        () => LinuxPlatform.CreateAudioCapture());

    public static IClipboardAccess CreateClipboard() => LinuxPlatform.CreateClipboard();

    public static IAudioPlayback CreateAudioPlayback() => LinuxPlatform.CreateAudioPlayback();

    public static IElevationService CreateElevationService() => UnavailableElevationService.Instance;

    public static bool SetStartupEnabled(bool enabled) => LinuxPlatform.SetStartupEnabled(enabled);

    public static IUpdateService CreateUpdateService(string version) => new UnavailableUpdateService(version);
#endif
}
