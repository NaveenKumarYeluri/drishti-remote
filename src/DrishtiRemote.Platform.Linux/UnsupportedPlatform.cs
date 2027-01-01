using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Platform.Linux;

/// <summary>Fallback capture used when no graphical Linux session is detected.</summary>
public sealed class UnsupportedScreenCapture(string reason) : IScreenCapture
{
    public string LastError { get; } = reason;

    public IReadOnlyList<DisplayInfo> GetDisplays() => [];

    public CapturedScreen? Capture(DisplayInfo display, int jpegQuality, double scale, bool includeCursor = true) => null;

    public void Dispose()
    {
    }
}

public sealed class UnsupportedInputSink : IInputSink
{
    public void MouseMove(double nx, double ny, DisplayInfo display)
    {
    }

    public void MouseButton(string button, bool down, double nx, double ny, DisplayInfo display)
    {
    }

    public void MouseWheel(int delta)
    {
    }

    public void Key(int virtualKey, bool down, bool extended = false)
    {
    }

    public void Text(string text)
    {
    }
}

/// <summary>
/// Linux host audio capture placeholder. Host audio sharing is opt-in; when it is enabled on
/// Linux without a configured capture backend, the session continues without audio.
/// </summary>
public sealed class UnsupportedAudioCapture : IAudioCapture
{
    public string? LastError => "System audio capture is not implemented on Linux yet.";

    public bool TryStart(Action<byte[]> onPcmChunk) => false;

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>Linux controller audio playback placeholder (the viewer shows its unavailable notice once).</summary>
public sealed class UnsupportedAudioPlayback : IAudioPlayback
{
    public bool IsRunning => false;

    public int Volume { get; set; } = AudioRules.DefaultVolume;

    public bool Start() => false;

    public void AddPcm(byte[] pcm, int offset, int count)
    {
    }

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}
