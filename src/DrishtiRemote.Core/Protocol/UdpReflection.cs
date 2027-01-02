using System.Buffers.Binary;
using System.Net;

namespace DrishtiRemote.Core.Protocol;

/// <summary>
/// Tiny STUN-like UDP reflection protocol used for NAT endpoint discovery during P2P hole punching.
/// Clients send a 16-byte nonce from the UDP socket they intend to use; the relay server replies
/// with the public IP address and port it observed, echoing the nonce. IPv4 endpoints use the
/// original 26-byte <c>DRA1</c> response; IPv6 endpoints use a 38-byte <c>DRA6</c> response.
/// </summary>
public static class UdpReflection
{
    public const int NonceSize = 16;
    public const int RequestSize = 4 + NonceSize;
    public const int ResponseSize = 4 + NonceSize + 4 + 2;
    public const int IPv6ResponseSize = 4 + NonceSize + 16 + 2;

    private static ReadOnlySpan<byte> RequestMagic => "DRR1"u8;
    private static ReadOnlySpan<byte> ResponseMagic => "DRA1"u8;
    private static ReadOnlySpan<byte> IPv6ResponseMagic => "DRA6"u8;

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

        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var ipv4Bytes = address.GetAddressBytes();
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) || ipv4Bytes[0] is >= 224 and <= 239)
            {
                throw new ArgumentException("UDP reflection cannot report an unspecified, broadcast, or multicast IPv4 endpoint.", nameof(address));
            }

            var packet = new byte[ResponseSize];
            ResponseMagic.CopyTo(packet);
            nonce.CopyTo(packet.AsSpan(4));
            ipv4Bytes.CopyTo(packet.AsSpan(20));
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), (ushort)port);
            return packet;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.IsIPv6Multicast)
            {
                throw new ArgumentException("UDP reflection cannot report an unspecified or multicast IPv6 endpoint.", nameof(address));
            }

            var packet = new byte[IPv6ResponseSize];
            IPv6ResponseMagic.CopyTo(packet);
            nonce.CopyTo(packet.AsSpan(4));
            address.GetAddressBytes().CopyTo(packet.AsSpan(20));
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(36), (ushort)port);
            return packet;
        }

        throw new ArgumentException("UDP reflection supports IPv4 and IPv6 endpoints only.", nameof(address));
    }

    public static bool TryParseResponse(ReadOnlySpan<byte> data, ReadOnlySpan<byte> expectedNonce, out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (expectedNonce.Length != NonceSize || data.Length < 4 + NonceSize)
        {
            return false;
        }

        int portOffset;
        IPAddress address;
        if (data.Length == ResponseSize && data[..4].SequenceEqual(ResponseMagic))
        {
            address = new IPAddress(data.Slice(20, 4));
            portOffset = 24;
        }
        else if (data.Length == IPv6ResponseSize && data[..4].SequenceEqual(IPv6ResponseMagic))
        {
            address = new IPAddress(data.Slice(20, 16));
            portOffset = 36;
        }
        else
        {
            return false;
        }

        if (!data.Slice(4, NonceSize).SequenceEqual(expectedNonce))
        {
            return false;
        }

        var port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(portOffset, 2));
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
            throw new ArgumentException("Endpoint is not IPv4.", nameof(address));
        }

        return address;
    }
}
