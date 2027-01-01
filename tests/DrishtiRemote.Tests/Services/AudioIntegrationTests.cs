using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Services;

public class AudioIntegrationTests
{
    private static HostOptions BaseOptions(int port, bool shareAudio) => new()
    {
        DeviceId = "123456789",
        DisplayName = "Audio Host",
        ListenAddress = IPAddress.Loopback,
        DirectPort = port,
        EnableRelay = false,
        EnableLanDiscovery = false,
        EnableDirectListener = true,
        AllowIncoming = true,
        AllowAttended = true,
        ShareAudio = shareAudio,
        DefaultJpegQuality = 70,
        DefaultMaxFps = 10,
        DefaultScale = 1.0,
        ApprovalTimeout = TimeSpan.FromSeconds(5),
        CodeRotationInterval = TimeSpan.FromMinutes(10),
    };

    private static async Task<HostService> StartHostAsync(HostOptions options, Func<IAudioCapture?>? audioFactory)
    {
        var host = new HostService(
            new FakeScreenCapture(),
            new FakeInputSink(),
            new FakeClipboard(),
            audioFactory);
        host.ConsentRequested += prompt => prompt.Allow();
        await host.StartAsync(options);
        await TestPorts.WaitUntilAsync(() => host.Status.DirectListening, what: "direct listener started");
        return host;
    }

