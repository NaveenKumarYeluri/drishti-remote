using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Services;

public class ViewOnlyIntegrationTests
{
    private static HostOptions BaseOptions(int port, string receiveDirectory) => new()
    {
        DeviceId = "123456789",
        DisplayName = "View Only Host",
        ListenAddress = IPAddress.Loopback,
        DirectPort = port,
        EnableRelay = false,
        EnableLanDiscovery = false,
        EnableDirectListener = true,
        AllowIncoming = true,
        AllowAttended = true,
        DefaultJpegQuality = 70,
        DefaultMaxFps = 30,
        DefaultScale = 1.0,
        ApprovalTimeout = TimeSpan.FromSeconds(5),
        CodeRotationInterval = TimeSpan.FromMinutes(10),
        ReceivedFilesDirectory = receiveDirectory,
    };

    [Fact]
    public async Task DirectViewOnlySession_HostEnforcesReadOnlyAndAdvertisesCapabilities()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-viewonly-test-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        var sourcePath = Path.Combine(sourceDir, "source.txt");
        await File.WriteAllTextAsync(sourcePath, "view-only test");
        HostService? host = null;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            var capture = new FakeScreenCapture();
            var input = new FakeInputSink();
            var clipboard = new FakeClipboard { Text = "host-initial" };
            var history = new ConcurrentQueue<SessionHistoryEntry>();
            var prompts = new ConcurrentQueue<ConsentPrompt>();
            host = new HostService(capture, input, clipboard);
            host.HistoryRecorded += entry => history.Enqueue(entry);
            host.ConsentRequested += prompt =>
            {
                prompts.Enqueue(prompt);
                prompt.Allow();
            };
            await host.StartAsync(BaseOptions(port, hostReceiveDir));
            await TestPorts.WaitUntilAsync(() => host.Status.DirectListening, what: "direct listener started");

            await using var controller = new ControllerService();
            var firstFrame = new TaskCompletionSource<VideoFramePacket>(TaskCreationOptions.RunContinuationsAsynchronously);
            var controls = new ConcurrentQueue<ControlMessage>();
            var receivedClipboard = new ConcurrentQueue<string>();
            var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.VideoFrameReceived += frame => firstFrame.TrySetResult(frame);
            controller.ControlReceived += message => controls.Enqueue(message);
            controller.ClipboardReceived += text => receivedClipboard.Enqueue(text);
            controller.Closed += reason => closed.TrySetResult(reason);

