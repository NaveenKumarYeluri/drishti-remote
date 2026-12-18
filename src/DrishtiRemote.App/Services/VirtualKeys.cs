using Avalonia.Input;

namespace DrishtiRemote.App.Services;

/// <summary>Maps Avalonia keys to Windows virtual-key codes for the remote host.</summary>
public static class VirtualKeys
{
    public const int VkBack = 0x08;
    public const int VkTab = 0x09;
    public const int VkReturn = 0x0D;
    public const int VkEscape = 0x1B;
    public const int VkSpace = 0x20;

    /// <summary>True for keys that normally produce text (and so should travel through TextInput unless a shortcut modifier is held).</summary>
    public static bool IsTextKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => true,
        >= Key.D0 and <= Key.D9 => true,
        >= Key.NumPad0 and <= Key.NumPad9 => true,
        Key.Space => true,
        Key.Multiply or Key.Add or Key.Separator or Key.Subtract or Key.Decimal or Key.Divide => true,
        Key.OemSemicolon or Key.OemPlus or Key.OemComma or Key.OemMinus or Key.OemPeriod or Key.OemQuestion => true,
        Key.OemTilde or Key.OemOpenBrackets or Key.OemPipe or Key.OemCloseBrackets or Key.OemQuotes => true,
        Key.Oem8 or Key.Oem102 => true,
        _ => false,
    };

    public static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or
        Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

    public static bool IsControlKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl;

    public static bool IsAltKey(Key key) => key is Key.LeftAlt or Key.RightAlt;

    public static bool IsShiftKey(Key key) => key is Key.LeftShift or Key.RightShift;

    public static bool IsWindowsKey(Key key) => key is Key.LWin or Key.RWin;

    public static bool TryGetVirtualKey(Key key, out int virtualKey, out bool extended)
    {
        extended = false;

        if (key is >= Key.A and <= Key.Z)
        {
            virtualKey = 0x41 + (key - Key.A);
            return true;
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            virtualKey = 0x30 + (key - Key.D0);
            return true;
        }

        if (key is >= Key.NumPad0 and <= Key.NumPad9)
        {
            virtualKey = 0x60 + (key - Key.NumPad0);
            return true;
        }

        if (key is >= Key.F1 and <= Key.F24)
        {
            virtualKey = 0x70 + (key - Key.F1);
            return true;
        }

        switch (key)
        {
            case Key.Back: virtualKey = 0x08; return true;
            case Key.Tab: virtualKey = 0x09; return true;
            case Key.Enter: virtualKey = 0x0D; return true;
            case Key.Pause: virtualKey = 0x13; return true;
            case Key.CapsLock: virtualKey = 0x14; return true;
            case Key.Escape: virtualKey = 0x1B; return true;
            case Key.Space: virtualKey = 0x20; return true;
            case Key.PageUp: virtualKey = 0x21; extended = true; return true;
            case Key.PageDown: virtualKey = 0x22; extended = true; return true;
            case Key.End: virtualKey = 0x23; extended = true; return true;
            case Key.Home: virtualKey = 0x24; extended = true; return true;
            case Key.Left: virtualKey = 0x25; extended = true; return true;
            case Key.Up: virtualKey = 0x26; extended = true; return true;
            case Key.Right: virtualKey = 0x27; extended = true; return true;
            case Key.Down: virtualKey = 0x28; extended = true; return true;
            case Key.Select: virtualKey = 0x29; return true;
            case Key.PrintScreen: virtualKey = 0x2C; extended = true; return true;
            case Key.Insert: virtualKey = 0x2D; extended = true; return true;
            case Key.Delete: virtualKey = 0x2E; extended = true; return true;
            case Key.Help: virtualKey = 0x2F; return true;
            case Key.LWin: virtualKey = 0x5B; extended = true; return true;
            case Key.RWin: virtualKey = 0x5C; extended = true; return true;
            case Key.Apps: virtualKey = 0x5D; extended = true; return true;
            case Key.Sleep: virtualKey = 0x5F; return true;
            case Key.Multiply: virtualKey = 0x6A; return true;
            case Key.Add: virtualKey = 0x6B; return true;
            case Key.Separator: virtualKey = 0x6C; return true;
            case Key.Subtract: virtualKey = 0x6D; return true;
            case Key.Decimal: virtualKey = 0x6E; return true;
            case Key.Divide: virtualKey = 0x6F; extended = true; return true;
            case Key.NumLock: virtualKey = 0x90; extended = true; return true;
            case Key.Scroll: virtualKey = 0x91; return true;
            case Key.LeftShift: virtualKey = 0xA0; return true;
            case Key.RightShift: virtualKey = 0xA1; return true;
            case Key.LeftCtrl: virtualKey = 0xA2; return true;
            case Key.RightCtrl: virtualKey = 0xA3; extended = true; return true;
            case Key.LeftAlt: virtualKey = 0xA4; return true;
            case Key.RightAlt: virtualKey = 0xA5; extended = true; return true;
            case Key.BrowserBack: virtualKey = 0xA6; return true;
            case Key.BrowserForward: virtualKey = 0xA7; return true;
            case Key.BrowserRefresh: virtualKey = 0xA8; return true;
            case Key.BrowserStop: virtualKey = 0xA9; return true;
            case Key.BrowserSearch: virtualKey = 0xAA; return true;
            case Key.BrowserFavorites: virtualKey = 0xAB; return true;
            case Key.BrowserHome: virtualKey = 0xAC; return true;
            case Key.VolumeMute: virtualKey = 0xAD; extended = true; return true;
            case Key.VolumeDown: virtualKey = 0xAE; extended = true; return true;
            case Key.VolumeUp: virtualKey = 0xAF; extended = true; return true;
            case Key.MediaNextTrack: virtualKey = 0xB0; extended = true; return true;
            case Key.MediaPreviousTrack: virtualKey = 0xB1; extended = true; return true;
            case Key.MediaStop: virtualKey = 0xB2; extended = true; return true;
            case Key.MediaPlayPause: virtualKey = 0xB3; extended = true; return true;
            case Key.LaunchMail: virtualKey = 0xB4; extended = true; return true;
            case Key.SelectMedia: virtualKey = 0xB5; extended = true; return true;
            case Key.LaunchApplication1: virtualKey = 0xB6; extended = true; return true;
            case Key.LaunchApplication2: virtualKey = 0xB7; extended = true; return true;
            case Key.OemSemicolon: virtualKey = 0xBA; return true;
            case Key.OemPlus: virtualKey = 0xBB; return true;
            case Key.OemComma: virtualKey = 0xBC; return true;
            case Key.OemMinus: virtualKey = 0xBD; return true;
            case Key.OemPeriod: virtualKey = 0xBE; return true;
            case Key.OemQuestion: virtualKey = 0xBF; return true;
            case Key.OemTilde: virtualKey = 0xC0; return true;
            case Key.OemOpenBrackets: virtualKey = 0xDB; return true;
            case Key.OemPipe: virtualKey = 0xDC; return true;
            case Key.OemCloseBrackets: virtualKey = 0xDD; return true;
            case Key.OemQuotes: virtualKey = 0xDE; return true;
            case Key.Oem8: virtualKey = 0xDF; return true;
            case Key.Oem102: virtualKey = 0xE2; return true;
            default:
                virtualKey = 0;
                return false;
        }
    }
}
