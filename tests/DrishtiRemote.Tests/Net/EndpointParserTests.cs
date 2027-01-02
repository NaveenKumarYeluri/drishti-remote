using DrishtiRemote.Core.Net;

namespace DrishtiRemote.Tests.Net;

public class EndpointParserTests
{
    [Theory]
    [InlineData("192.168.1.20", "192.168.1.20", 47821)]
    [InlineData("192.168.1.20:5000", "192.168.1.20", 5000)]
    [InlineData("  office-pc.local  ", "office-pc.local", 47821)]
    [InlineData("tcp://10.0.0.5:47822", "10.0.0.5", 47822)]
    [InlineData("drishti://host.example:1234", "host.example", 1234)]
    [InlineData("drishti-direct://host", "host", 47821)]
    [InlineData("[::1]:6000", "::1", 6000)]
    [InlineData("[fe80::1]", "fe80::1", 47821)]
    [InlineData("fe80::1", "fe80::1", 47821)]
    [InlineData("host:", "", -1)]
    [InlineData("", "", -1)]
    [InlineData("   ", "", -1)]
    [InlineData("has space:1234", "", -1)]
    [InlineData("host:99999", "", -1)]
    [InlineData("host:0", "", -1)]
    [InlineData("host:abc", "", -1)]
    [InlineData("http://host:1234", "", -1)]
    [InlineData("[::1", "", -1)]
    [InlineData("[]", "", -1)]
    public void TryParseDirectAddress_ParsesAndRejects(string input, string expectedHost, int expectedPort)
    {
        var ok = EndpointParser.TryParseDirectAddress(input, 47821, out var host, out var port);

        Assert.Equal(expectedPort >= 0, ok);
        if (ok)
        {
            Assert.Equal(expectedHost, host);
            Assert.Equal(expectedPort, port);
        }
    }

    [Fact]
    public void FormatDirectEndpoints_FiltersAndOrdersPrivateLanFirst()
    {
        var result = EndpointParser.FormatDirectEndpoints(
            ["8.8.8.8", "192.168.1.20", "127.0.0.1", "169.254.10.20", "::1", "not-an-ip", "10.20.30.40", "192.168.1.20", " 172.20.0.5  ", "fe80::1", "fd00::1234", "2001:db8::5", "::ffff:192.168.1.50"],
            47821);

        Assert.Equal(
            ["192.168.1.20:47821", "10.20.30.40:47821", "172.20.0.5:47821", "192.168.1.50:47821", "8.8.8.8:47821", "[fd00::1234]:47821", "[2001:db8::5]:47821"],
            result);
    }

    [Fact]
    public void FormatDirectEndpoints_BracketsIpv6AndSkipsLinkLocal()
    {
        var result = EndpointParser.FormatDirectEndpoints(["fe80::1", "2001:db8::1", "2001:db8::1", "::1"], 47800);

        Assert.Equal(["[2001:db8::1]:47800"], result);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65536)]
    public void FormatDirectEndpoints_RejectsInvalidPort(int port)
    {
        Assert.Empty(EndpointParser.FormatDirectEndpoints(["192.168.1.20"], port));
    }

    [Fact]
    public void FormatDirectEndpoints_HandlesNullAddresses()
    {
        Assert.Empty(EndpointParser.FormatDirectEndpoints(null, 47821));
    }

    [Fact]
    public void GetLocalIPv4Addresses_HasNoLoopbackOrLinkLocalEntries()
    {
        var addresses = EndpointParser.GetLocalIPv4Addresses();

        Assert.DoesNotContain(addresses, a => a.StartsWith("127.", StringComparison.Ordinal));
        Assert.DoesNotContain(addresses, a => a.StartsWith("169.254.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ws://127.0.0.1:47800", "ws://127.0.0.1:47800/")]
    [InlineData("wss://relay.example.com/", "wss://relay.example.com/")]
    [InlineData("http://relay.example.com:8080", "ws://relay.example.com:8080/")]
    [InlineData("https://relay.example.com", "wss://relay.example.com/")]
    [InlineData("relay.example.com:47800", "wss://relay.example.com:47800/")]
    [InlineData("relay.example.com", "wss://relay.example.com/")]
    [InlineData("192.168.1.5:47800", "ws://192.168.1.5:47800/")]
    [InlineData("127.0.0.1:47800", "ws://127.0.0.1:47800/")]
    [InlineData("localhost:47800", "ws://localhost:47800/")]
    [InlineData("relay.local:47800", "ws://relay.local:47800/")]
    [InlineData("[::1]:47800", "ws://[::1]:47800/")]
    [InlineData("wss://relay.example.com/base/", "wss://relay.example.com/base")]
    [InlineData("wss://relay.example.com/old?x=1#frag", "wss://relay.example.com/old")]
    public void TryNormalizeRelayUrl_NormalizesSchemeAndPath(string input, string expected)
    {
        Assert.True(EndpointParser.TryNormalizeRelayUrl(input, out var url), $"Expected '{input}' to parse.");
        Assert.Equal(expected, url!.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://relay.example.com")]
    [InlineData("ws://")]
    [InlineData("::::")]
    public void TryNormalizeRelayUrl_RejectsInvalidInput(string? input)
    {
        Assert.False(EndpointParser.TryNormalizeRelayUrl(input, out var url));
        Assert.Null(url);
    }
}
