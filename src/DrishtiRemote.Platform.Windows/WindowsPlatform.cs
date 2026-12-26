using System.Runtime.InteropServices;
using DrishtiRemote.Platform.Windows.Win32;

namespace DrishtiRemote.Platform.Windows;

/// <summary>Process-wide Windows platform setup and factory helpers.</summary>
public static class WindowsPlatform
{
    private static int _dpiInitialized;

    /// <summary>
    /// Opts the process into per-monitor DPI awareness v2 so monitor rectangles, screen capture,
    /// and SetCursorPos/SendInput all use real physical pixels. Must run before any window is created.
    /// Returns false when the OS refuses or awareness was already set (e.g. by the app manifest).
    /// </summary>
    public static bool EnablePerMonitorDpiAwareness()
    {
        if (Interlocked.Exchange(ref _dpiInitialized, 1) != 0)
        {
            return true;
        }

        try
        {
            var perMonitorAwareV2 = new IntPtr(-4);
            return NativeMethods.SetProcessDpiAwarenessContext(perMonitorAwareV2);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static Core.Platform.IScreenCapture CreateScreenCapture() => new WindowsScreenCapture();

    public static Core.Platform.IInputSink CreateInputSink() => new WindowsInputSink();

    public static Core.Platform.IClipboardAccess CreateClipboard() => new WindowsClipboard();

    public static Core.Platform.IAudioCapture CreateAudioCapture() => new WindowsAudioCapture();

    public static Core.Platform.IAudioPlayback CreateAudioPlayback() => new WindowsAudioPlayback();

    public static int VirtualScreenWidth => NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);

    public static int VirtualScreenHeight => NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
}
