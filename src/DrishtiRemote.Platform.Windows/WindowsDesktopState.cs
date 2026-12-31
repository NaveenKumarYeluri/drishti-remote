using System.Text;
using DrishtiRemote.Platform.Windows.Win32;

namespace DrishtiRemote.Platform.Windows;

/// <summary>
/// Detects whether the current input desktop is a secure desktop (for example the Winlogon
/// desktop used by UAC). The normal interactive user session cannot capture or inject input into
/// that desktop; callers pause capture and input instead.
/// </summary>
internal static class WindowsDesktopState
{
    public const string DefaultDesktopName = "Default";

    /// <summary>Returns true when the input desktop is not the normal interactive desktop.</summary>
    public static bool IsSecureDesktopActive()
    {
        if (TryGetActiveDesktopName(out var name))
        {
            return IsSecureDesktopName(name);
        }

        // If the input desktop cannot be opened (often ACCESS_DENIED while Winlogon is active),
        // treat the desktop as unavailable rather than capturing or injecting behind the prompt.
        return true;
    }

    public static bool TryGetActiveDesktopName(out string name)
    {
        name = string.Empty;
        var desktop = NativeMethods.OpenInputDesktop(0, false, NativeMethods.DESKTOP_READOBJECTS);
        if (desktop == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var buffer = new byte[512];
            if (!NativeMethods.GetUserObjectInformation(desktop, NativeMethods.UOI_NAME, buffer, buffer.Length, out var needed) ||
                needed <= 2)
            {
                return false;
            }

            if (needed > buffer.Length)
            {
                buffer = new byte[needed];
                if (!NativeMethods.GetUserObjectInformation(desktop, NativeMethods.UOI_NAME, buffer, buffer.Length, out needed))
                {
                    return false;
                }
            }

            var length = Math.Max(0, Math.Min(needed, buffer.Length) - 2); // drop trailing UTF-16 null
            name = Encoding.Unicode.GetString(buffer, 0, length);
            return name.Length > 0;
        }
        finally
        {
            NativeMethods.CloseDesktop(desktop);
        }
    }

    internal static bool IsSecureDesktopName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        !string.Equals(name, DefaultDesktopName, StringComparison.OrdinalIgnoreCase);
}
