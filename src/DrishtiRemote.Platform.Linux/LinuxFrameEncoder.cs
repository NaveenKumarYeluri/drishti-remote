using DrishtiRemote.Core.Platform;
using SkiaSharp;

namespace DrishtiRemote.Platform.Linux;

/// <summary>Frame hashing and JPEG encoding shared by the Linux capture backends (SkiaSharp).</summary>
internal static class LinuxFrameEncoder
{
    public static long HashBgra(ReadOnlySpan<byte> bgra)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        var hash = fnvOffset;
        foreach (var value in bgra)
        {
            hash ^= value;
            hash *= fnvPrime;
        }

        return unchecked((long)hash);
    }

    public static CapturedScreen? Encode(
        byte[] bgra,
        int width,
        int height,
        int x,
        int y,
        int jpegQuality,
        double scale,
        long frameHash)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
        {
            return null;
        }

        var quality = Math.Clamp(jpegQuality, 10, 95);
        scale = double.IsFinite(scale) ? Math.Clamp(scale, 0.25, 1.0) : 1.0;
        var targetWidth = Math.Max(1, (int)Math.Round(width * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(height * scale));
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);

        unsafe
        {
            fixed (byte* pixels = bgra)
            {
                using var full = new SKBitmap();
                if (!full.InstallPixels(info, (IntPtr)pixels, width * 4))
                {
                    return null;
                }

                SKBitmap? resized = null;
                try
                {
                    var source = full;
                    if (targetWidth != width || targetHeight != height)
                    {
                        resized = full.Resize(
                            new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Opaque),
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                        if (resized is not null)
                        {
                            source = resized;
                        }
                    }

                    using var image = SKImage.FromBitmap(source);
                    using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
                    if (data is null || data.Size == 0)
                    {
                        return null;
                    }

                    return new CapturedScreen
                    {
                        Width = source.Width,
                        Height = source.Height,
                        X = x,
                        Y = y,
                        Jpeg = data.ToArray(),
                        FrameHash = frameHash,
                    };
                }
                finally
                {
                    resized?.Dispose();
                }
            }
        }
    }
}