            var result = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{port}",
                Secret = host.CurrentCode,
                AuthMode = ControlTypes.AuthCode,
                ControllerName = "View Only Controller",
                ViewOnly = true,
                ReceivedFilesDirectory = controllerReceiveDir,
            });

            Assert.True(result.Success, result.ErrorMessage);
            var info = result.Info!;
            Assert.True(info.ViewOnly);
            Assert.True(controller.IsViewOnly);
            Assert.False(info.SupportsClipboard);
            Assert.False(info.SupportsFileTransfer);

            var prompt = Assert.Single(prompts);
            Assert.True(prompt.ViewOnly);
            Assert.True(await prompt.Decision);

            await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "view-only session in host status");
            var session = host.Status.Sessions[0];
            Assert.True(session.ViewOnly);
            Assert.False(session.CanOfferFiles);
            Assert.Contains("View only", session.Subtitle);

            // The screen still streams to the viewer.
            _ = await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Stream/display controls remain available in view-only sessions.
            Assert.True(await controller.SetStreamAsync(quality: 60, maxFps: 10, scale: 1.0));
            await TestPorts.WaitUntilAsync(() => capture.LastQuality == 60, what: "stream quality applied in view-only");
            Assert.True(await controller.SelectDisplayAsync(0));

            // Controller-side helpers refuse input, clipboard sync, and file transfer locally.
            Assert.False(await controller.MouseMoveAsync(0.25, 0.75));
            Assert.False(await controller.MouseButtonAsync(MouseButtons.Left, true, 0.5, 0.5));
            Assert.False(await controller.MouseWheelAsync(120));
            Assert.False(await controller.KeyAsync(0x41, true));
            Assert.False(await controller.TextAsync("blocked"));
            Assert.False(await controller.SetClipboardAsync("blocked"));
            Assert.False(await controller.RequestClipboardAsync());
            var controllerFileResult = await controller.SendFileAsync(sourcePath);
            Assert.False(controllerFileResult.Success);
            Assert.Contains("view-only", controllerFileResult.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            var hostFileResult = await host.SendFileAsync(session.Id, sourcePath);
            Assert.False(hostFileResult.Success);
            Assert.Contains("view-only", hostFileResult.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // The host must ignore raw control messages too, even if a modified controller sends them.
            clipboard.Text = "host-changed";
            var transferId = Guid.NewGuid();
            Assert.True(await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.MouseMove, Nx = 0.5, Ny = 0.5 }));
            Assert.True(await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.MouseButton, Button = MouseButtons.Left, Down = true, Nx = 0.5, Ny = 0.5 }));
            Assert.True(await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.MouseWheel, Delta = 120 }));
            Assert.True(await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.Key, Vk = 0x41, Down = true }));
            Assert.True(await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.Text, Text = "blocked" }));
            Assert.True(await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.ClipboardSet, Text = "raw-controller" }));
            Assert.True(await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.ClipboardGet }));
            Assert.True(await controller.SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.FileStart,
                TransferId = transferId.ToString("D"),
                FileName = "blocked.txt",
                FileSize = 7,
            }));
            Assert.True(await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.Ping, Id = 77, TimestampMs = 123 }));

            await TestPorts.WaitUntilAsync(
                () => controls.Any(c => c.Type == ControlTypes.Pong && c.Id == 77),
                what: "pong after raw blocked controls");
            Assert.Contains(controls, c =>
                c.Type == ControlTypes.FileError &&
                c.TransferId == transferId.ToString("D") &&
                (c.Message ?? string.Empty).Contains("view-only", StringComparison.OrdinalIgnoreCase));

            // Give the host clipboard poller time to (incorrectly) push a change; it must not run.
            await Task.Delay(1200);
            Assert.Empty(input.Calls);
            Assert.Equal("host-changed", clipboard.Text);
            Assert.Empty(receivedClipboard);
            Assert.True(!Directory.Exists(hostReceiveDir) || Directory.GetFiles(hostReceiveDir).Length == 0);
            Assert.True(!Directory.Exists(controllerReceiveDir) || Directory.GetFiles(controllerReceiveDir).Length == 0);

            await controller.DisconnectAsync();
            Assert.Equal("disconnected", await closed.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 0, what: "view-only session removed");
            await TestPorts.WaitUntilAsync(() => !history.IsEmpty, what: "view-only history recorded");
            var entry = history.Last(e => e.Outcome == "completed");
            Assert.Equal("incoming", entry.Direction);
            Assert.Equal("View Only Controller", entry.PeerName);
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            TryDelete(root);
        }
    }

    [Fact]
    public async Task ViewOnlyRequest_LegacyHostReportingFullControl_StillBlocksControllerActions()
    {
        const string Code = "ABCD-2345";
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var postInfoControls = new ConcurrentQueue<ControlMessage>();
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

                    // Legacy host: performs SRP but ignores the controller's viewOnly hello flag.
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

                    async Task<SessionPacket?> ReceiveEncryptedAsync()
                    {
                        while (true)
                        {
                            var frame = await transport.ReceiveAsync(token);
                            if (frame is null)
                            {
                                return null;
                            }

                            if (frame is TransportFrame.Binary binary)
                            {
                                var packet = SessionPacketCodec.Decode(channel.Open(binary.Data));
                                if (packet is not null)
                                {
                                    return packet;
                                }
                            }
                        }
                    }

                    await SendEncryptedAsync(new ControlMessage { Type = ControlTypes.Accepted, ViewOnly = false });

                    var hello = Assert.IsType<SessionPacket.Control>(await ReceiveEncryptedAsync());
                    Assert.Equal(ControlTypes.Hello, hello.Message.Type);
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

                    while (!token.IsCancellationRequested)
                    {
                        var packet = await ReceiveEncryptedAsync();
                        if (packet is null)
                        {
                            break;
                        }

                        if (packet is SessionPacket.Control control)
                        {
                            if (control.Message.Type == ControlTypes.Disconnect)
                            {
                                break;
                            }

                            postInfoControls.Enqueue(control.Message);
                        }
                    }
                }
                catch (OperationCanceledException) when (serverCts.IsCancellationRequested)
                {
                }
            });

            await using var controller = new ControllerService();
            var result = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{port}",
                Secret = Code,
                AuthMode = ControlTypes.AuthCode,
                ControllerName = "Legacy Controller",
                ViewOnly = true,
            });

            Assert.True(result.Success, result.ErrorMessage);
            var info = result.Info!;
            Assert.True(info.ViewOnly);
            Assert.True(controller.IsViewOnly);
            Assert.False(info.SupportsClipboard);
            Assert.False(info.SupportsFileTransfer);

            // Even though the legacy host claims full control, the controller's local request
            // keeps input, clipboard, and file transfer disabled.
            Assert.False(await controller.MouseMoveAsync(0.5, 0.5));
            Assert.False(await controller.MouseButtonAsync(MouseButtons.Left, true, 0.5, 0.5));
            Assert.False(await controller.MouseWheelAsync(120));
            Assert.False(await controller.KeyAsync(0x41, true));
            Assert.False(await controller.TextAsync("blocked"));
            Assert.False(await controller.SetClipboardAsync("blocked"));
            Assert.False(await controller.RequestClipboardAsync());
            var fileResult = await controller.SendFileAsync("does-not-matter.txt");
            Assert.False(fileResult.Success);
            Assert.Contains("view-only", fileResult.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            await Task.Delay(150);
            Assert.Empty(postInfoControls);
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

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup of test temp folders.
        }
    }
}
