using System.Globalization;
using System.Text;

namespace DrishtiRemote.Platform.Linux;

/// <summary>
/// Maps controller protocol Windows virtual-key codes and text to X11 keysyms and Linux evdev
/// key codes. Kept pure so it can be unit-tested on any development host.
/// </summary>
public static class LinuxKeyMap
{
    public const nuint XkBackSpace = 0xFF08;
    public const nuint XkTab = 0xFF09;
    public const nuint XkReturn = 0xFF0D;
    public const nuint XkEscape = 0xFF1B;
    public const nuint XkHome = 0xFF50;
    public const nuint XkLeft = 0xFF51;
    public const nuint XkUp = 0xFF52;
    public const nuint XkRight = 0xFF53;
    public const nuint XkDown = 0xFF54;
    public const nuint XkPrior = 0xFF55;
    public const nuint XkNext = 0xFF56;
    public const nuint XkEnd = 0xFF57;
    public const nuint XkInsert = 0xFF63;
    public const nuint XkDelete = 0xFFFF;
    public const nuint XkShiftL = 0xFFE1;
    public const nuint XkShiftR = 0xFFE2;
    public const nuint XkControlL = 0xFFE3;
    public const nuint XkControlR = 0xFFE4;
    public const nuint XkAltL = 0xFFE9;
    public const nuint XkAltR = 0xFFEA;
    public const nuint XkSuperL = 0xFFEB;
    public const nuint XkSuperR = 0xFFEC;
    public const nuint XkMenu = 0xFF67;
    public const nuint XkCapsLock = 0xFFE5;
    public const nuint XkNumLock = 0xFF7F;
    public const nuint XkScrollLock = 0xFF14;
    public const nuint XkPrint = 0xFF61;
    public const nuint XkPause = 0xFF13;

    // Linux evdev key codes (include/uapi/linux/input-event-codes.h)
    public const ushort EvKeyEsc = 1;
    public const ushort EvKey1 = 2;
    public const ushort EvKey0 = 11;
    public const ushort EvKeyMinus = 12;
    public const ushort EvKeyEqual = 13;
    public const ushort EvKeyBackspace = 14;
    public const ushort EvKeyTab = 15;
    public const ushort EvKeyQ = 16;
    public const ushort EvKeyW = 17;
    public const ushort EvKeyE = 18;
    public const ushort EvKeyR = 19;
    public const ushort EvKeyT = 20;
    public const ushort EvKeyY = 21;
    public const ushort EvKeyU = 22;
    public const ushort EvKeyI = 23;
    public const ushort EvKeyO = 24;
    public const ushort EvKeyP = 25;
    public const ushort EvKeyLeftBrace = 26;
    public const ushort EvKeyRightBrace = 27;
    public const ushort EvKeyEnter = 28;
    public const ushort EvKeyLeftCtrl = 29;
    public const ushort EvKeyA = 30;
    public const ushort EvKeyS = 31;
    public const ushort EvKeyD = 32;
    public const ushort EvKeyF = 33;
    public const ushort EvKeyG = 34;
    public const ushort EvKeyH = 35;
    public const ushort EvKeyJ = 36;
    public const ushort EvKeyK = 37;
    public const ushort EvKeyL = 38;
    public const ushort EvKeySemicolon = 39;
    public const ushort EvKeyApostrophe = 40;
    public const ushort EvKeyGrave = 41;
    public const ushort EvKeyLeftShift = 42;
    public const ushort EvKeyBackslash = 43;
    public const ushort EvKeyZ = 44;
    public const ushort EvKeyX = 45;
    public const ushort EvKeyC = 46;
    public const ushort EvKeyV = 47;
    public const ushort EvKeyB = 48;
    public const ushort EvKeyN = 49;
    public const ushort EvKeyM = 50;
    public const ushort EvKeyComma = 51;
    public const ushort EvKeyDot = 52;
    public const ushort EvKeySlash = 53;
    public const ushort EvKeyRightShift = 54;
    public const ushort EvKeyKpMultiply = 55;
    public const ushort EvKeyLeftAlt = 56;
    public const ushort EvKeySpace = 57;
    public const ushort EvKeyCapsLock = 58;
    public const ushort EvKeyF1 = 59;
    public const ushort EvKeyF2 = 60;
    public const ushort EvKeyF3 = 61;
    public const ushort EvKeyF4 = 62;
    public const ushort EvKeyF5 = 63;
    public const ushort EvKeyF6 = 64;
    public const ushort EvKeyF7 = 65;
    public const ushort EvKeyF8 = 66;
    public const ushort EvKeyF9 = 67;
    public const ushort EvKeyF10 = 68;
    public const ushort EvKeyNumLock = 69;
    public const ushort EvKeyScrollLock = 70;
    public const ushort EvKeyKp7 = 71;
    public const ushort EvKeyKp8 = 72;
    public const ushort EvKeyKp9 = 73;
    public const ushort EvKeyKpMinus = 74;
    public const ushort EvKeyKp4 = 75;
    public const ushort EvKeyKp5 = 76;
    public const ushort EvKeyKp6 = 77;
    public const ushort EvKeyKpPlus = 78;
    public const ushort EvKeyKp1 = 79;
    public const ushort EvKeyKp2 = 80;
    public const ushort EvKeyKp3 = 81;
    public const ushort EvKeyKp0 = 82;
    public const ushort EvKeyKpDot = 83;
    public const ushort EvKeyF11 = 87;
    public const ushort EvKeyF12 = 88;
    public const ushort EvKeyKpEnter = 96;
    public const ushort EvKeyRightCtrl = 97;
    public const ushort EvKeyKpDivide = 98;
    public const ushort EvKeyPrint = 99;
    public const ushort EvKeyRightAlt = 100;
    public const ushort EvKeyHome = 102;
    public const ushort EvKeyUp = 103;
    public const ushort EvKeyPageUp = 104;
    public const ushort EvKeyLeft = 105;
    public const ushort EvKeyRight = 106;
    public const ushort EvKeyEnd = 107;
    public const ushort EvKeyDown = 108;
    public const ushort EvKeyPageDown = 109;
    public const ushort EvKeyInsert = 110;
    public const ushort EvKeyDelete = 111;
    public const ushort EvKeyPause = 119;
    public const ushort EvKeyLeftMeta = 125;
    public const ushort EvKeyRightMeta = 126;
    public const ushort EvKeyMenu = 127;

