using System.Collections.Concurrent;
using System.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Transport;
using DrishtiRemote.Tests.Server;

namespace DrishtiRemote.Tests.Services;

public class HostFileTransferIntegrationTests
{
    private static HostOptions BaseOptions(int port, string receiveDirectory) => new()
    {
        DeviceId = "123456789",
        DisplayName = "Sending Host",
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

    private static async Task<HostService> StartHostAsync(HostOptions options)
    {
        var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard { Text = "host" });
        host.ConsentRequested += prompt => prompt.Allow();
        await host.StartAsync(options);
        await TestPorts.WaitUntilAsync(() => host.Status.DirectListening, what: "direct listener started");
        return host;
    }

    private static async Task<ControllerService> ConnectAsync(HostService host, int port, string receiveDirectory)
    {
        var controller = new ControllerService();
        controller.VideoFrameReceived += _ => { };
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "File Controller",
            ReceivedFilesDirectory = receiveDirectory,
        });

        Assert.True(result.Success, result.ErrorMessage);
        return controller;
    }

    private static async Task<Guid> WaitForSessionAsync(HostService host)
    {
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "host session active");
        return host.Status.Sessions[0].Id;
    }

    [Fact]
    public async Task DirectSession_HostSendsFiles_SavesInControllerFolderAndReportsProgress()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-host-file-test-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port, hostReceiveDir));

            var offers = new ConcurrentQueue<HostFileOffer>();
            var controllerProgress = new ConcurrentQueue<FileTransferProgress>();
            var completions = new ConcurrentQueue<FileTransferResult>();
            await using var controller = new ControllerService();
            controller.VideoFrameReceived += _ => { };
            controller.HostFileOffered += offer =>
            {
                offers.Enqueue(offer);
                offer.Accept();
            };
            controller.HostFileProgress += progress => controllerProgress.Enqueue(progress);
            controller.HostFileCompleted += result => completions.Enqueue(result);

            var connect = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{port}",
                Secret = host.CurrentCode,
                AuthMode = ControlTypes.AuthCode,
                ControllerName = "File Controller",
                ReceivedFilesDirectory = controllerReceiveDir,
            });
            Assert.True(connect.Success, connect.ErrorMessage);
            var sessionId = await WaitForSessionAsync(host);

            var sourcePath = Path.Combine(sourceDir, "report.bin");
            var payload = new byte[150_123];
            new Random(4321).NextBytes(payload);
            await File.WriteAllBytesAsync(sourcePath, payload);

            var hostProgress = new ConcurrentQueue<FileTransferProgress>();
            var result = await host.SendFileAsync(sessionId, sourcePath, new SyncProgress<FileTransferProgress>(hostProgress.Enqueue));

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("report.bin", result.SavedFileName);
            Assert.True(hostProgress.Count >= 2);
            var hostProgressList = hostProgress.ToArray();
            Assert.Equal(0, hostProgressList[0].BytesTransferred);
            Assert.Equal(payload.Length, hostProgressList[^1].BytesTransferred);
            Assert.Equal(100, hostProgressList[^1].Percent);

            var savedPath = Path.Combine(controllerReceiveDir, "report.bin");
            Assert.True(File.Exists(savedPath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(savedPath));

            await TestPorts.WaitUntilAsync(() => completions.Count > 0, what: "controller completion event");
            var offer = Assert.Single(offers);
            Assert.Equal("report.bin", offer.FileName);
            Assert.Equal(payload.Length, offer.FileSize);
            Assert.True(completions.TryDequeue(out var completion));
            Assert.True(completion!.Success);
            Assert.Equal("report.bin", completion.SavedFileName);
            var controllerProgressList = controllerProgress.ToArray();
            Assert.NotEmpty(controllerProgressList);
            Assert.Equal(payload.Length, controllerProgressList[^1].BytesTransferred);
            Assert.Equal(100, controllerProgressList[^1].Percent);

            // A second file with the same name gets a non-clobbering unique name on the controller.
            payload[0] ^= 0xFF;
            await File.WriteAllBytesAsync(sourcePath, payload);
            var second = await host.SendFileAsync(sessionId, sourcePath);

            Assert.True(second.Success, second.ErrorMessage);
            Assert.Equal("report (1).bin", second.SavedFileName);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(controllerReceiveDir, "report (1).bin")));

            // Zero-byte files complete without any chunk packets.
            var emptyPath = Path.Combine(sourceDir, "empty.txt");
            await File.WriteAllBytesAsync(emptyPath, []);
            var empty = await host.SendFileAsync(sessionId, emptyPath);

            Assert.True(empty.Success, empty.ErrorMessage);
            Assert.Equal("empty.txt", empty.SavedFileName);
            Assert.Equal(0, new FileInfo(Path.Combine(controllerReceiveDir, "empty.txt")).Length);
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
    public async Task DirectSession_HostFileOfferDeclined_ReturnsErrorAndWritesNothing()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-host-file-test-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port, hostReceiveDir));

            await using var controller = new ControllerService();
            controller.VideoFrameReceived += _ => { };
            controller.HostFileOffered += offer => offer.Decline();

            var connect = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{port}",
                Secret = host.CurrentCode,
                AuthMode = ControlTypes.AuthCode,
                ControllerName = "File Controller",
                ReceivedFilesDirectory = controllerReceiveDir,
            });
            Assert.True(connect.Success, connect.ErrorMessage);
            var sessionId = await WaitForSessionAsync(host);

            var sourcePath = Path.Combine(sourceDir, "declined.bin");
            await File.WriteAllBytesAsync(sourcePath, new byte[4096]);

            var result = await host.SendFileAsync(sessionId, sourcePath);

            Assert.False(result.Success);
            Assert.Contains("declined", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.True(!Directory.Exists(controllerReceiveDir) || Directory.GetFiles(controllerReceiveDir).Length == 0);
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
    public async Task DirectSession_CancelledHostSend_RemovesPartialFileOnController()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-host-file-test-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port, hostReceiveDir));

            var completions = new ConcurrentQueue<FileTransferResult>();
            await using var controller = new ControllerService();
            controller.VideoFrameReceived += _ => { };
            controller.HostFileOffered += offer => offer.Accept();
            controller.HostFileCompleted += result => completions.Enqueue(result);

            var connect = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{port}",
                Secret = host.CurrentCode,
                AuthMode = ControlTypes.AuthCode,
                ControllerName = "File Controller",
                ReceivedFilesDirectory = controllerReceiveDir,
            });
            Assert.True(connect.Success, connect.ErrorMessage);
            var sessionId = await WaitForSessionAsync(host);

            var sourcePath = Path.Combine(sourceDir, "cancel.bin");
            await File.WriteAllBytesAsync(sourcePath, new byte[512 * 1024]);

            using var cts = new CancellationTokenSource();
            var result = await host.SendFileAsync(
                sessionId,
                sourcePath,
                new SyncProgress<FileTransferProgress>(p =>
                {
                    if (p.BytesTransferred == 0)
                    {
                        cts.Cancel();
                    }
                }),
                cts.Token);

            Assert.False(result.Success);
            Assert.Contains("canceled", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            await TestPorts.WaitUntilAsync(
                () => !Directory.Exists(controllerReceiveDir) || Directory.GetFiles(controllerReceiveDir).Length == 0,
                5000,
                "partial file removed after cancel");
            await TestPorts.WaitUntilAsync(() => completions.Count > 0, 5000, "controller cancellation event");
            Assert.True(completions.TryDequeue(out var completion));
            Assert.False(completion!.Success);
            Assert.Contains("canceled", completion.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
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
    public async Task DirectSession_ConcurrentHostSend_ReturnsBusyError()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-host-file-test-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port, hostReceiveDir));

            var firstOffer = new TaskCompletionSource<HostFileOffer>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var controller = new ControllerService();
            controller.VideoFrameReceived += _ => { };
            controller.HostFileOffered += offer => firstOffer.TrySetResult(offer);

            var connect = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{port}",
                Secret = host.CurrentCode,
                AuthMode = ControlTypes.AuthCode,
                ControllerName = "File Controller",
                ReceivedFilesDirectory = controllerReceiveDir,
            });
            Assert.True(connect.Success, connect.ErrorMessage);
            var sessionId = await WaitForSessionAsync(host);

            var firstPath = Path.Combine(sourceDir, "first.bin");
            var secondPath = Path.Combine(sourceDir, "second.bin");
            await File.WriteAllBytesAsync(firstPath, new byte[32 * 1024]);
            await File.WriteAllBytesAsync(secondPath, new byte[1024]);

            var firstTask = host.SendFileAsync(sessionId, firstPath);
            var offer = await firstOffer.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var second = await host.SendFileAsync(sessionId, secondPath);
            Assert.False(second.Success);
            Assert.Contains("already in progress", second.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            offer.Accept();
            var first = await firstTask;
            Assert.True(first.Success, first.ErrorMessage);
            Assert.True(File.Exists(Path.Combine(controllerReceiveDir, "first.bin")));
            Assert.False(File.Exists(Path.Combine(controllerReceiveDir, "second.bin")));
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
    public async Task SendFile_UnknownSessionOrMissingFile_FailsGracefully()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-host-file-test-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        Directory.CreateDirectory(root);
        HostService? host = null;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port, hostReceiveDir));
            await using var controller = await ConnectAsync(host, port, controllerReceiveDir);
            var sessionId = await WaitForSessionAsync(host);

            var existing = Path.Combine(root, "exists.txt");
            await File.WriteAllTextAsync(existing, "ok");

            var unknownSession = await host.SendFileAsync(Guid.NewGuid(), existing);
            Assert.False(unknownSession.Success);
            Assert.Contains("no longer active", unknownSession.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var missingFile = await host.SendFileAsync(sessionId, Path.Combine(root, "missing.txt"));
            Assert.False(missingFile.Success);
            Assert.Contains("no longer exists", missingFile.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var emptyPath = await host.SendFileAsync(sessionId, string.Empty);
            Assert.False(emptyPath.Success);
            Assert.False(string.IsNullOrWhiteSpace(emptyPath.ErrorMessage));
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
    public async Task DirectSession_CancelledHostSendPreservesControllerPartialAndResumes()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-host-file-test-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;

        try
        {
            var sourcePath = Path.Combine(sourceDir, "resume-host.bin");
            var payload = new byte[200_000];
            new Random(9753).NextBytes(payload);
            await File.WriteAllBytesAsync(sourcePath, payload);

            var resumeKey = await FileTransferRules.ComputeResumeKeyAsync(sourcePath);
            const int prefixLength = 70_000;
            var partialPath = FileTransferRules.GetPartialPath(controllerReceiveDir, resumeKey);
            Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
            await File.WriteAllBytesAsync(partialPath, payload[..prefixLength]);

            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port, hostReceiveDir));

            var offers = new ConcurrentQueue<HostFileOffer>();
            var controllerProgress = new ConcurrentQueue<FileTransferProgress>();
            var completions = new ConcurrentQueue<FileTransferResult>();
            await using var controller = new ControllerService();
            controller.VideoFrameReceived += _ => { };
            controller.HostFileOffered += offer =>
            {
                offers.Enqueue(offer);
                offer.Accept();
            };
            controller.HostFileProgress += progress => controllerProgress.Enqueue(progress);
            controller.HostFileCompleted += result => completions.Enqueue(result);

            var connect = await controller.ConnectAsync(new ControllerConnectRequest
            {
                Mode = ConnectionMode.Direct,
                Target = $"127.0.0.1:{port}",
                Secret = host.CurrentCode,
                AuthMode = ControlTypes.AuthCode,
                ControllerName = "File Controller",
                ReceivedFilesDirectory = controllerReceiveDir,
            });
            Assert.True(connect.Success, connect.ErrorMessage);
            var sessionId = await WaitForSessionAsync(host);

            using var cts = new CancellationTokenSource();
            var firstProgress = new ConcurrentQueue<FileTransferProgress>();
            var first = await host.SendFileAsync(
                sessionId,
                sourcePath,
                new SyncProgress<FileTransferProgress>(p =>
                {
                    firstProgress.Enqueue(p);
                    if (p.Resumed && p.BytesTransferred == prefixLength)
                    {
                        cts.Cancel();
                    }
                }),
                cts.Token);

            Assert.False(first.Success);
            Assert.Contains("canceled", first.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(prefixLength, firstProgress.First().BytesTransferred);
            Assert.True(firstProgress.First().Resumed);

            await TestPorts.WaitUntilAsync(
                () => completions.Any(c => !c.Success && (c.ErrorMessage ?? string.Empty).Contains("canceled", StringComparison.OrdinalIgnoreCase)),
                5000,
                "controller saw cancellation");
            Assert.True(File.Exists(partialPath));
            Assert.Equal(prefixLength, new FileInfo(partialPath).Length);
            Assert.False(File.Exists(Path.Combine(controllerReceiveDir, "resume-host.bin")));

            controllerProgress.Clear();
            var secondProgress = new ConcurrentQueue<FileTransferProgress>();
            var second = await host.SendFileAsync(
                sessionId,
                sourcePath,
                new SyncProgress<FileTransferProgress>(secondProgress.Enqueue));

            Assert.True(second.Success, second.ErrorMessage);
            Assert.True(second.Resumed);
            Assert.Equal("resume-host.bin", second.SavedFileName);
            Assert.True(secondProgress.TryPeek(out var resumedStart));
            Assert.Equal(prefixLength, resumedStart!.BytesTransferred);
            Assert.True(resumedStart.Resumed);
            Assert.Equal(payload.Length, secondProgress.Last().BytesTransferred);
            Assert.Equal(100, secondProgress.Last().Percent);

            var offerList = offers.ToArray();
            Assert.Equal(2, offerList.Length);
            Assert.True(offerList[0].IsResume);
            Assert.Equal(prefixLength, offerList[0].ResumeOffset);
            Assert.True(offerList[1].IsResume);
            Assert.Equal(prefixLength, offerList[1].ResumeOffset);

            var controllerProgressList = controllerProgress.ToArray();
            Assert.NotEmpty(controllerProgressList);
            Assert.Equal(prefixLength, controllerProgressList[0].BytesTransferred);
            Assert.True(controllerProgressList[0].Resumed);
            Assert.Equal(payload.Length, controllerProgressList[^1].BytesTransferred);

            await TestPorts.WaitUntilAsync(
                () => completions.Any(c => c.Success),
                5000,
                "controller saw completed resumed transfer");
            var completion = completions.Last(c => c.Success);
            Assert.True(completion.Resumed);
            Assert.Equal("resume-host.bin", completion.SavedFileName);

            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(controllerReceiveDir, "resume-host.bin")));
            Assert.False(File.Exists(partialPath));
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

    private sealed class SyncProgress<T>(Action<T> onProgress) : IProgress<T>
    {
        public void Report(T value) => onProgress(value);
    }
}
