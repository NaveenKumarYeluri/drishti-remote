using System.Net;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Transport;

public class ProxyRulesTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("127.0.0.1:8080", "http://127.0.0.1:8080")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080")]
    [InlineData(" https://proxy.example.com:8443/ ", "https://proxy.example.com:8443")]
    [InlineData("http://[::1]:3128", "http://[::1]:3128")]
    public void TryNormalizeProxyUrl_AcceptsValidValues(string? input, string? expected)
    {
        Assert.True(ProxyRules.TryNormalizeProxyUrl(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("socks5://127.0.0.1:1080")]
    [InlineData("ftp://proxy.example.com")]
    [InlineData("http://user:pass@proxy.example.com:8080")]
    [InlineData("http://proxy.example.com:8080/path")]
    [InlineData("http://proxy.example.com:8080?x=1")]
    [InlineData("http://proxy.example.com:8080#frag")]
    [InlineData("http://proxy.example.com:70000")]
    [InlineData("http://")]
    [InlineData("http://proxy.example.com\u0000bad")]
    public void TryNormalizeProxyUrl_RejectsUnsupportedOrMalformedValues(string input)
    {
        Assert.False(ProxyRules.TryNormalizeProxyUrl(input, out var normalized));
        Assert.Null(normalized);
    }

    [Fact]
    public void TryNormalizeProxyUrl_RejectsOverlongValue()
    {
        var input = "http://" + new string('a', ProxyRules.MaxProxyUrlLength) + ".com";
        Assert.False(ProxyRules.TryNormalizeProxyUrl(input, out _));
    }

    [Fact]
    public void CreateWebProxy_ReturnsProxyOnlyForValidNonEmptyValue()
    {
        Assert.Null(ProxyRules.CreateWebProxy(null));
        Assert.Null(ProxyRules.CreateWebProxy(""));
        Assert.Null(ProxyRules.CreateWebProxy("not a proxy"));

        var proxy = ProxyRules.CreateWebProxy("http://127.0.0.1:8080");
        Assert.NotNull(proxy);
        Assert.Equal(new Uri("http://127.0.0.1:8080/"), proxy!.GetProxy(new Uri("ws://relay.example.com/ws/host")));
        Assert.IsType<WebProxy>(proxy);
    }

    [Fact]
    public void RelayClient_RejectsInvalidProxyUrl()
    {
        Assert.Throws<ArgumentException>(() => new RelayClient(
            new Uri("ws://127.0.0.1:47800"),
            RelayClientRole.Controller,
            proxyUrl: "ftp://bad"));
    }
}