    /// <summary>Maps a Windows virtual-key code (wire protocol) to an X11 keysym; 0 when unknown.</summary>
    public static nuint VirtualKeyToKeysym(int vk)
    {
        if (vk is >= 0x41 and <= 0x5A)
        {
            return (nuint)('a' + (vk - 0x41));
        }

        if (vk is >= 0x30 and <= 0x39)
        {
            return (nuint)('0' + (vk - 0x30));
        }

        if (vk is >= 0x70 and <= 0x87)
        {
            return 0xFFBE + (nuint)(vk - 0x70); // XK_F1..XK_F24
        }

        if (vk is >= 0x60 and <= 0x69)
        {
            return 0xFFB0 + (nuint)(vk - 0x60); // XK_KP_0..XK_KP_9
        }

        return vk switch
        {
            0x08 => XkBackSpace,
            0x09 => XkTab,
            0x0D => XkReturn,
            0x13 => XkPause,
            0x14 => XkCapsLock,
            0x1B => XkEscape,
            0x20 => (nuint)' ',
            0x21 => XkPrior,
            0x22 => XkNext,
            0x23 => XkEnd,
            0x24 => XkHome,
            0x25 => XkLeft,
            0x26 => XkUp,
            0x27 => XkRight,
            0x28 => XkDown,
            0x2D => XkInsert,
            0x2E => XkDelete,
            0x5B => XkSuperL,
            0x5C => XkSuperR,
            0x5D => XkMenu,
            0x6A => 0xFFAA, // KP_Multiply
            0x6B => 0xFFAB, // KP_Add
            0x6C => 0xFFAC, // KP_Separator
            0x6D => 0xFFAD, // KP_Subtract
            0x6E => 0xFFAE, // KP_Decimal
            0x6F => 0xFFAF, // KP_Divide
            0x90 => XkNumLock,
            0x91 => XkScrollLock,
            0x10 => XkShiftL,
            0x11 => XkControlL,
            0x12 => XkAltL,
            0xA0 => XkShiftL,
            0xA1 => XkShiftR,
            0xA2 => XkControlL,
            0xA3 => XkControlR,
            0xA4 => XkAltL,
            0xA5 => XkAltR,
            0xBA => (nuint)';',
            0xBB => (nuint)'=',
            0xBC => (nuint)',',
            0xBD => (nuint)'-',
            0xBE => (nuint)'.',
            0xBF => (nuint)'/',
            0xC0 => (nuint)'`',
            0xDB => (nuint)'[',
            0xDC => (nuint)'\\',
            0xDD => (nuint)']',
            0xDE => (nuint)'\'',
            _ => 0,
        };
    }