    private static async Task<ControllerService> ConnectAsync(
        HostService host,
        int port,
        string controllerName,
        ConcurrentQueue<byte[]>? receivedAudio = null,
        bool viewOnly = false)
    {
        var controller = new ControllerService();
        controller.VideoFrameReceived += _ => { };
        if (receivedAudio is not null)
        {
            controller.AudioReceived += receivedAudio.Enqueue;
        }

        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = controllerName,
            ViewOnly = viewOnly,
        });
        Assert.True(result.Success, result.ErrorMessage ?? result.ErrorCode);
        await TestPorts.WaitUntilAsync(
            () => host.Status.Sessions.Any(s => s.ControllerName == controllerName),
            what: $"host session for {controllerName}");
        return controller;
    }

    [Fact]
    public void HostOptions_FromSettings_MapsShareAudioOptIn()
    {
        var settings = AppSettings.CreateDefault();
        Assert.False(settings.ShareAudio);
        Assert.False(HostOptions.FromSettings(settings).ShareAudio);

        settings.ShareAudio = true;
        Assert.True(HostOptions.FromSettings(settings).ShareAudio);
    }

    [Fact]
    public async Task Host_ShareAudioTrue_StreamsCapturedPcmToController()
    {
        var port = TestPorts.GetFreeTcpPort();
        var audio = new FakeAudioCapture();
        var factoryCalls = 0;
        await using var host = await StartHostAsync(BaseOptions(port, shareAudio: true), () =>
        {
            Interlocked.Increment(ref factoryCalls);
            return audio;
        });

        var received = new ConcurrentQueue<byte[]>();
        var firstChunk = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var controller = await ConnectAsync(host, port, "Audio Controller", received);
        controller.AudioReceived += pcm => firstChunk.TrySetResult(pcm);

        Assert.Equal(1, factoryCalls);
        Assert.True(controller.Info!.SupportsAudio);
        Assert.True(controller.Info.SupportsAdpcmAudio);
        Assert.Equal(AudioAdpcmCodec.CodecAdpcm, controller.Info.AudioCodec);
        Assert.True(controller.Info.SupportsClipboard);
        Assert.True(controller.Info.SupportsFileTransfer);

        await TestPorts.WaitUntilAsync(() => audio.IsStarted, what: "audio capture started");
        var chunk = FakeAudioCapture.NewChunk(0x2A);
        audio.Emit(chunk);

        var gotFirst = await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(chunk, gotFirst);

        var second = FakeAudioCapture.NewChunk(0x7B);
        audio.Emit(second);
        await TestPorts.WaitUntilAsync(() => received.Count >= 2, what: "second audio chunk delivered");
        Assert.Equal(second, received.Last());

        await controller.DisconnectAsync();
        await TestPorts.WaitUntilAsync(
            () => audio.StopCalls >= 1 && audio.DisposeCalls >= 1,
            what: "audio capture stopped and disposed when the session ends");
        Assert.False(audio.IsStarted);
    }

    [Fact]
    public async Task Host_ShareAudioOffByDefault_DoesNotCreateCaptureOrAdvertiseAudio()
    {
        var port = TestPorts.GetFreeTcpPort();
        var audio = new FakeAudioCapture();
        var factoryCalls = 0;
        await using var host = await StartHostAsync(BaseOptions(port, shareAudio: false), () =>
        {
            Interlocked.Increment(ref factoryCalls);
            return audio;
        });

        await using var controller = await ConnectAsync(host, port, "No Audio Controller");

        Assert.False(controller.Info!.SupportsAudio);
        Assert.Equal(0, factoryCalls);
        Assert.Equal(0, audio.StartCalls);
    }

    [Fact]
    public async Task Host_WithoutCaptureFactory_ReportsUnsupportedAudio()
    {
        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(BaseOptions(port, shareAudio: true), audioFactory: null);

        await using var controller = await ConnectAsync(host, port, "Null Factory Controller");

        Assert.False(controller.Info!.SupportsAudio);
    }

    [Fact]
    public async Task Host_AudioCaptureFailsToStart_ReportsUnsupportedAndStillDisposes()
    {
        var port = TestPorts.GetFreeTcpPort();
        var audio = new FakeAudioCapture { StartSucceeds = false };
        await using var host = await StartHostAsync(BaseOptions(port, shareAudio: true), () => audio);

        await using var controller = await ConnectAsync(host, port, "Failed Audio Controller");

        Assert.False(controller.Info!.SupportsAudio);
        Assert.Equal(1, audio.StartCalls);
        Assert.False(audio.IsStarted);

        await controller.DisconnectAsync();
        await TestPorts.WaitUntilAsync(
            () => audio.DisposeCalls >= 1,
            what: "failed audio capture disposed when the session ends");
        Assert.True(audio.StopCalls >= 1);
    }

    [Fact]
    public async Task Host_AudioCaptureFactoryThrows_SessionStillConnectsWithoutAudio()
    {
        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(BaseOptions(port, shareAudio: true), () =>
            throw new InvalidOperationException("No output device"));

        var firstFrame = new TaskCompletionSource<VideoFramePacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var controller = new ControllerService();
        controller.VideoFrameReceived += frame => firstFrame.TrySetResult(frame);
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "Throwing Factory Controller",
        });

        Assert.True(result.Success, result.ErrorMessage ?? result.ErrorCode);
        Assert.False(result.Info!.SupportsAudio);
        _ = await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Host_ControllerWithoutAdpcmSupport_FallsBackToPcmAudio()
    {
        var port = TestPorts.GetFreeTcpPort();
        var audio = new FakeAudioCapture();
        await using var host = await StartHostAsync(BaseOptions(port, shareAudio: true), () => audio);

        var received = new ConcurrentQueue<byte[]>();
        var firstChunk = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var controller = new ControllerService();
        controller.VideoFrameReceived += _ => { };
        controller.AudioReceived += pcm =>
        {
            received.Enqueue(pcm);
            firstChunk.TrySetResult(pcm);
        };
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "Legacy PCM Controller",
            EnableAudioAdpcm = false,
        });
        Assert.True(result.Success, result.ErrorMessage ?? result.ErrorCode);
        await TestPorts.WaitUntilAsync(
            () => host.Status.Sessions.Any(s => s.ControllerName == "Legacy PCM Controller"),
            what: "host session for legacy PCM controller");

        Assert.True(controller.Info!.SupportsAudio);
        Assert.False(controller.Info.SupportsAdpcmAudio);
        Assert.Equal(AudioAdpcmCodec.CodecPcm, controller.Info.AudioCodec);

        var first = FakeAudioCapture.NewChunk(0x31);
        audio.Emit(first);
        var gotFirst = await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(first, gotFirst);

        var second = FakeAudioCapture.NewChunk(0x62);
        audio.Emit(second);
        await TestPorts.WaitUntilAsync(() => received.Count >= 2, what: "second PCM audio chunk delivered");
        Assert.Equal(second, received.Last());
    }

    [Fact]
    public async Task Host_AdpcmController_ReceivesDecodedPcmAudio()
    {
        var port = TestPorts.GetFreeTcpPort();
        var audio = new FakeAudioCapture();
        await using var host = await StartHostAsync(BaseOptions(port, shareAudio: true), () => audio);

        var received = new ConcurrentQueue<byte[]>();
        var firstChunk = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = await ConnectAsync(host, port, "ADPCM Audio Controller", received);
        controller.AudioReceived += pcm => firstChunk.TrySetResult(pcm);
        try
        {
            Assert.True(controller.Info!.SupportsAdpcmAudio);
            var source = new byte[AudioRules.ChunkBytes];
            for (var frame = 0; frame < AudioRules.ChunkBytes / AudioRules.FrameBytes; frame++)
            {
                var left = (short)Math.Round(10000 * Math.Sin(2 * Math.PI * frame / 40));
                var right = (short)Math.Round(7000 * Math.Cos(2 * Math.PI * frame / 55));
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(source.AsSpan(frame * 4), left);
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(source.AsSpan(frame * 4 + 2), right);
            }

            audio.Emit(source);
            var got = await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var expected = AudioAdpcmCodec.DecodeChunk(AudioAdpcmCodec.EncodeChunk(source));
            Assert.NotNull(expected);
            Assert.Equal(expected, got);
        }
        finally
        {
            await controller.DisposeAsync();
        }
    }

    [Fact]
    public async Task Host_ViewOnlySession_StillStreamsAudio()
    {
        var port = TestPorts.GetFreeTcpPort();
        var audio = new FakeAudioCapture();
        await using var host = await StartHostAsync(BaseOptions(port, shareAudio: true), () => audio);

        var received = new ConcurrentQueue<byte[]>();
        await using var controller = await ConnectAsync(host, port, "ViewOnly Audio Controller", received, viewOnly: true);

        Assert.True(controller.Info!.ViewOnly);
        Assert.True(controller.Info.SupportsAudio);
        Assert.True(audio.IsStarted);

        var chunk = FakeAudioCapture.NewChunk(0x55);
        audio.Emit(chunk);
        await TestPorts.WaitUntilAsync(() => received.Count >= 1, what: "view-only audio chunk delivered");
        Assert.Equal(chunk, received.Last());
    }

    [Fact]
    public async Task LegacyHostWithoutAudioSupport_AudioPacketsAreIgnoredByController()
    {
        const string Code = "ABCD-2345";
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? serverTask = null;
        try
        {
            serverTask = Task.Run(async () =>
            {
                try
                {
                    var token = serverCts.Token;
                    using var accepted = await listener.AcceptTcpClientAsync(token);
                    await using var transport = TcpTransport.FromConnectedClient(accepted);

                    _ = await transport.ReceiveAsync(token);
                    var verifier = Srp.CreateVerifier(Srp.DefaultIdentity, OneTimeCode.Normalize(Code));
                    var hostSrp = new SrpHostSession(verifier);
                    await transport.SendTextAsync(JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["t"] = "challenge",
                        ["salt"] = Convert.ToBase64String(hostSrp.Salt),
                        ["b"] = Convert.ToBase64String(hostSrp.B),
                    }), token);

                    var proofFrame = Assert.IsType<TransportFrame.Text>(await transport.ReceiveAsync(token));
                    using var proofDoc = JsonDocument.Parse(proofFrame.Value);
                    var a = Convert.FromBase64String(proofDoc.RootElement.GetProperty("a").GetString()!);
                    var m1 = Convert.FromBase64String(proofDoc.RootElement.GetProperty("m1").GetString()!);
                    Assert.True(hostSrp.VerifyClientProof(a, m1));
                    await transport.SendTextAsync(JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["t"] = "ok",
                        ["m2"] = Convert.ToBase64String(hostSrp.HostEvidence),
                    }), token);

                    var (c2h, h2c) = Srp.DeriveSessionKeys(hostSrp.SessionKey);
                    using var channel = new SecureChannel(h2c, c2h);

                    async Task SendEncryptedAsync(ControlMessage message)
                    {
                        var plaintext = SessionPacketCodec.Encode(message);
                        await transport.SendBinaryAsync(channel.Seal(plaintext), token);
                    }

                    async Task SendPlaintextAsync(byte[] plaintext)
                    {
                        await transport.SendBinaryAsync(channel.Seal(plaintext), token);
                    }

                    await SendEncryptedAsync(new ControlMessage { Type = ControlTypes.Accepted });

                    while (true)
                    {
                        var frame = await transport.ReceiveAsync(token);
                        if (frame is null)
                        {
                            break;
                        }

                        if (frame is not TransportFrame.Binary binary)
                        {
                            continue;
                        }

                        var packet = SessionPacketCodec.Decode(channel.Open(binary.Data));
                        if (packet is SessionPacket.Control control)
                        {
                            if (control.Message.Type == ControlTypes.Hello)
                            {
                                break;
                            }
                        }
                    }

                    // Legacy host: session_info has no supportsAudio field.
                    await SendEncryptedAsync(new ControlMessage
                    {
                        Type = ControlTypes.SessionInfo,
                        HostName = "Legacy Host",
                        ProtocolVersion = SessionHandshake.ProtocolVersion,
                        ViewOnly = false,
                        SupportsClipboard = true,
                        SupportsFileTransfer = true,
                        Displays =
                        [
                            new DisplayInfo { Index = 0, Name = "DISPLAY1", Width = 320, Height = 180, Primary = true },
                        ],
                    });

                    // A host that does not advertise audio sends both a valid audio packet and a malformed one;
                    // the controller must ignore both and keep the session alive.
                    await SendPlaintextAsync(SessionPacketCodec.EncodeAudio(FakeAudioCapture.NewChunk(0x66)));
                    await SendPlaintextAsync([(byte)PacketKind.Audio, 1, 2, 3]);

                    while (!token.IsCancellationRequested)
                    {
                        var frame = await transport.ReceiveAsync(token);
                        if (frame is null)
                        {
                            break;
                        }

                        if (frame is not TransportFrame.Binary binary)
                        {
                            continue;
                        }

                        var packet = SessionPacketCodec.Decode(channel.Open(binary.Data));
                        if (packet is SessionPacket.Control control &&
                            control.Message.Type == ControlTypes.Disconnect)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (serverCts.IsCancellationRequested)
                {
                }
            });

            await using var controller = new ControllerService();
            controller.VideoFrameReceived += _ => { };
            var receivedAudio = new ConcurrentQueue<byte[]>();
            controller.AudioReceived += receivedAudio.Enqueue;
            var result = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{port}",
                Secret = Code,
                AuthMode = ControlTypes.AuthCode,
                ControllerName = "Legacy Audio Controller",
            });

            Assert.True(result.Success, result.ErrorMessage ?? result.ErrorCode);
            Assert.False(result.Info!.SupportsAudio);

            await Task.Delay(200);
            Assert.Empty(receivedAudio);
            Assert.True(controller.Info is not null);

            await controller.DisconnectAsync();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            if (serverTask is not null)
            {
                try
                {
                    await serverTask.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch
                {
                    // Best effort cleanup of the fake host task.
                }
            }
        }
    }
}
