using System.Runtime.InteropServices;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Platform.Linux;

/// <summary>
/// X11 screen capture using XGetImage on the root window. The combined X screen is exposed as a
/// single display; per-monitor XRandR selection is not implemented yet.
/// </summary>
public sealed class X11ScreenCapture : IScreenCapture
{
    public string? LastError { get; private set; }

    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        IntPtr display = IntPtr.Zero;
        try
        {
            display = X11Native.XOpenDisplay(null);
            if (display == IntPtr.Zero)
            {
                LastError = "Could not open the X11 display.";
                return [];
            }

            var screen = X11Native.XDefaultScreen(display);
            var width = X11Native.XDisplayWidth(display, screen);
            var height = X11Native.XDisplayHeight(display, screen);
            if (width <= 0 || height <= 0)
            {
                LastError = "The X11 display reported invalid dimensions.";
                return [];
            }

            LastError = null;
            return
            [
                new DisplayInfo
                {
                    Index = 0,
                    Name = "X11",
                    X = 0,
                    Y = 0,
                    Width = width,
                    Height = height,
                    Primary = true,
                },
            ];
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            LastError = "libX11 is not available on this system.";
            return [];
        }
        finally
        {
            if (display != IntPtr.Zero)
            {
                X11Native.XCloseDisplay(display);
            }
        }
    }

    public CapturedScreen? Capture(DisplayInfo display, int jpegQuality, double scale, bool includeCursor = true)
    {
        ArgumentNullException.ThrowIfNull(display);
        IntPtr xdisplay = IntPtr.Zero;
        IntPtr image = IntPtr.Zero;
        try
        {
            xdisplay = X11Native.XOpenDisplay(null);
            if (xdisplay == IntPtr.Zero)
            {
                LastError = "Could not open the X11 display.";
                return null;
            }

            var screen = X11Native.XDefaultScreen(xdisplay);
            var root = X11Native.XDefaultRootWindow(xdisplay);
            var width = X11Native.XDisplayWidth(xdisplay, screen);
            var height = X11Native.XDisplayHeight(xdisplay, screen);
            if (width <= 0 || height <= 0)
            {
                LastError = "The X11 display reported invalid dimensions.";
                return null;
            }

            image = X11Native.XGetImage(
                xdisplay,
                root,
                0,
                0,
                (uint)width,
                (uint)height,
                X11Native.AllPlanes,
                X11Native.ZPixmap);
            if (image == IntPtr.Zero)
            {
                LastError = "XGetImage failed (is the X server reachable?).";
                return null;
            }

            var header = Marshal.PtrToStructure<X11Native.XImage>(image);
            if (header.Data == IntPtr.Zero || header.Width <= 0 || header.Height <= 0)
            {
                LastError = "XGetImage returned an invalid image.";
                return null;
            }

            var stride = header.BytesPerLine > 0 ? header.BytesPerLine : header.Width * 4;
            var total = (long)stride * header.Height;
            if (total <= 0 || total > 512L * 1024 * 1024)
            {
                LastError = "The X11 image was too large.";
                return null;
            }

            var pixels = new byte[total];
            Marshal.Copy(header.Data, pixels, 0, (int)total);
            if (!X11PixelConverter.TryConvertToBgra(
                    pixels,
                    header.Width,
                    header.Height,
                    stride,
                    header.BitsPerPixel,
                    header.ByteOrder,
                    header.RedMask,
                    header.GreenMask,
                    header.BlueMask,
                    out var bgra))
            {
                LastError = $"Unsupported X11 pixel format ({header.BitsPerPixel} bpp, order {header.ByteOrder}).";
                return null;
            }

            var hash = LinuxFrameEncoder.HashBgra(bgra);
            LastError = null;
            return LinuxFrameEncoder.Encode(bgra, header.Width, header.Height, 0, 0, jpegQuality, scale, hash);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            LastError = "libX11 is not available on this system.";
            return null;
        }
        finally
        {
            if (image != IntPtr.Zero)
            {
                X11Native.XDestroyImage(image);
            }

            if (xdisplay != IntPtr.Zero)
            {
                X11Native.XCloseDisplay(xdisplay);
            }
        }
    }

    public void Dispose()
    {
    }
}
