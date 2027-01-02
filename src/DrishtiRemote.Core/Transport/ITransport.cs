namespace DrishtiRemote.Core.Transport;

public enum TransportKind
{
    DirectTcp,
    Relay,
    DirectUdp,
}

public abstract record TransportFrame
{
    public sealed record Text(string Value) : TransportFrame;
    public sealed record Binary(byte[] Data) : TransportFrame;
}

public interface ITransport : IAsyncDisposable
{
    TransportKind Kind { get; }

    /// <summary>Sends a UTF-8 text frame (used by the pre-session handshake).</summary>
    Task SendTextAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Sends a binary frame (used for encrypted session packets after the handshake).</summary>
    Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    /// <summary>Waits for the next frame. Returns null when the peer closes the transport.</summary>
    Task<TransportFrame?> ReceiveAsync(CancellationToken cancellationToken = default);

    /// <summary>Closes the transport. Safe to call multiple times.</summary>
    Task CloseAsync();
}

/// <summary>UDP-backed transport whose packet token can be rotated to an SRP-derived token after authentication.</summary>
public interface IRekeyableUdpTransport
{
    void RekeySessionToken(byte[] srpSessionKey);
}
