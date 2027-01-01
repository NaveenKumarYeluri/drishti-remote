using DrishtiRemote.Core.Platform;

namespace DrishtiRemote.Platform.Linux;

/// <summary>Factory entry points for Linux capture, input, clipboard, audio, and autostart.</summary>
public static class LinuxPlatform
{
    /// <summary>No DPI setup is required on Linux; Avalonia and the compositor handle scaling.</summary>
    public static bool InitializeDesktop() => true;

    public static IScreenCapture CreateScreenCapture() => CreateScreenCapture(LinuxSession.Current);

    internal static IScreenCapture CreateScreenCapture(LinuxSessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Kind switch
        {
            LinuxDesktopKind.Wayland => new GrimScreenCapture(),
            LinuxDesktopKind.X11 => new X11ScreenCapture(),
            _ => new UnsupportedScreenCapture("No X11 DISPLAY or Wayland WAYLAND_DISPLAY session was detected."),
        };
    }

    public static IInputSink CreateInputSink() => CreateInputSink(LinuxSession.Current);

    internal static IInputSink CreateInputSink(LinuxSessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Kind switch
        {
            LinuxDesktopKind.Wayland => new UinputInputSink(),
            LinuxDesktopKind.X11 => new X11InputSink(),
            _ => new UnsupportedInputSink(),
        };
    }

    public static IClipboardAccess CreateClipboard() => new LinuxClipboard();

    public static IAudioCapture CreateAudioCapture() => new UnsupportedAudioCapture();

    public static IAudioPlayback CreateAudioPlayback() => new UnsupportedAudioPlayback();

    public static bool SetStartupEnabled(bool enabled, string? executablePath = null, string? configHome = null) =>
        LinuxStartupManager.SetEnabled(enabled, executablePath, configHome);
}
