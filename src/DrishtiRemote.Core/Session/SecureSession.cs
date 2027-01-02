using System.Buffers;
using System.Security.Cryptography;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Core.Session;

/// <summary>
/// An authenticated, end-to-end encrypted remote session. Wraps a transport plus the
/// AES-GCM channel and exposes typed send/receive helpers. All sends are serialized so
/// the channel's nonce counter order always matches the transport's frame order.
/// </summary>
public sealed class SecureSession : IAsyncDisposable
{
    private readonly ITransport _transport;
    private readonly SecureChannel _channel;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _closed;
    private int _disposed;

    internal SecureSession(ITransport transport, SecureChannel channel)
    {
        _transport = transport;
        _channel = channel;
    }

    public TransportKind TransportKind => _transport.Kind;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public async Task SendControlAsync(ControlMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var plaintext = SessionPacketCodec.Encode(message);
        await SendPlaintextAsync(plaintext, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendVideoFrameAsync(VideoFramePacket frame, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var length = 1 + frame.EncodedLength;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            rented[0] = (byte)PacketKind.VideoFrame;
            frame.WriteTo(rented.AsSpan(1, length - 1));
            await SendPlaintextAsync(rented.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public async Task SendClipboardAsync(string text, CancellationToken cancellationToken = default)
    {
        var plaintext = SessionPacketCodec.EncodeClipboard(text);
        await SendPlaintextAsync(plaintext, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendClipboardImageAsync(byte[] png, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (!ClipboardRules.IsValidImage(png))
        {
            throw new ArgumentException("Clipboard image must be a PNG within the size limit.", nameof(png));
        }

        var length = 1 + png.Length;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            rented[0] = (byte)PacketKind.ClipboardImage;
            png.CopyTo(rented.AsSpan(1));
            await SendPlaintextAsync(rented.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public async Task SendFileChunkAsync(FileChunkPacket chunk, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        var length = 1 + chunk.EncodedLength;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            rented[0] = (byte)PacketKind.FileChunk;
            chunk.WriteTo(rented.AsSpan(1, length - 1));
            await SendPlaintextAsync(rented.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Sends one host-to-controller audio chunk (48 kHz, 16-bit stereo PCM).</summary>
    public async Task SendAudioAsync(byte[] pcm, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        if (!AudioRules.IsValidChunk(pcm))
        {
            throw new ArgumentException("Audio chunk is empty, oversized, or not aligned to 16-bit stereo frames.", nameof(pcm));
        }

        var length = 1 + pcm.Length;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            rented[0] = (byte)PacketKind.Audio;
            pcm.CopyTo(rented.AsSpan(1));
            await SendPlaintextAsync(rented.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Sends one negotiated host-to-controller IMA ADPCM audio block.</summary>
    public async Task SendAudioAdpcmAsync(byte[] adpcm, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adpcm);
        if (!AudioAdpcmCodec.IsValidEncodedChunk(adpcm))
        {
            throw new ArgumentException("Audio ADPCM chunk is not a valid compressed block.", nameof(adpcm));
        }

        var length = 1 + adpcm.Length;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            rented[0] = (byte)PacketKind.AudioAdpcm;
            adpcm.CopyTo(rented.AsSpan(1));
            await SendPlaintextAsync(rented.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private Task SendPlaintextAsync(byte[] plaintext, CancellationToken cancellationToken) =>
        SendPlaintextAsync(plaintext.AsMemory(), cancellationToken);

    private async Task SendPlaintextAsync(ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            throw new ObjectDisposedException(nameof(SecureSession));
        }

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                throw new ObjectDisposedException(nameof(SecureSession));
            }

            var sealedFrame = _channel.Seal(plaintext.Span);
            await _transport.SendBinaryAsync(sealedFrame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Reads and authenticates the next session packet. Returns null when the peer closed
    /// the transport. Unknown/forward-compatible packet kinds are skipped.
    /// Throws <see cref="CryptographicException"/> if a frame fails authentication.
    /// </summary>
    public async Task<SessionPacket?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var frame = await _transport.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            switch (frame)
            {
                case null:
                    return null;
                case TransportFrame.Text:
                    // No plaintext is accepted after the handshake completed.
                    continue;
                case TransportFrame.Binary binary:
                    var plaintext = _channel.Open(binary.Data);
                    var packet = SessionPacketCodec.Decode(plaintext);
                    if (packet is not null)
                    {
                        return packet;
                    }

                    // Unknown packet kind: ignore for forward compatibility.
                    continue;
            }
        }
    }

    /// <summary>Best-effort graceful close: sends an encrypted disconnect notice, then closes the transport.</summary>
    public async Task CloseAsync(string reason = "disconnect", CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(1.5));
            var plaintext = SessionPacketCodec.Encode(new ControlMessage { Type = ControlTypes.Disconnect, Reason = reason });
            await _sendLock.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                var sealedFrame = _channel.Seal(plaintext);
                await _transport.SendBinaryAsync(sealedFrame, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch
        {
            // Best effort only; the transport is closed below regardless.
        }

        try
        {
            await _transport.CloseAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }
    }

    /// <summary>Immediately closes the transport and marks the session closed. Safe to call from any thread.</summary>
    public void Abort()
    {
        Interlocked.Exchange(ref _closed, 1);
        _ = _transport.CloseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Abort();
        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }

        _channel.Dispose();
    }
}
