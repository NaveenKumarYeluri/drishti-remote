using System.Collections.Concurrent;
using System.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Core.Transport;
using DrishtiRemote.Tests.Server;

namespace DrishtiRemote.Tests.Services;

public class FileTransferIntegrationTests
{
    private static HostOptions BaseOptions(int port, string receiveDirectory) => new()
    {
        DeviceId = "123456789",
        DisplayName = "File Host",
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

    private static async Task<ControllerService> ConnectAsync(HostService host, int port)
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
        });

        Assert.True(result.Success, result.ErrorMessage);
        return controller;
    }

    [Fact]
    public async Task DirectSession_SendsFiles_SavesSanitizedUniqueNamesAndReportsProgress()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-file-test-" + Guid.NewGuid().ToString("N"));
        var receiveDir = Path.Combine(root, "received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port, receiveDir));
            await using var controller = await ConnectAsync(host, port);
            Assert.True(controller.Info!.SupportsFileTransfer);

            var sourcePath = Path.Combine(sourceDir, "report.bin");
            var payload = new byte[150_123];
            new Random(1234).NextBytes(payload);
            await File.WriteAllBytesAsync(sourcePath, payload);

            var progress = new List<FileTransferProgress>();
            var result = await controller.SendFileAsync(sourcePath, new SyncProgress<FileTransferProgress>(progress.Add));

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("report.bin", result.SavedFileName);
            Assert.True(progress.Count >= 2);
            Assert.Equal(0, progress[0].BytesTransferred);
            Assert.Equal(payload.Length, progress[^1].BytesTransferred);
            Assert.Equal(payload.Length, progress[^1].TotalBytes);
            Assert.Equal(100, progress[^1].Percent);

            var savedPath = Path.Combine(receiveDir, "report.bin");
            Assert.True(File.Exists(savedPath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(savedPath));

            // A second file with the same name is saved under a non-clobbering unique name.
            payload[0] ^= 0xFF;
            await File.WriteAllBytesAsync(sourcePath, payload);
            var second = await controller.SendFileAsync(sourcePath);

            Assert.True(second.Success, second.ErrorMessage);
            Assert.Equal("report (1).bin", second.SavedFileName);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(receiveDir, "report (1).bin")));
            Assert.Equal(payload.Length, new FileInfo(Path.Combine(receiveDir, "report.bin")).Length);

            // Zero-byte files complete without any chunk packets.
            var emptyPath = Path.Combine(sourceDir, "empty.txt");
            await File.WriteAllBytesAsync(emptyPath, []);
            var empty = await controller.SendFileAsync(emptyPath);

            Assert.True(empty.Success, empty.ErrorMessage);
            Assert.Equal("empty.txt", empty.SavedFileName);
            Assert.Equal(0, new FileInfo(Path.Combine(receiveDir, "empty.txt")).Length);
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
    public async Task DirectSession_InvalidFileOffer_ReturnsErrorAndWritesNothing()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-file-test-" + Guid.NewGuid().ToString("N"));
        var receiveDir = Path.Combine(root, "received");
        HostService? host = null;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port, receiveDir));
            await using var controller = await ConnectAsync(host, port);

            var controls = new ConcurrentQueue<ControlMessage>();
            controller.ControlReceived += message => controls.Enqueue(message);

            var missing = await controller.SendFileAsync(Path.Combine(root, "does-not-exist.txt"));
            Assert.False(missing.Success);
            Assert.False(string.IsNullOrWhiteSpace(missing.ErrorMessage));

            var traversalId = Guid.NewGuid();
            Assert.True(await controller.SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.FileStart,
                TransferId = traversalId.ToString("D"),
                FileName = "..",
                FileSize = 3,
            }));
            await TestPorts.WaitUntilAsync(
                () => controls.Any(c => c.Type == ControlTypes.FileError && c.TransferId == traversalId.ToString("D")),
                what: "invalid file name rejected");

            var oversizeId = Guid.NewGuid();
            Assert.True(await controller.SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.FileStart,
                TransferId = oversizeId.ToString("D"),
                FileName = "huge.bin",
                FileSize = FileTransferRules.MaxFileSize + 1,
            }));
            await TestPorts.WaitUntilAsync(
                () => controls.Any(c => c.Type == ControlTypes.FileError && c.TransferId == oversizeId.ToString("D")),
                what: "oversize file rejected");

            Assert.True(!Directory.Exists(receiveDir) || Directory.GetFiles(receiveDir).Length == 0);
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
    public async Task DirectSession_CancelledTransfer_RemovesPartialFileOnHost()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-file-test-" + Guid.NewGuid().ToString("N"));
        var receiveDir = Path.Combine(root, "received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port, receiveDir));
            await using var controller = await ConnectAsync(host, port);

            var sourcePath = Path.Combine(sourceDir, "cancel.bin");
            await File.WriteAllBytesAsync(sourcePath, new byte[512 * 1024]);

            using var cts = new CancellationTokenSource();
            var result = await controller.SendFileAsync(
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
                () => !Directory.Exists(receiveDir) || Directory.GetFiles(receiveDir).Length == 0,
                5000,
                "partial file removed after cancel");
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
