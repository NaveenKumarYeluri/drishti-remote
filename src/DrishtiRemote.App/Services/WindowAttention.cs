using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace DrishtiRemote.App.Services;

/// <summary>Brings a window to the foreground and flashes its taskbar button when user attention is required.</summary>
internal static class WindowAttention
{
    private const uint FlashwAll = 0x00000003;
    private const uint FlashwTimerNoForeground = 0x0000000C;
    private const int SwRestore = 9;

    public static void Request(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var handle = OperatingSystem.IsWindows() ? TryGetWindowHandle(window) : IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            try
            {
                if (IsIconic(handle))
                {
                    // Restore keeps the previous maximized/normal state, unlike assigning WindowState.Normal.
                    _ = ShowWindow(handle, SwRestore);
                }

                _ = SetForegroundWindow(handle);
            }
            catch
            {
                // Fall through to Avalonia activation and taskbar flashing.
            }
        }
        else if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        // Activate is best-effort: Windows may refuse foreground changes from a background app.
        try
        {
            window.Activate();
        }
        catch
        {
            // Attention flashing below is the fallback.
        }

        if (OperatingSystem.IsWindows())
        {
            TryFlash(window);
        }
    }

    private static IntPtr TryGetWindowHandle(Window window)
    {
        try
        {
            return window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static void TryFlash(Window window)
    {
        try
        {
            var handle = TryGetWindowHandle(window);
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var info = new FlashWindowInfo
            {
                Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
                Window = handle,
                Flags = FlashwAll | FlashwTimerNoForeground,
                Count = 6,
                TimeoutMs = 0,
            };
            _ = FlashWindowEx(ref info);
        }
        catch
        {
            // Taskbar flashing is a convenience; never let it break consent handling.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWindowInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint TimeoutMs;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashWindowInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
}
