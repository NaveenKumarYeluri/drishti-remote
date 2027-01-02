using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Platform.Windows.Win32;
using SkiaSharp;

namespace DrishtiRemote.Platform.Windows;

/// <summary>
/// Win32 clipboard access: plain text (CF_UNICODETEXT), images (registered PNG format or CF_DIB/DIBV5),
/// and copied file lists (CF_HDROP). All formats use short retries for clipboard contention.
/// </summary>
public sealed class WindowsClipboard : IClipboardAccess
{
    private const int MaxTextChars = 4 * 1024 * 1024;
    private const long MaxDibBytes = 72L * 1024 * 1024;
    private const long MaxDibPixels = 16_000_000;
    private const int OpenAttempts = 8;
    private const int RetryDelayMs = 15;

    public long? ChangeToken => NativeMethods.GetClipboardSequenceNumber();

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

        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        return SetClipboardEntries((NativeMethods.CF_UNICODETEXT, bytes));
    }

    public IReadOnlyList<string> GetFiles()
    {
        var opened = false;
        try
        {
            opened = TryOpenClipboard();
            if (!opened)
            {
                return [];
            }

            if (!NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_HDROP))
            {
                return [];
            }

            var handle = NativeMethods.GetClipboardData(NativeMethods.CF_HDROP);
            if (handle == IntPtr.Zero)
            {
                return [];
            }

            var count = NativeMethods.DragQueryFile(handle, 0xFFFFFFFF, null, 0);
            var limit = Math.Min(count, 256u);
            var files = new List<string>((int)limit);
            for (uint i = 0; i < limit; i++)
            {
                var length = NativeMethods.DragQueryFile(handle, i, null, 0);
                if (length == 0)
                {
                    continue;
                }

                var buffer = new char[length + 1];
                var copied = NativeMethods.DragQueryFile(handle, i, buffer, (uint)buffer.Length);
                if (copied > 0)
                {
                    files.Add(new string(buffer, 0, (int)copied));
                }
            }

            return files;
        }
        catch
        {
            return [];
        }
        finally
        {
            if (opened)
            {
                NativeMethods.CloseClipboard();
            }
        }
    }

    public bool SetFiles(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var files = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        if (files.Length == 0)
        {
            return false;
        }

        var entries = SetClipboardEntries((NativeMethods.CF_HDROP, BuildFileDrop(files)));
        return entries;
    }

    public byte[]? GetImagePng()
    {
        var opened = false;
        try
        {
            opened = TryOpenClipboard();
            if (!opened)
            {
                return null;
            }

            var pngFormat = NativeMethods.RegisterClipboardFormat("PNG");
            if (pngFormat != 0 && NativeMethods.IsClipboardFormatAvailable(pngFormat))
            {
                var pngHandle = NativeMethods.GetClipboardData(pngFormat);
                if (pngHandle == IntPtr.Zero)
                {
                    return null;
                }

                var png = ReadGlobalBytes(pngHandle, ClipboardRules.MaxImageBytes + 1);
                return png is not null && ClipboardRules.IsValidImage(png) ? png : null;
            }

            var dibFormat = NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_DIBV5)
                ? NativeMethods.CF_DIBV5
                : NativeMethods.CF_DIB;
            if (!NativeMethods.IsClipboardFormatAvailable(dibFormat))
            {
                return null;
            }

            var dibHandle = NativeMethods.GetClipboardData(dibFormat);
            if (dibHandle == IntPtr.Zero)
            {
                return null;
            }

            var dib = ReadGlobalBytes(dibHandle, MaxDibBytes);
            return dib is null ? null : DecodeDibToPng(dib);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (opened)
            {
                NativeMethods.CloseClipboard();
            }
        }
    }

    public bool SetImagePng(byte[] png)
    {
        if (!ClipboardRules.IsValidImage(png))
        {
            return false;
        }

        var dib = BuildOpaqueDib24(png);
        if (dib is null)
        {
            return false;
        }

        var pngFormat = NativeMethods.RegisterClipboardFormat("PNG");
        return pngFormat != 0
            ? SetClipboardEntries((pngFormat, png), (NativeMethods.CF_DIB, dib))
            : SetClipboardEntries((NativeMethods.CF_DIB, dib));
    }

    private static bool SetClipboardEntries(params (uint Format, byte[] Data)[] entries)
    {
        var opened = false;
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

            foreach (var (format, data) in entries)
            {
                if (data.Length == 0)
                {
                    continue;
                }

                var global = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, (UIntPtr)data.Length);
                if (global == IntPtr.Zero)
                {
                    return false;
                }

                var pointer = NativeMethods.GlobalLock(global);
                if (pointer == IntPtr.Zero)
                {
                    NativeMethods.GlobalFree(global);
                    return false;
                }

                try
                {
                    Marshal.Copy(data, 0, pointer, data.Length);
                }
                finally
                {
                    NativeMethods.GlobalUnlock(global);
                }

                if (NativeMethods.SetClipboardData(format, global) == IntPtr.Zero)
                {
                    NativeMethods.GlobalFree(global);
                    return false;
                }
                // Ownership transferred to the clipboard; do not free the handle here.
            }

            return true;
        }
        finally
        {
            if (opened)
            {
                NativeMethods.CloseClipboard();
            }
        }
    }

    private static byte[] BuildFileDrop(string[] files)
    {
        var list = string.Join('\0', files) + "\0\0";
        var headerSize = Marshal.SizeOf<NativeMethods.DROPFILES>();
        var header = new NativeMethods.DROPFILES
        {
            pFiles = (uint)headerSize,
            pt = new NativeMethods.POINT { X = 0, Y = 0 },
            fNC = 0,
            fWide = 1,
        };
        var headerPtr = Marshal.AllocHGlobal(headerSize);
        try
        {
            Marshal.StructureToPtr(header, headerPtr, false);
            var pathBytes = Encoding.Unicode.GetBytes(list);
            var output = new byte[headerSize + pathBytes.Length];
            Marshal.Copy(headerPtr, output, 0, headerSize);
            pathBytes.CopyTo(output, headerSize);
            return output;
        }
        finally
        {
            Marshal.FreeHGlobal(headerPtr);
        }
    }

    private static byte[]? ReadGlobalBytes(IntPtr handle, long maxBytes)
    {
        var size = (long)NativeMethods.GlobalSize(handle).ToUInt64();
        if (size <= 0 || size > maxBytes)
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
            var bytes = new byte[(int)size];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    private static byte[]? DecodeDibToPng(byte[] dib)
    {
        if (dib.Length < 40)
        {
            return null;
        }

        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(0));
        if (headerSize < 40 || headerSize > dib.Length)
        {
            return null;
        }

        var width = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4));
        var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8));
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16));
        if (width <= 0 || rawHeight == 0 || rawHeight == int.MinValue)
        {
            return null;
        }

        var topDown = rawHeight < 0;
        var height = topDown ? -rawHeight : rawHeight;
        if (height <= 0 || (long)width * height > MaxDibPixels)
        {
            return null;
        }

        if (bitCount != 24 && bitCount != 32)
        {
            return null;
        }

        if (compression != NativeMethods.BI_RGB && compression != NativeMethods.BI_BITFIELDS)
        {
            return null;
        }

        uint redMask = 0, greenMask = 0, blueMask = 0, alphaMask = 0;
        var dataOffset = (int)headerSize;
        if (compression == NativeMethods.BI_BITFIELDS)
        {
            if (headerSize == 40)
            {
                if (dib.Length < 52)
                {
                    return null;
                }

                redMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(40));
                greenMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(44));
                blueMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(48));
                dataOffset = 52;
            }
            else
            {
                if (headerSize < 56 || dib.Length < 56)
                {
                    return null;
                }

                redMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(40));
                greenMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(44));
                blueMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(48));
                alphaMask = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(52));
            }
        }

        var rowStride = ((long)width * bitCount + 31) / 32 * 4;
        if (dataOffset + rowStride * height > dib.Length)
        {
            return null;
        }

        var pixels = new byte[(long)width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var sourceY = topDown ? y : height - 1 - y;
            var sourceRow = (int)(dataOffset + sourceY * rowStride);
            var destRow = (long)y * width * 4;
            for (var x = 0; x < width; x++)
            {
                byte b, g, r, a;
                if (compression == NativeMethods.BI_RGB)
                {
                    var offset = sourceRow + x * (bitCount / 8);
                    b = dib[offset];
                    g = dib[offset + 1];
                    r = dib[offset + 2];
                    a = 255;
                }
                else
                {
                    var offset = sourceRow + x * (bitCount / 8);
                    uint value;
                    if (bitCount == 32)
                    {
                        value = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(offset));
                    }
                    else
                    {
                        value = (uint)(dib[offset] | (dib[offset + 1] << 8) | (dib[offset + 2] << 16));
                    }

                    r = ExtractMasked(value, redMask);
                    g = ExtractMasked(value, greenMask);
                    b = ExtractMasked(value, blueMask);
                    a = alphaMask == 0 ? (byte)255 : ExtractMasked(value, alphaMask);
                }

                var dest = destRow + x * 4;
                pixels[dest] = b;
                pixels[dest + 1] = g;
                pixels[dest + 2] = r;
                pixels[dest + 3] = a;
            }
        }

        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        var destPointer = bitmap.GetPixels();
        if (destPointer == IntPtr.Zero)
        {
            return null;
        }

        Marshal.Copy(pixels, 0, destPointer, pixels.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        if (encoded is null || encoded.Size == 0)
        {
            return null;
        }

        var png = encoded.ToArray();
        return ClipboardRules.IsValidImage(png) ? png : null;
    }

    private static byte ExtractMasked(uint value, uint mask)
    {
        if (mask == 0)
        {
            return 0;
        }

        var shift = BitOperations.TrailingZeroCount(mask);
        var bits = BitOperations.PopCount(mask);
        var raw = (ulong)((value & mask) >> shift);
        if (bits == 8)
        {
            return (byte)raw;
        }

        var max = (1UL << bits) - 1;
        return (byte)(raw * 255 / max);
    }

    private static byte[]? BuildOpaqueDib24(byte[] png)
    {
        using (var codec = SKCodec.Create(new MemoryStream(png, writable: false)))
        {
            if (codec is null ||
                codec.Info.Width <= 0 ||
                codec.Info.Height <= 0 ||
                (long)codec.Info.Width * codec.Info.Height > MaxDibPixels)
            {
                return null;
            }
        }

        using var decoded = SKBitmap.Decode(png);
        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
        {
            return null;
        }

        var width = decoded.Width;
        var height = decoded.Height;
        if ((long)width * height > MaxDibPixels)
        {
            return null;
        }

        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var image = SKImage.FromBitmap(decoded))
        {
            if (!image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
            {
                return null;
            }
        }

        var stride = ((width * 3 + 3) / 4) * 4;
        var pixelBytes = stride * height;
        var output = new byte[40 + pixelBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0), 40);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8), height);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(14), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16), NativeMethods.BI_RGB);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(20), (uint)pixelBytes);

        var source = new byte[bitmap.RowBytes * height];
        var pointer = bitmap.GetPixels();
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        Marshal.Copy(pointer, source, 0, source.Length);
        for (var y = 0; y < height; y++)
        {
            var sourceRow = (height - 1 - y) * bitmap.RowBytes;
            var destRow = 40 + y * stride;
            for (var x = 0; x < width; x++)
            {
                var s = sourceRow + x * 4;
                var d = destRow + x * 3;
                output[d] = source[s];
                output[d + 1] = source[s + 1];
                output[d + 2] = source[s + 2];
            }
        }

        return output;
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
