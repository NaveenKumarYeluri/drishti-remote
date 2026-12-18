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

    [Theory]
    [InlineData("ws://127.0.0.1:47800", "ws://127.0.0.1:47800/")]
    [InlineData("wss://relay.example.com/", "wss://relay.example.com/")]
    [InlineData("http://relay.example.com:8080", "ws://relay.example.com:8080/")]
    [InlineData("https://relay.example.com", "wss://relay.example.com/")]
    [InlineData("relay.example.com:47800", "ws://relay.example.com:47800/")]
    [InlineData("relay.example.com", "ws://relay.example.com/")]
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
