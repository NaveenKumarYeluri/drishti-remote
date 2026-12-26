using System.Buffers.Binary;
using System.Net;

namespace DrishtiRemote.Core.Protocol;

/// <summary>
/// Tiny STUN-like UDP reflection protocol used for NAT endpoint discovery during P2P hole punching.
/// Clients send a 16-byte nonce from the UDP socket they intend to use; the relay server replies
/// with the public IPv4 address and port it observed, echoing the nonce.
/// </summary>
public static class UdpReflection
{
    public const int NonceSize = 16;
    public const int RequestSize = 4 + NonceSize;
    public const int ResponseSize = 4 + NonceSize + 4 + 2;

    private static ReadOnlySpan<byte> RequestMagic => "DRR1"u8;
    private static ReadOnlySpan<byte> ResponseMagic => "DRA1"u8;

    public static byte[] BuildRequest(ReadOnlySpan<byte> nonce)
    {
        if (nonce.Length != NonceSize)
        {
            throw new ArgumentException("Reflection nonce must be 16 bytes.", nameof(nonce));
        }

        var packet = new byte[RequestSize];
        RequestMagic.CopyTo(packet);
        nonce.CopyTo(packet.AsSpan(4));
        return packet;
    }

    public static bool TryParseRequest(ReadOnlySpan<byte> data, out byte[] nonce)
    {
        nonce = [];
        if (data.Length != RequestSize || !data[..4].SequenceEqual(RequestMagic))
        {
            return false;
        }

        nonce = data.Slice(4, NonceSize).ToArray();
        return true;
    }

    public static byte[] BuildResponse(ReadOnlySpan<byte> nonce, IPAddress address, int port)
    {
        if (nonce.Length != NonceSize)
        {
            throw new ArgumentException("Reflection nonce must be 16 bytes.", nameof(nonce));
        }

        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        var ipv4 = NormalizeIPv4(address);
        var packet = new byte[ResponseSize];
        ResponseMagic.CopyTo(packet);
        nonce.CopyTo(packet.AsSpan(4));
        ipv4.GetAddressBytes().CopyTo(packet.AsSpan(20));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), (ushort)port);
        return packet;
    }

    public static bool TryParseResponse(ReadOnlySpan<byte> data, ReadOnlySpan<byte> expectedNonce, out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (data.Length != ResponseSize ||
            !data[..4].SequenceEqual(ResponseMagic) ||
            expectedNonce.Length != NonceSize ||
            !data.Slice(4, NonceSize).SequenceEqual(expectedNonce))
        {
            return false;
        }

        var address = new IPAddress(data.Slice(20, 4));
        var port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(24, 2));
        if (port == 0)
        {
            return false;
        }

        endpoint = new IPEndPoint(address, port);
        return true;
    }

    internal static IPAddress NormalizeIPv4(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            throw new ArgumentException("UDP reflection supports IPv4 endpoints only.", nameof(address));
        }

        return address;
    }
}