    /// <summary>Maps a Windows virtual-key code to a Linux evdev key code; 0 when unknown.</summary>
    public static ushort VirtualKeyToEvdev(int vk)
    {
        var letter = vk switch
        {
            0x41 => EvKeyA,
            0x42 => EvKeyB,
            0x43 => EvKeyC,
            0x44 => EvKeyD,
            0x45 => EvKeyE,
            0x46 => EvKeyF,
            0x47 => EvKeyG,
            0x48 => EvKeyH,
            0x49 => EvKeyI,
            0x4A => EvKeyJ,
            0x4B => EvKeyK,
            0x4C => EvKeyL,
            0x4D => EvKeyM,
            0x4E => EvKeyN,
            0x4F => EvKeyO,
            0x50 => EvKeyP,
            0x51 => EvKeyQ,
            0x52 => EvKeyR,
            0x53 => EvKeyS,
            0x54 => EvKeyT,
            0x55 => EvKeyU,
            0x56 => EvKeyV,
            0x57 => EvKeyW,
            0x58 => EvKeyX,
            0x59 => EvKeyY,
            0x5A => EvKeyZ,
            _ => (ushort)0,
        };
        if (letter != 0)
        {
            return letter;
        }

        if (vk is >= 0x30 and <= 0x39)
        {
            return vk == 0x30 ? EvKey0 : (ushort)(EvKey1 + (vk - 0x31));
        }

        if (vk is >= 0x60 and <= 0x69)
        {
            return vk switch
            {
                0x60 => EvKeyKp0,
                0x61 => EvKeyKp1,
                0x62 => EvKeyKp2,
                0x63 => EvKeyKp3,
                0x64 => EvKeyKp4,
                0x65 => EvKeyKp5,
                0x66 => EvKeyKp6,
                0x67 => EvKeyKp7,
                0x68 => EvKeyKp8,
                _ => EvKeyKp9,
            };
        }

        if (vk is >= 0x70 and <= 0x79)
        {
            return (ushort)(EvKeyF1 + (vk - 0x70)); // F1..F10 contiguous
        }

        return vk switch
        {
            0x7A => EvKeyF11,
            0x7B => EvKeyF12,
            0x08 => EvKeyBackspace,
            0x09 => EvKeyTab,
            0x0D => EvKeyEnter,
            0x13 => EvKeyPause,
            0x14 => EvKeyCapsLock,
            0x1B => EvKeyEsc,
            0x20 => EvKeySpace,
            0x21 => EvKeyPageUp,
            0x22 => EvKeyPageDown,
            0x23 => EvKeyEnd,
            0x24 => EvKeyHome,
            0x25 => EvKeyLeft,
            0x26 => EvKeyUp,
            0x27 => EvKeyRight,
            0x28 => EvKeyDown,
            0x2D => EvKeyInsert,
            0x2E => EvKeyDelete,
            0x5B => EvKeyLeftMeta,
            0x5C => EvKeyRightMeta,
            0x5D => EvKeyMenu,
            0x6A => EvKeyKpMultiply,
            0x6B => EvKeyKpPlus,
            0x6D => EvKeyKpMinus,
            0x6E => EvKeyKpDot,
            0x6F => EvKeyKpDivide,
            0x90 => EvKeyNumLock,
            0x91 => EvKeyScrollLock,
            0x10 => EvKeyLeftShift,
            0x11 => EvKeyLeftCtrl,
            0x12 => EvKeyLeftAlt,
            0xA0 => EvKeyLeftShift,
            0xA1 => EvKeyRightShift,
            0xA2 => EvKeyLeftCtrl,
            0xA3 => EvKeyRightCtrl,
            0xA4 => EvKeyLeftAlt,
            0xA5 => EvKeyRightAlt,
            0xBA => EvKeySemicolon,
            0xBB => EvKeyEqual,
            0xBC => EvKeyComma,
            0xBD => EvKeyMinus,
            0xBE => EvKeyDot,
            0xBF => EvKeySlash,
            0xC0 => EvKeyGrave,
            0xDB => EvKeyLeftBrace,
            0xDC => EvKeyBackslash,
            0xDD => EvKeyRightBrace,
            0xDE => EvKeyApostrophe,
            _ => 0,
        };
    }

