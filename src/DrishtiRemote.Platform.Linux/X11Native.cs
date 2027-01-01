using System.Numerics;
using System.Runtime.InteropServices;

namespace DrishtiRemote.Platform.Linux;

internal static class X11Native
{
    public const string LibX11 = "libX11.so.6";
    public const string LibXtst = "libXtst.so.6";
    public const ulong AllPlanes = ulong.MaxValue;
    public const int ZPixmap = 2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct XImageFuncs
    {
        public IntPtr CreateImage;
        public IntPtr DestroyImage;
        public IntPtr GetPixel;
        public IntPtr PutPixel;
        public IntPtr SubImage;
        public IntPtr AddPixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct XImage
    {
        public int Width;
        public int Height;
        public int XOffset;
        public int Format;
        public IntPtr Data;
        public int ByteOrder;
        public int BitmapUnit;
        public int BitmapBitOrder;
        public int BitmapPad;
        public int Depth;
        public int BytesPerLine;
        public int BitsPerPixel;
        public IntPtr Obdata;
        public XImageFuncs Funcs;
        public nuint RedMask;
        public nuint GreenMask;
        public nuint BlueMask;
    }

    [DllImport(LibX11)]
    internal static extern IntPtr XOpenDisplay(string? displayName);

    [DllImport(LibX11)]
    internal static extern int XCloseDisplay(IntPtr display);

    [DllImport(LibX11)]
    internal static extern int XDefaultScreen(IntPtr display);

    [DllImport(LibX11)]
    internal static extern IntPtr XDefaultRootWindow(IntPtr display);

    [DllImport(LibX11)]
    internal static extern int XDisplayWidth(IntPtr display, int screen);

    [DllImport(LibX11)]
    internal static extern int XDisplayHeight(IntPtr display, int screen);

    [DllImport(LibX11)]
    internal static extern IntPtr XGetImage(
        IntPtr display,
        IntPtr drawable,
        int x,
        int y,
        uint width,
        uint height,
        ulong planeMask,
        int format);

    [DllImport(LibX11)]
    internal static extern int XDestroyImage(IntPtr ximage);

    [DllImport(LibX11)]
    internal static extern int XFree(IntPtr data);

    [DllImport(LibX11)]
    internal static extern int XFlush(IntPtr display);

    [DllImport(LibX11)]
    internal static extern int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);

    [DllImport(LibX11)]
    internal static extern byte XKeysymToKeycode(IntPtr display, nuint keysym);

    [DllImport(LibX11)]
    internal static extern int XDisplayKeycodes(IntPtr display, out int minKeycodes, out int maxKeycodes);

    [DllImport(LibX11)]
    internal static extern IntPtr XGetKeyboardMapping(
        IntPtr display,
        byte firstKeycode,
        int keycodeCount,
        out int keysymsPerKeycode);

    [DllImport(LibX11)]
    internal static extern int XChangeKeyboardMapping(
        IntPtr display,
        int firstKeycode,
        int keysymsPerKeycode,
        ref nuint keysyms,
        int numCodes);

    [DllImport(LibXtst)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool XTestQueryExtension(
        IntPtr display,
        out int eventBase,
        out int errorBase,
        out int major,
        out int minor);

    [DllImport(LibXtst)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool XTestFakeMotionEvent(IntPtr display, int screenNumber, int x, int y, ulong delay);

    [DllImport(LibXtst)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool XTestFakeButtonEvent(IntPtr display, uint button, [MarshalAs(UnmanagedType.Bool)] bool isPress, ulong delay);

    [DllImport(LibXtst)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool XTestFakeKeyEvent(IntPtr display, uint keycode, [MarshalAs(UnmanagedType.Bool)] bool isPress, ulong delay);
}

/// <summary>Converts truecolor X11 XImage pixels (24/32 bpp) to BGRA for JPEG encoding.</summary>
internal static class X11PixelConverter
{
    public static bool TryConvertToBgra(
        byte[] source,
        int width,
        int height,
        int bytesPerLine,
        int bitsPerPixel,
        int byteOrder,
        nuint redMask,
        nuint greenMask,
        nuint blueMask,
        out byte[] bgra)
    {
        bgra = [];
        if (width <= 0 || height <= 0 || bitsPerPixel is not (24 or 32))
        {
            return false;
        }

        var bytesPerPixel = bitsPerPixel / 8;
        if (bytesPerLine < width * bytesPerPixel || source.Length < (long)bytesPerLine * height)
        {
            return false;
        }

        if (redMask == 0 && greenMask == 0 && blueMask == 0)
        {
            if (bitsPerPixel == 32)
            {
                redMask = 0x00FF0000;
                greenMask = 0x0000FF00;
                blueMask = 0x000000FF;
            }
            else
            {
                redMask = 0xFF0000;
                greenMask = 0x00FF00;
                blueMask = 0x0000FF;
            }
        }

        var result = new byte[(long)width * height * 4];
        var destination = 0;
        for (var y = 0; y < height; y++)
        {
            var row = y * bytesPerLine;
            for (var x = 0; x < width; x++)
            {
                var offset = row + x * bytesPerPixel;
                uint pixel;
                if (bitsPerPixel == 32)
                {
                    pixel = byteOrder == 0
                        ? (uint)(source[offset] | (source[offset + 1] << 8) | (source[offset + 2] << 16) | (source[offset + 3] << 24))
                        : (uint)((source[offset] << 24) | (source[offset + 1] << 16) | (source[offset + 2] << 8) | source[offset + 3]);
                }
                else
                {
                    pixel = byteOrder == 0
                        ? (uint)(source[offset] | (source[offset + 1] << 8) | (source[offset + 2] << 16))
                        : (uint)((source[offset] << 16) | (source[offset + 1] << 8) | source[offset + 2]);
                }

                result[destination++] = ExtractChannel(pixel, blueMask);
                result[destination++] = ExtractChannel(pixel, greenMask);
                result[destination++] = ExtractChannel(pixel, redMask);
                result[destination++] = 255;
            }
        }

        bgra = result;
        return true;
    }

    private static byte ExtractChannel(uint pixel, nuint mask)
    {
        if (mask == 0)
        {
            return 0;
        }

        var shift = BitOperations.TrailingZeroCount((ulong)mask);
        var maximum = (ulong)mask >> shift;
        if (maximum == 0)
        {
            return 0;
        }

        var value = ((ulong)pixel >> shift) & maximum;
        return (byte)Math.Clamp((value * 255 + maximum / 2) / maximum, 0, 255);
    }
}
