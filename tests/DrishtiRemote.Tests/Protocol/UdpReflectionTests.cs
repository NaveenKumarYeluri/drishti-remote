using System.Net;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Tests.Protocol;

public class UdpReflectionTests
{
    [Fact]
    public void Request_RoundTrips()
    {
        var nonce = Enumerable.Range(0, UdpReflection.NonceSize).Select(i => (byte)i).ToArray();
        var request = UdpReflection.BuildRequest(nonce);
        Assert.Equal(UdpReflection.RequestSize, request.Length);
        Assert.True(UdpReflection.TryParseRequest(request, out var parsed));
        Assert.Equal(nonce, parsed);
    }

    [Fact]
    public void Response_RoundTripsObservedEndpoint()
    {
        var nonce = new byte[UdpReflection.NonceSize];
        new Random(5).NextBytes(nonce);
        var response = UdpReflection.BuildResponse(nonce, IPAddress.Parse("203.0.113.9"), 51234);
        Assert.Equal(UdpReflection.ResponseSize, response.Length);
        Assert.True(UdpReflection.TryParseResponse(response, nonce, out var endpoint));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.9"), 51234), endpoint);
    }

    [Fact]
    public void Response_AcceptsIPv4MappedAddress()
    {
        var nonce = new byte[UdpReflection.NonceSize];
        var response = UdpReflection.BuildResponse(nonce, IPAddress.Parse("::ffff:192.0.2.10"), 4000);
        Assert.True(UdpReflection.TryParseResponse(response, nonce, out var endpoint));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.10"), 4000), endpoint);
    }

    [Fact]
    public void MalformedOrWrongNonce_IsRejected()
    {
        var nonce = new byte[UdpReflection.NonceSize];
        var request = UdpReflection.BuildRequest(nonce);
        Assert.False(UdpReflection.TryParseRequest(request[..^1], out _));
        Assert.False(UdpReflection.TryParseRequest(new byte[UdpReflection.RequestSize], out _));

        var response = UdpReflection.BuildResponse(nonce, IPAddress.Loopback, 1234);
        var wrongNonce = new byte[UdpReflection.NonceSize];
        wrongNonce[0] = 1;
        Assert.False(UdpReflection.TryParseResponse(response, wrongNonce, out _));
        Assert.False(UdpReflection.TryParseResponse(response[..^1], nonce, out _));
    }

    [Fact]
    public void BuildMethods_ValidateInputs()
    {
        Assert.Throws<ArgumentException>(() => UdpReflection.BuildRequest(new byte[15]));
        Assert.Throws<ArgumentException>(() => UdpReflection.BuildResponse(new byte[15], IPAddress.Loopback, 1000));
        Assert.Throws<ArgumentOutOfRangeException>(() => UdpReflection.BuildResponse(new byte[16], IPAddress.Loopback, 0));
        Assert.Throws<ArgumentException>(() => UdpReflection.BuildResponse(new byte[16], IPAddress.IPv6Loopback, 1000));
    }
}
