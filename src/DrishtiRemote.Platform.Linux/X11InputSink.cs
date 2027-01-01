using System.Runtime.InteropServices;
using System.Text;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Platform.Linux;

/// <summary>
/// X11 input injection using the XTest extension. Physical keys use X11 keysyms derived from the
/// controller's Windows virtual-key codes; Unicode text is typed by temporarily remapping a free
/// keycode to the character's keysym.
/// </summary>
public sealed class X11InputSink : IInputSink, IDisposable
{
    private readonly object _gate = new();
    private IntPtr _display;
    private bool _initialized;
    private bool _available;
    private int _scratchKeycode;
    private bool _disposed;

    public string? LastError { get; private set; }

    public void MouseMove(double nx, double ny, DisplayInfo display)
    {
        ArgumentNullException.ThrowIfNull(display);
        if (double.IsNaN(nx) || double.IsNaN(ny) || _disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (!EnsureDisplay())
            {
                return;
            }

            var width = display.Width > 0 ? display.Width : X11Native.XDisplayWidth(_display, X11Native.XDefaultScreen(_display));
            var height = display.Height > 0 ? display.Height : X11Native.XDisplayHeight(_display, X11Native.XDefaultScreen(_display));
            var clampedX = double.IsFinite(nx) ? Math.Clamp(nx, 0.0, 1.0) : 0.0;
            var clampedY = double.IsFinite(ny) ? Math.Clamp(ny, 0.0, 1.0) : 0.0;
            var x = (int)Math.Round(clampedX * Math.Max(0, width - 1));
            var y = (int)Math.Round(clampedY * Math.Max(0, height - 1));
            X11Native.XTestFakeMotionEvent(_display, -1, x, y, 0);
            X11Native.XFlush(_display);
        }
    }

    public void MouseButton(string button, bool down, double nx, double ny, DisplayInfo display)
    {
        ArgumentNullException.ThrowIfNull(display);
        if (!double.IsNaN(nx) && !double.IsNaN(ny))
        {
            MouseMove(nx, ny, display);
        }

        var xbutton = (button ?? string.Empty).ToLowerInvariant() switch
        {
            MouseButtons.Left => 1u,
            MouseButtons.Middle => 2u,
            MouseButtons.Right => 3u,
            _ => 0u,
        };
        if (xbutton == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!EnsureDisplay())
            {
                return;
            }

            X11Native.XTestFakeButtonEvent(_display, xbutton, down, 0);
            X11Native.XFlush(_display);
        }
    }

    public void MouseWheel(int delta)
    {
        if (delta == 0)
        {
            return;
        }

        var steps = delta / 120;
        if (steps == 0)
        {
            steps = Math.Sign(delta);
        }

        var button = steps > 0 ? 4u : 5u;
        var clicks = Math.Min(Math.Abs(steps), 25);
        lock (_gate)
        {
            if (!EnsureDisplay())
            {
                return;
            }

            for (var i = 0; i < clicks; i++)
            {
                X11Native.XTestFakeButtonEvent(_display, button, true, 0);
                X11Native.XTestFakeButtonEvent(_display, button, false, 0);
            }

            X11Native.XFlush(_display);
        }
    }

    public void Key(int virtualKey, bool down, bool extended = false)
    {
        var keysym = LinuxKeyMap.VirtualKeyToKeysym(virtualKey);
        if (keysym == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!EnsureDisplay())
            {
                return;
            }

            var keycode = X11Native.XKeysymToKeycode(_display, keysym);
            if (keycode == 0)
            {
                return;
            }

            X11Native.XTestFakeKeyEvent(_display, keycode, down, 0);
            X11Native.XFlush(_display);
        }
    }

    public void Text(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        lock (_gate)
        {
            if (!EnsureDisplay())
            {
                return;
            }

            foreach (var rune in text.EnumerateRunes())
            {
                var keysym = LinuxKeyMap.RuneToKeysym(rune);
                if (keysym == 0)
                {
                    continue;
                }

                var keycode = X11Native.XKeysymToKeycode(_display, keysym);
                if (keycode != 0)
                {
                    X11Native.XTestFakeKeyEvent(_display, keycode, true, 0);
                    X11Native.XTestFakeKeyEvent(_display, keycode, false, 0);
                    X11Native.XFlush(_display);
                    continue;
                }

                RemapAndTypeKeysym(keysym);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_display != IntPtr.Zero)
            {
                X11Native.XCloseDisplay(_display);
                _display = IntPtr.Zero;
            }

            _available = false;
        }
    }

    private bool EnsureDisplay()
    {
        if (_initialized)
        {
            return _available && _display != IntPtr.Zero;
        }

        _initialized = true;
        try
        {
            var display = X11Native.XOpenDisplay(null);
            if (display == IntPtr.Zero)
            {
                LastError = "Could not open the X11 display.";
                return false;
            }

            if (!X11Native.XTestQueryExtension(display, out _, out _, out _, out _))
            {
                LastError = "The X server does not provide the XTest extension.";
                X11Native.XCloseDisplay(display);
                return false;
            }

            _display = display;
            _available = true;
            LastError = null;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            LastError = "libX11/libXtst is not available on this system.";
            return false;
        }
    }

    private void RemapAndTypeKeysym(nuint keysym)
    {
        if (_scratchKeycode == 0)
        {
            _scratchKeycode = FindFreeKeycode();
        }

        if (_scratchKeycode <= 0)
        {
            return;
        }

        var symbol = keysym;
        X11Native.XChangeKeyboardMapping(_display, _scratchKeycode, 1, ref symbol, 1);
        X11Native.XSync(_display, false);
        X11Native.XTestFakeKeyEvent(_display, (uint)_scratchKeycode, true, 0);
        X11Native.XTestFakeKeyEvent(_display, (uint)_scratchKeycode, false, 0);
        X11Native.XFlush(_display);
        nuint empty = 0;
        X11Native.XChangeKeyboardMapping(_display, _scratchKeycode, 1, ref empty, 1);
        X11Native.XSync(_display, false);
    }

    private int FindFreeKeycode()
    {
        var min = 8;
        var max = 255;
        try
        {
            X11Native.XDisplayKeycodes(_display, out var queriedMin, out var queriedMax);
            if (queriedMax >= queriedMin && queriedMin >= 8 && queriedMax <= 255)
            {
                min = queriedMin;
                max = queriedMax;
            }
        }
        catch
        {
            // Keep standard range.
        }

        var mapping = X11Native.XGetKeyboardMapping(_display, (byte)min, max - min + 1, out var perKeycode);
        if (mapping == IntPtr.Zero || perKeycode <= 0)
        {
            return max;
        }

        try
        {
            for (var code = max; code >= min; code--)
            {
                var free = true;
                for (var i = 0; i < perKeycode; i++)
                {
                    var offset = ((code - min) * perKeycode + i) * IntPtr.Size;
                    if (Marshal.ReadIntPtr(mapping, offset) != IntPtr.Zero)
                    {
                        free = false;
                        break;
                    }
                }

                if (free)
                {
                    return code;
                }
            }
        }
        finally
        {
            X11Native.XFree(mapping);
        }

        return max;
    }
}
