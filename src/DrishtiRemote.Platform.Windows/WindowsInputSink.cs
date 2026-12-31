using System.Runtime.InteropServices;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Platform.Windows.Win32;

namespace DrishtiRemote.Platform.Windows;

/// <summary>
/// Windows input injection via SendInput. Mouse events use absolute virtual-desktop coordinates
/// (normalized against the selected display) so multi-monitor layouts with negative origins work.
/// </summary>
public sealed class WindowsInputSink : IInputSink
{
    private static readonly int InputSize = Marshal.SizeOf<NativeMethods.INPUT>();

    public void MouseMove(double nx, double ny, DisplayInfo display)
    {
        ArgumentNullException.ThrowIfNull(display);
        SendMouseMove(nx, ny, display, 0, 0);
    }

    public void MouseButton(string button, bool down, double nx, double ny, DisplayInfo display)
    {
        ArgumentNullException.ThrowIfNull(display);
        uint flag = (button ?? string.Empty).ToLowerInvariant() switch
        {
            MouseButtons.Left => down ? NativeMethods.MOUSEEVENTF_LEFTDOWN : NativeMethods.MOUSEEVENTF_LEFTUP,
            MouseButtons.Right => down ? NativeMethods.MOUSEEVENTF_RIGHTDOWN : NativeMethods.MOUSEEVENTF_RIGHTUP,
            MouseButtons.Middle => down ? NativeMethods.MOUSEEVENTF_MIDDLEDOWN : NativeMethods.MOUSEEVENTF_MIDDLEUP,
            _ => 0,
        };

        if (flag == 0)
        {
            return;
        }

        SendMouseMove(nx, ny, display, flag, 0);
    }

    public void MouseWheel(int delta)
    {
        if (delta == 0)
        {
            return;
        }

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.INPUTUNION
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    mouseData = unchecked((uint)delta),
                    dwFlags = NativeMethods.MOUSEEVENTF_WHEEL,
                },
            },
        };

        Send(input);
    }

    public void Key(int virtualKey, bool down, bool extended = false)
    {
        if (virtualKey is <= 0 or > 0xFF)
        {
            return;
        }

        var scan = (ushort)NativeMethods.MapVirtualKey((uint)virtualKey, NativeMethods.MAPVK_VK_TO_VSC);
        // Extended-key flag matters even when the virtual key itself is provided; keep scan 0 for
        // keys without a scan code so SendInput falls back to the virtual key.
        var flags = down ? 0u : NativeMethods.KEYEVENTF_KEYUP;
        if (extended)
        {
            flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        }

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            u = new NativeMethods.INPUTUNION
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = (ushort)virtualKey,
                    wScan = scan,
                    dwFlags = flags,
                },
            },
        };

        Send(input);
    }

    public void Text(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var inputs = new List<NativeMethods.INPUT>(Math.Min(text.Length, 512) * 2);
        foreach (var ch in text)
        {
            // Control characters are not valid Unicode text input; the controller sends
            // dedicated key events for Enter, Tab, Backspace, and shortcuts.
            if (ch < 0x20 || ch == 0x7F)
            {
                continue;
            }

            inputs.Add(UnicodeKey(ch, up: false));
            inputs.Add(UnicodeKey(ch, up: true));

            if (inputs.Count >= 128)
            {
                Send(inputs.ToArray());
                inputs.Clear();
            }
        }

        if (inputs.Count > 0)
        {
            Send(inputs.ToArray());
        }
    }

    private static NativeMethods.INPUT UnicodeKey(char ch, bool up) => new()
    {
        type = NativeMethods.INPUT_KEYBOARD,
        u = new NativeMethods.INPUTUNION
        {
            ki = new NativeMethods.KEYBDINPUT
            {
                wVk = 0,
                wScan = ch,
                dwFlags = NativeMethods.KEYEVENTF_UNICODE | (up ? NativeMethods.KEYEVENTF_KEYUP : 0u),
            },
        },
    };

    private static void SendMouseMove(double nx, double ny, DisplayInfo display, uint buttonFlag, uint mouseData)
    {
        if (display.Width <= 0 || display.Height <= 0)
        {
            return;
        }

        // NaN coordinates mean "use the current cursor position" (e.g. a button event without motion).
        if (double.IsNaN(nx) || double.IsNaN(ny))
        {
            if (buttonFlag == 0)
            {
                return;
            }

            var buttonOnly = new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_MOUSE,
                u = new NativeMethods.INPUTUNION
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        mouseData = mouseData,
                        dwFlags = buttonFlag,
                    },
                },
            };
            Send(buttonOnly);
            return;
        }

        var clampedX = double.IsFinite(nx) ? Math.Clamp(nx, 0.0, 1.0) : 0.0;
        var clampedY = double.IsFinite(ny) ? Math.Clamp(ny, 0.0, 1.0) : 0.0;

        var screenX = display.X + clampedX * Math.Max(0, display.Width - 1);
        var screenY = display.Y + clampedY * Math.Max(0, display.Height - 1);

        var virtualScreen = DisplayEnumerator.GetVirtualScreenBounds();
        var spanX = Math.Max(1, virtualScreen.Width - 1);
        var spanY = Math.Max(1, virtualScreen.Height - 1);

        var absX = (int)Math.Round((screenX - virtualScreen.Left) * 65535.0 / spanX);
        var absY = (int)Math.Round((screenY - virtualScreen.Top) * 65535.0 / spanY);
        absX = Math.Clamp(absX, 0, 65535);
        absY = Math.Clamp(absY, 0, 65535);

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.INPUTUNION
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = absX,
                    dy = absY,
                    mouseData = mouseData,
                    dwFlags = NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK | buttonFlag,
                },
            },
        };

        Send(input);
    }

    private static void Send(params NativeMethods.INPUT[] inputs)
    {
        if (inputs.Length == 0 || WindowsDesktopState.IsSecureDesktopActive())
        {
            return;
        }

        NativeMethods.SendInput((uint)inputs.Length, inputs, InputSize);
    }
}
