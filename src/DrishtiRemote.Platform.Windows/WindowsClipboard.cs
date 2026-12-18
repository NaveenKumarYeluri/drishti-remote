using System.Runtime.InteropServices;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Platform.Windows.Win32;

namespace DrishtiRemote.Platform.Windows;

/// <summary>Plain-text clipboard access via the Win32 CF_UNICODETEXT format, with short retries for contention.</summary>
public sealed class WindowsClipboard : IClipboardAccess
{
    private const int MaxTextChars = 4 * 1024 * 1024;
    private const int OpenAttempts = 8;
    private const int RetryDelayMs = 15;

    public string? GetText()
    {
        var opened = false;
        try
        {
            opened = TryOpenClipboard();
            if (!opened)
            {
                return null;
            }

            if (!NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_UNICODETEXT))
            {
                return null;
            }

            var handle = NativeMethods.GetClipboardData(NativeMethods.CF_UNICODETEXT);
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            var pointer = NativeMethods.GlobalLock(handle);
            if (pointer == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var text = Marshal.PtrToStringUni(pointer);
                if (text is null)
                {
                    return null;
                }

                return text.Length > MaxTextChars ? text[..MaxTextChars] : text;
            }
            finally
            {
                NativeMethods.GlobalUnlock(handle);
            }
        }
        finally
        {
            if (opened)
            {
                NativeMethods.CloseClipboard();
            }
        }
    }

    public bool SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxTextChars)
        {
            text = text[..MaxTextChars];
        }

        var opened = false;
        var global = IntPtr.Zero;
        try
        {
            opened = TryOpenClipboard();
            if (!opened)
            {
                return false;
            }

            if (!NativeMethods.EmptyClipboard())
            {
                return false;
            }

            var byteCount = (UIntPtr)((ulong)(text.Length + 1) * sizeof(char));
            global = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, byteCount);
            if (global == IntPtr.Zero)
            {
                return false;
            }

            var pointer = NativeMethods.GlobalLock(global);
            if (pointer == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                // Copy characters including the terminating null character.
                var chars = new char[text.Length + 1];
                text.CopyTo(0, chars, 0, text.Length);
                Marshal.Copy(chars, 0, pointer, chars.Length);
            }
            finally
            {
                NativeMethods.GlobalUnlock(global);
            }

            var result = NativeMethods.SetClipboardData(NativeMethods.CF_UNICODETEXT, global);
            if (result != IntPtr.Zero)
            {
                // Ownership transferred to the clipboard; do not free it here.
                global = IntPtr.Zero;
                return true;
            }

            return false;
        }
        finally
        {
            if (global != IntPtr.Zero)
            {
                NativeMethods.GlobalFree(global);
            }

            if (opened)
            {
                NativeMethods.CloseClipboard();
            }
        }
    }

    private static bool TryOpenClipboard()
    {
        for (var attempt = 0; attempt < OpenAttempts; attempt++)
        {
            if (NativeMethods.OpenClipboard(IntPtr.Zero))
            {
                return true;
            }

            Thread.Sleep(RetryDelayMs);
        }

        return false;
    }
}
