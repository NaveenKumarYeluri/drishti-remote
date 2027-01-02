using System.Runtime.InteropServices;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Platform.Windows.Win32;
using SkiaSharp;

namespace DrishtiRemote.Platform.Windows;

/// <summary>
/// Windows screen capture using GDI BitBlt into a top-down 32bpp DIB section. The mouse cursor is
/// composited into the frame (so cursor-only movement produces a new frame hash), then the frame is
/// optionally resized and encoded as JPEG with SkiaSharp.
/// </summary>
public sealed class WindowsScreenCapture : IScreenCapture, ISecureDesktopState
{
    public bool IsSecureDesktopActive => WindowsDesktopState.IsSecureDesktopActive();

    public IReadOnlyList<DisplayInfo> GetDisplays() => DisplayEnumerator.GetDisplays();

    public CapturedScreen? Capture(DisplayInfo display, int jpegQuality, double scale, bool includeCursor = true)
    {
        ArgumentNullException.ThrowIfNull(display);
        if (display.Width <= 0 || display.Height <= 0 || WindowsDesktopState.IsSecureDesktopActive())
        {
            return null;
        }

        var quality = Math.Clamp(jpegQuality, 10, 95);
        scale = double.IsFinite(scale) ? Math.Clamp(scale, 0.25, 1.0) : 1.0;

        var width = display.Width;
        var height = display.Height;
        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }

        IntPtr memDc = IntPtr.Zero;
        IntPtr dib = IntPtr.Zero;
        IntPtr oldObject = IntPtr.Zero;
        try
        {
            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                return null;
            }

            var imageBytes = (long)width * height * 4;
            if (imageBytes <= 0 || imageBytes > uint.MaxValue)
            {
                return null;
            }

            var bmi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down DIB: first row is the top row.
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = NativeMethods.BI_RGB,
                    biSizeImage = (uint)imageBytes,
                },
            };

            dib = NativeMethods.CreateDIBSection(screenDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero)
            {
                return null;
            }

            oldObject = NativeMethods.SelectObject(memDc, dib);

            var copied = NativeMethods.BitBlt(
                memDc, 0, 0, width, height, screenDc, display.X, display.Y,
                NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);
            if (!copied)
            {
                copied = NativeMethods.BitBlt(memDc, 0, 0, width, height, screenDc, display.X, display.Y, NativeMethods.SRCCOPY);
            }

            if (!copied)
            {
                return null;
            }

            if (includeCursor)
            {
                DrawCursor(memDc, display);
            }

            var frameHash = HashPixels(bits, (long)width * height * 4);

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var full = new SKBitmap();
            if (!full.InstallPixels(info, bits, width * 4))
            {
                return null;
            }

            var targetWidth = Math.Max(1, (int)Math.Round(width * scale));
            var targetHeight = Math.Max(1, (int)Math.Round(height * scale));
            SKBitmap? resized = null;
            try
            {
                SKBitmap? encodedSource = full;
                if (targetWidth != width || targetHeight != height)
                {
                    resized = full.Resize(
                        new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Opaque),
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    if (resized is not null)
                    {
                        encodedSource = resized;
                    }
                }

                using var image = SKImage.FromBitmap(encodedSource);
                using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
                if (data is null || data.Size == 0)
                {
                    return null;
                }

                return new CapturedScreen
                {
                    Width = encodedSource.Width,
                    Height = encodedSource.Height,
                    X = display.X,
                    Y = display.Y,
                    Jpeg = data.ToArray(),
                    FrameHash = frameHash,
                };
            }
            finally
            {
                resized?.Dispose();
            }
        }
        finally
        {
            if (memDc != IntPtr.Zero && oldObject != IntPtr.Zero)
            {
                NativeMethods.SelectObject(memDc, oldObject);
            }

            if (dib != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(dib);
            }

            if (memDc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(memDc);
            }

            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void DrawCursor(IntPtr hdc, DisplayInfo display)
    {
        var cursorInfo = new NativeMethods.CURSORINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>(),
        };
        if (!NativeMethods.GetCursorInfo(ref cursorInfo) ||
            (cursorInfo.flags & NativeMethods.CURSOR_SHOWING) == 0 ||
            cursorInfo.hCursor == IntPtr.Zero)
        {
            return;
        }

        var x = cursorInfo.ptScreenPos.X;
        var y = cursorInfo.ptScreenPos.Y;
        if (x < display.X || y < display.Y || x >= display.X + display.Width || y >= display.Y + display.Height)
        {
            return;
        }

        var hotspotX = 0;
        var hotspotY = 0;
        if (NativeMethods.GetIconInfo(cursorInfo.hCursor, out var iconInfo))
        {
            hotspotX = iconInfo.xHotspot;
            hotspotY = iconInfo.yHotspot;
            if (iconInfo.hbmColor != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(iconInfo.hbmColor);
            }

            if (iconInfo.hbmMask != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(iconInfo.hbmMask);
            }
        }

        NativeMethods.DrawIconEx(
            hdc,
            x - display.X - hotspotX,
            y - display.Y - hotspotY,
            cursorInfo.hCursor,
            0,
            0,
            0,
            IntPtr.Zero,
            NativeMethods.DI_NORMAL);
    }

    private static unsafe long HashPixels(IntPtr bits, long byteCount)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        var hash = fnvOffset;
        var data = (ulong*)bits;
        var count = byteCount / sizeof(ulong);
        for (long i = 0; i < count; i++)
        {
            hash ^= data[i];
            hash *= fnvPrime;
        }

        return unchecked((long)hash);
    }

    public void Dispose()
    {
        // No persistent native resources; the DIB/DC are created per capture.
    }
}
