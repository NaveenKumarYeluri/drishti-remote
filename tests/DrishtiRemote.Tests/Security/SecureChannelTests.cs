using System.Security.Cryptography;
using System.Text;
using DrishtiRemote.Core.Security;

namespace DrishtiRemote.Tests.Security;

public class SecureChannelTests
{
    private static (SecureChannel Controller, SecureChannel Host) CreatePair()
    {
        var c2h = RandomNumberGenerator.GetBytes(32);
        var h2c = RandomNumberGenerator.GetBytes(32);
        return SecureChannel.CreatePair(c2h, h2c);
    }

    [Fact]
    public void BothDirections_RoundTripPayload()
    {
        var (controller, host) = CreatePair();
        using var _c = controller;
        using var _h = host;

        var fromController = Encoding.UTF8.GetBytes("hello from controller");
        var fromHost = Encoding.UTF8.GetBytes("hello from host");

        var sealedFromController = controller.Seal(fromController);
        Assert.Equal(fromController, host.Open(sealedFromController));

        var sealedFromHost = host.Seal(fromHost);
        Assert.Equal(fromHost, controller.Open(sealedFromHost));
    }

    [Fact]
    public void Counters_IncrementPerDirection()
    {
        var (controller, host) = CreatePair();
        using var _c = controller;
        using var _h = host;

        var first = controller.Seal("a"u8);
        var second = controller.Seal("b"u8);
        Assert.Equal(2, controller.SendCounter);
        Assert.Equal(0, controller.ReceiveCounter);

        Assert.Equal("a"u8.ToArray(), host.Open(first));
        Assert.Equal("b"u8.ToArray(), host.Open(second));
        Assert.Equal(2, host.ReceiveCounter);
    }

    [Fact]
    public void EmptyPayload_RoundTrips()
    {
        var (controller, host) = CreatePair();
        using var _c = controller;
        using var _h = host;

        var sealedFrame = controller.Seal(ReadOnlySpan<byte>.Empty);
        Assert.Equal(SecureChannel.TagSize, sealedFrame.Length);
        Assert.Empty(host.Open(sealedFrame));
    }

    [Fact]
    public void Ciphertext_IsNotPlaintext_AndSizedWithTag()
    {
        var (controller, host) = CreatePair();
        using var _c = controller;
        using var _h = host;

        var plaintext = Encoding.UTF8.GetBytes("top secret remote screen data");
        var sealedFrame = controller.Seal(plaintext);

        Assert.Equal(controller.SealedLength(plaintext.Length), sealedFrame.Length);
        Assert.DoesNotContain("top secret", Encoding.UTF8.GetString(sealedFrame));
    }

    [Fact]
    public void TamperedCiphertext_Throws()
    {
        var (controller, host) = CreatePair();
        using var _c = controller;
        using var _h = host;

        var sealedFrame = controller.Seal("payload"u8);
        sealedFrame[^1] ^= 0x01;

        Assert.Throws<CryptographicException>(() => host.Open(sealedFrame));
        Assert.Equal(0, host.ReceiveCounter);
    }

    [Fact]
    public void ReplayedFrame_Throws()
    {
        var (controller, host) = CreatePair();
        using var _c = controller;
        using var _h = host;

        var sealedFrame = controller.Seal("once"u8);
        Assert.Equal("once"u8.ToArray(), host.Open(sealedFrame));

        Assert.Throws<CryptographicException>(() => host.Open(sealedFrame));
    }

    [Fact]
    public void FrameOpenedByWrongDirection_Throws()
    {
        var (controller, host) = CreatePair();
        using var _c = controller;
        using var _h = host;

        var sealedFrame = controller.Seal("wrong recipient"u8);

        Assert.Throws<CryptographicException>(() => controller.Open(sealedFrame));
    }

    [Fact]
    public void TooShortFrame_Throws()
    {
        var (controller, host) = CreatePair();
        using var _c = controller;
        using var _h = host;

        Assert.Throws<CryptographicException>(() => host.Open(new byte[15]));
    }
}
