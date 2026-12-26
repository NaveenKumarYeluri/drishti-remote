using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using NAudio.Wave;

namespace DrishtiRemote.Platform.Windows;

/// <summary>
/// Captures the Windows default playback device (system audio loopback) through NAudio/WASAPI
/// and converts it to 48 kHz, 16-bit stereo PCM chunks for streaming.
/// </summary>
public sealed class WindowsAudioCapture : IAudioCapture
{
    private readonly object _gate = new();
    private WasapiLoopbackCapture? _capture;
    private AudioPcmConverter? _converter;
    private Action<byte[]>? _onChunk;
    private byte[] _pending = [];
    private int _pendingCount;

    public string? LastError { get; private set; }

    public bool TryStart(Action<byte[]> onPcmChunk)
    {
        ArgumentNullException.ThrowIfNull(onPcmChunk);
        lock (_gate)
        {
            if (_capture is not null)
            {
                return true;
            }

            WasapiLoopbackCapture? capture = null;
            try
            {
                capture = new WasapiLoopbackCapture();
                var format = capture.WaveFormat;
                var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                              (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32);
                _converter = new AudioPcmConverter(new AudioInputFormat(
                    format.SampleRate,
                    format.Channels,
                    format.BitsPerSample,
                    isFloat));
                _onChunk = onPcmChunk;
                _pending = new byte[AudioRules.ChunkBytes * 2];
                _pendingCount = 0;
                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;
                _capture = capture;
                capture.StartRecording();
                LastError = null;
                return true;
            }
            catch
            {
                LastError = "System audio capture could not start.";
                if (ReferenceEquals(_capture, capture))
                {
                    DisposeLocked();
                }
                else
                {
                    try
                    {
                        capture?.Dispose();
                    }
                    catch
                    {
                        // ignored
                    }
                }

                _capture = null;
                return false;
            }
        }
    }

    public void Stop()
    {
        WasapiLoopbackCapture? capture;
        lock (_gate)
        {
            capture = _capture;
            if (capture is null)
            {
                return;
            }

            // Detach before stopping: NAudio joins its capture thread (which raises DataAvailable
            // under _gate), so StopRecording must not run while holding the lock.
            _capture = null;
            _converter = null;
            _onChunk = null;
            _pendingCount = 0;
        }

        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        try
        {
            capture.StopRecording();
        }
        catch
        {
            // ignored
        }

        try
        {
            capture.Dispose();
        }
        catch
        {
            // ignored
        }
    }

    public void Dispose() => Stop();

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        List<byte[]>? chunks = null;
        Action<byte[]>? callback;
        lock (_gate)
        {
            if (_capture is null || _converter is null || _onChunk is null || e.BytesRecorded <= 0)
            {
                return;
            }

            var converted = _converter.Convert(e.Buffer.AsSpan(0, e.BytesRecorded));
            if (converted.Length == 0)
            {
                return;
            }

            callback = _onChunk;
            var offset = 0;
            while (offset < converted.Length)
            {
                var copy = Math.Min(AudioRules.ChunkBytes - _pendingCount, converted.Length - offset);
                Buffer.BlockCopy(converted, offset, _pending, _pendingCount, copy);
                _pendingCount += copy;
                offset += copy;
                if (_pendingCount == AudioRules.ChunkBytes)
                {
                    var chunk = new byte[AudioRules.ChunkBytes];
                    Buffer.BlockCopy(_pending, 0, chunk, 0, AudioRules.ChunkBytes);
                    _pendingCount = 0;
                    (chunks ??= []).Add(chunk);
                }
            }
        }

        if (chunks is null)
        {
            return;
        }

        foreach (var chunk in chunks)
        {
            try
            {
                callback(chunk);
            }
            catch
            {
                // Listener failures must not break capture.
            }
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            LastError = "System audio capture stopped unexpectedly.";
        }
    }

    private void DisposeLocked()
    {
        var capture = _capture;
        _capture = null;
        _converter = null;
        _onChunk = null;
        _pendingCount = 0;
        if (capture is null)
        {
            return;
        }

        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        try
        {
            capture.Dispose();
        }
        catch
        {
            // ignored
        }
    }
}

/// <summary>Plays streamed 48 kHz, 16-bit stereo PCM through the Windows default audio output.</summary>
public sealed class WindowsAudioPlayback : IAudioPlayback
{
    private readonly object _gate = new();
    private WaveOutEvent? _output;
    private BufferedWaveProvider? _buffer;
    private int _volume = AudioRules.DefaultVolume;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _output?.PlaybackState == PlaybackState.Playing;
            }
        }
    }

    public int Volume
    {
        get => Volatile.Read(ref _volume);
        set
        {
            var clamped = Math.Clamp(value, AudioRules.MinVolume, AudioRules.MaxVolume);
            Volatile.Write(ref _volume, clamped);
            lock (_gate)
            {
                if (_output is not null)
                {
                    try
                    {
                        _output.Volume = clamped / 100f;
                    }
                    catch
                    {
                        // ignored
                    }
                }
            }
        }
    }

    public bool Start()
    {
        lock (_gate)
        {
            if (_output is not null)
            {
                return true;
            }

            WaveOutEvent? output = null;
            try
            {
                var buffer = new BufferedWaveProvider(new WaveFormat(AudioRules.SampleRate, AudioRules.BitsPerSample, AudioRules.Channels))
                {
                    BufferDuration = TimeSpan.FromMilliseconds(500),
                    DiscardOnBufferOverflow = true,
                };
                output = new WaveOutEvent { DesiredLatency = 100, NumberOfBuffers = 2 };
                output.Init(buffer);
                output.Volume = Volatile.Read(ref _volume) / 100f;
                output.Play();
                _buffer = buffer;
                _output = output;
                return true;
            }
            catch
            {
                try
                {
                    output?.Dispose();
                }
                catch
                {
                    // ignored
                }

                _output = null;
                _buffer = null;
                return false;
            }
        }
    }

    public void AddPcm(byte[] pcm, int offset, int count)
    {
        lock (_gate)
        {
            if (_buffer is null || count <= 0 || offset < 0 || offset + count > pcm.Length)
            {
                return;
            }

            try
            {
                _buffer.AddSamples(pcm, offset, count);
            }
            catch
            {
                // Playback failures are best effort.
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            var output = _output;
            _output = null;
            _buffer = null;
            if (output is null)
            {
                return;
            }

            try
            {
                output.Stop();
            }
            catch
            {
                // ignored
            }

            try
            {
                output.Dispose();
            }
            catch
            {
                // ignored
            }
        }
    }

    public void Dispose() => Stop();
}
