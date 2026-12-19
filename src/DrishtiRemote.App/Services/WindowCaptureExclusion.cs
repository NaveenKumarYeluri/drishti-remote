using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace DrishtiRemote.App.Services;

/// <summary>
/// Keeps the controller's viewer window out of local screen captures. This prevents the
/// same-PC self-test loop (host captures the viewer that is showing the host) and also keeps
/// an active remote session private if this PC is itself being captured.
/// </summary>
internal static class WindowCaptureExclusion
{
    private const uint WdaExcludeFromCapture = 0x11;

    public static bool TryExcludeFromCapture(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var handle = window.TryGetPlatformHandle();
            if (handle is null || handle.Handle == IntPtr.Zero)
            {
                return false;
            }

            return SetWindowDisplayAffinity(handle.Handle, WdaExcludeFromCapture);
        }
        catch
        {
            // Older Windows builds and remote/virtual display drivers may reject the affinity.
            return false;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
}