    /// <summary>Converts a Unicode scalar to an X11 keysym (Latin-1 direct, otherwise Unicode keysym range).</summary>
    public static nuint RuneToKeysym(Rune rune)
    {
        var value = rune.Value;
        if (value == '\n' || value == '\r')
        {
            return XkReturn;
        }

        if (value == '\t')
        {
            return XkTab;
        }

        if (value == 0x7F || value < 0x20)
        {
            return 0;
        }

        return value <= 0xFF ? (nuint)value : 0x01000000u | (nuint)value;
    }

    /// <summary>
    /// Maps a printable ASCII character to a US-layout evdev key and shift state. Non-ASCII
    /// characters cannot be represented directly by evdev key events and return false.
    /// </summary>
    public static bool TryCharToEvdev(Rune rune, out ushort keyCode, out bool shift)
    {
        shift = false;
        keyCode = 0;
        var ch = rune.Value;
        if (ch is >= 'a' and <= 'z')
        {
            keyCode = VirtualKeyToEvdev(0x41 + (ch - 'a'));
            return keyCode != 0;
        }

        if (ch is >= 'A' and <= 'Z')
        {
            keyCode = VirtualKeyToEvdev(0x41 + (ch - 'A'));
            shift = true;
            return keyCode != 0;
        }

        if (ch is >= '0' and <= '9')
        {
            keyCode = VirtualKeyToEvdev(0x30 + (ch - '0'));
            return keyCode != 0;
        }

        switch (ch)
        {
            case ' ':
                keyCode = EvKeySpace;
                return true;
            case '\n':
            case '\r':
                keyCode = EvKeyEnter;
                return true;
            case '\t':
                keyCode = EvKeyTab;
                return true;
            case '!': keyCode = EvKey1; shift = true; return true;
            case '@': keyCode = EvKey1 + 1; shift = true; return true;
            case '#': keyCode = EvKey1 + 2; shift = true; return true;
            case '$': keyCode = EvKey1 + 3; shift = true; return true;
            case '%': keyCode = EvKey1 + 4; shift = true; return true;
            case '^': keyCode = EvKey1 + 5; shift = true; return true;
            case '&': keyCode = EvKey1 + 6; shift = true; return true;
            case '*': keyCode = EvKey1 + 7; shift = true; return true;
            case '(': keyCode = EvKey1 + 8; shift = true; return true;
            case ')': keyCode = EvKey0; shift = true; return true;
            case '-': keyCode = EvKeyMinus; return true;
            case '_': keyCode = EvKeyMinus; shift = true; return true;
            case '=': keyCode = EvKeyEqual; return true;
            case '+': keyCode = EvKeyEqual; shift = true; return true;
            case '[': keyCode = EvKeyLeftBrace; return true;
            case '{': keyCode = EvKeyLeftBrace; shift = true; return true;
            case ']': keyCode = EvKeyRightBrace; return true;
            case '}': keyCode = EvKeyRightBrace; shift = true; return true;
            case '\\': keyCode = EvKeyBackslash; return true;
            case '|': keyCode = EvKeyBackslash; shift = true; return true;
            case ';': keyCode = EvKeySemicolon; return true;
            case ':': keyCode = EvKeySemicolon; shift = true; return true;
            case '\'': keyCode = EvKeyApostrophe; return true;
            case '"': keyCode = EvKeyApostrophe; shift = true; return true;
            case '`': keyCode = EvKeyGrave; return true;
            case '~': keyCode = EvKeyGrave; shift = true; return true;
            case ',': keyCode = EvKeyComma; return true;
            case '<': keyCode = EvKeyComma; shift = true; return true;
            case '.': keyCode = EvKeyDot; return true;
            case '>': keyCode = EvKeyDot; shift = true; return true;
            case '/': keyCode = EvKeySlash; return true;
            case '?': keyCode = EvKeySlash; shift = true; return true;
            default:
                return false;
        }
    }
}
