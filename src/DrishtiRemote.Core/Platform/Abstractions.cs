using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Core.Platform;

/// <summary>One encoded screen frame produced by a platform screen capturer.</summary>
public sealed record CapturedScreen
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required byte[] Jpeg { get; init; }

    /// <summary>Fast content hash (cursor included). Equal hashes mean the host can skip sending an unchanged frame.</summary>
    public required long FrameHash { get; init; }
}

/// <summary>Platform screen capture abstraction. Windows uses GDI + SkiaSharp; Linux/Android implementations can be added later.</summary>
public interface IScreenCapture : IDisposable
{
    IReadOnlyList<DisplayInfo> GetDisplays();

    /// <summary>Captures one display as JPEG. <paramref name="scale"/> is in (0, 1]; quality is 1..100.</summary>
    CapturedScreen? Capture(DisplayInfo display, int jpegQuality, double scale, bool includeCursor = true);
}

/// <summary>Platform input injection abstraction. Normalized coordinates are 0..1 within the given display.</summary>
public interface IInputSink
{
    void MouseMove(double nx, double ny, DisplayInfo display);

    void MouseButton(string button, bool down, double nx, double ny, DisplayInfo display);

    void MouseWheel(int delta);

    void Key(int virtualKey, bool down, bool extended = false);

    void Text(string text);
}

/// <summary>Plain-text clipboard abstraction.</summary>
public interface IClipboardAccess
{
    string? GetText();

    bool SetText(string text);
}
