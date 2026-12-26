namespace DrishtiRemote.Core.Protocol;

/// <summary>Wire format and limits for host-to-controller audio streaming (PCM 48 kHz, 16-bit stereo).</summary>
public static class AudioRules
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int BitsPerSample = 16;
    public const int FrameBytes = Channels * (BitsPerSample / 8);
    public const int BytesPerSecond = SampleRate * FrameBytes;
    public const int ChunkMilliseconds = 20;
    public const int ChunkBytes = BytesPerSecond * ChunkMilliseconds / 1000;
    public const int MaxChunkBytes = 16 * 1024;
    public const int MinVolume = 0;
    public const int MaxVolume = 100;
    public const int DefaultVolume = 80;

    public static bool IsValidChunk(ReadOnlySpan<byte> pcm) =>
        pcm.Length > 0 && pcm.Length <= MaxChunkBytes && pcm.Length % FrameBytes == 0;
}
