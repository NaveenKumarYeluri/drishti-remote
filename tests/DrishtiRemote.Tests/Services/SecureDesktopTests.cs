using System.Collections.Concurrent;
using System.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Platform.Windows;

namespace DrishtiRemote.Tests.Services;

public class SecureDesktopTests
{
    [Theory]
    [InlineData("Default", false)]
    [InlineData("default", false)]
    [InlineData("Winlogon", true)]
    [InlineData("Screen-saver", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSecureDesktopName_OnlyTreatsNonDefaultDesktopAsSecure(string? name, bool expected)
    {
        Assert.Equal(expected, WindowsDesktopState.IsSecureDesktopName(name));
    }

    [Fact]
    public async Task SecureDesktop_PausesCaptureSendsNoticeAndResumes()
    {
        var port = TestPorts.GetFreeTcpPort();
        var capture = new FakeScreenCapture();
        var input = new FakeInputSink();
        var host = new HostService(capture, input, new FakeClipboard());
        host.ConsentRequested += prompt => prompt.Allow();
        await host.StartAsync(new HostOptions
        {
            DeviceId = "123456789",
            DisplayName = "Secure Desktop Host",
            ListenAddress = IPAddress.Loopback,
            DirectPort = port,
            EnableRelay = false,
            EnableLanDiscovery = false,
            EnableDirectListener = true,
            AllowIncoming = true,
            AllowAttended = true,
            ApprovalTimeout = TimeSpan.FromSeconds(5),
        });
        await using var _host = host;

        var controller = new ControllerService();
        await using var _controller = controller;
        var frames = new ConcurrentQueue<VideoFramePacket>();
        var controls = new ConcurrentQueue<ControlMessage>();
        controller.VideoFrameReceived += frame => frames.Enqueue(frame);
        controller.ControlReceived += message => controls.Enqueue(message);

        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "Secure Desktop Controller",
        });
        Assert.True(result.Success, result.ErrorMessage);

        await TestPorts.WaitUntilAsync(() => !frames.IsEmpty, what: "initial video frame");

        capture.IsSecureDesktopActive = true;
        await TestPorts.WaitUntilAsync(
            () => controls.Any(c => c.Type == ControlTypes.Notice && c.Message == HostSessionRunner.SecureDesktopActiveNotice),
            what: "secure desktop active notice");

        await Task.Delay(120);
        var framesWhilePaused = frames.Count;
        await Task.Delay(350);
        Assert.Equal(framesWhilePaused, frames.Count);

        var resumedJpeg = new byte[] { 0xFF, 0xD8, 0x10, 0x20, 0x30, 0xFF, 0xD9 };
        capture.Jpeg = resumedJpeg;
        capture.FrameHash = 99;
        capture.IsSecureDesktopActive = false;

        await TestPorts.WaitUntilAsync(
            () => controls.Any(c => c.Type == ControlTypes.Notice && c.Message == HostSessionRunner.SecureDesktopEndedNotice),
            what: "secure desktop ended notice");
        await TestPorts.WaitUntilAsync(
            () => frames.Any(f => f.Data.SequenceEqual(resumedJpeg)),
            what: "video resumed after secure desktop");

        await controller.DisconnectAsync();
    }
}
