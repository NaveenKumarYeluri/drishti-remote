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

/// <summary>
/// Optional screen-capture capability: reports when a Windows secure desktop (for example a UAC
/// prompt on the Winlogon desktop) is active. The host pauses capture and sends a one-time notice
/// instead of streaming a stale or black frame. Secure-desktop capture/input itself is not
/// available to a normal user-session process.
/// </summary>
public interface ISecureDesktopState
{
    bool IsSecureDesktopActive { get; }
}

/// <summary>Administrator elevation state and restart support for the desktop app.</summary>
public interface IElevationService
{
    bool IsElevated { get; }

    /// <summary>Starts an elevated copy waiting for this process to exit. Returns false with a user-facing error on failure.</summary>
    bool StartElevated(out string? error);
}

/// <summary>Used by tests and platforms without an administrator-elevation flow.</summary>
public sealed class UnavailableElevationService : IElevationService
{
    public static readonly UnavailableElevationService Instance = new();

    private UnavailableElevationService()
    {
    }

    public bool IsElevated => false;

    public bool StartElevated(out string? error)
    {
        error = "Administrator restart is unavailable on this platform.";
        return false;
    }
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

/// <summary>Clipboard abstraction: plain text, PNG images, and copied file paths.</summary>
public interface IClipboardAccess
{
    /// <summary>
    /// Optional monotonically/change-sensitive token (for example Win32 clipboard sequence number).
    /// When non-null and unchanged since the previous poll, callers may skip reading expensive payloads.
    /// </summary>
    long? ChangeToken => null;

    string? GetText();

    bool SetText(string text);

    /// <summary>Returns the clipboard image as PNG bytes, or null when there is no image.</summary>
    byte[]? GetImagePng() => null;

    /// <summary>Places a PNG image on the clipboard (replacing other clipboard contents).</summary>
    bool SetImagePng(byte[] png) => false;

    /// <summary>Returns existing regular files currently copied to the clipboard.</summary>
    IReadOnlyList<string> GetFiles() => [];

    /// <summary>Places file paths on the clipboard as a file-drop list (replacing other clipboard contents).</summary>
    bool SetFiles(IReadOnlyList<string> paths) => false;
}

/// <summary>
/// Host system-audio capture abstraction. Delivers 48 kHz, 16-bit stereo little-endian PCM
/// chunks (typically <see cref="DrishtiRemote.Core.Protocol.AudioRules.ChunkBytes"/> bytes each).
/// </summary>
public interface IAudioCapture : IDisposable
{
    string? LastError { get; }

    /// <summary>Starts capturing system audio and invoking <paramref name="onPcmChunk"/> with PCM chunks.</summary>
    bool TryStart(Action<byte[]> onPcmChunk);

    void Stop();
}

/// <summary>Controller audio playback abstraction for 48 kHz, 16-bit stereo little-endian PCM.</summary>
public interface IAudioPlayback : IDisposable
{
    bool IsRunning { get; }

    /// <summary>Playback volume from 0 (muted) to 100.</summary>
    int Volume { get; set; }

    bool Start();

    void AddPcm(byte[] pcm, int offset, int count);

    void Stop();
}
