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
        host.FileOfferRequested += prompt => prompt.Accept();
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
    public async Task DirectSession_WithoutOfferHandlerAndAutoAcceptOff_DeclinesIncomingFile()
    {
        var port = TestPorts.GetFreeTcpPort();
        var receiveDir = Path.Combine(Path.GetTempPath(), "drishti-test-unhandled-" + Guid.NewGuid().ToString("N"));
        var sourceFile = Path.Combine(Path.GetTempPath(), "drishti-src-unhandled-" + Guid.NewGuid().ToString("N") + ".txt");
        Directory.CreateDirectory(receiveDir);
        await File.WriteAllTextAsync(sourceFile, "must not auto-save");
        try
        {
            await using var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
            host.ConsentRequested += prompt => prompt.Allow();
            await host.StartAsync(BaseOptions(port, receiveDir) with { AutoAcceptFiles = false });
            await TestPorts.WaitUntilAsync(() => host.Status.DirectListening, what: "direct listener started");

            await using var controller = await ConnectAsync(host, port);
            var sendResult = await controller.SendFileAsync(sourceFile);

            Assert.False(sendResult.Success);
            Assert.Empty(Directory.GetFiles(receiveDir));
        }
        finally
        {
            try { Directory.Delete(receiveDir, true); } catch { }
            try { File.Delete(sourceFile); } catch { }
        }
    }

    [Fact]
    public async Task DirectSession_MismatchedResumedPartial_IsRejectedAndDiscarded()
    {
        var port = TestPorts.GetFreeTcpPort();
        var receiveDir = Path.Combine(Path.GetTempPath(), "drishti-test-badresume-" + Guid.NewGuid().ToString("N"));
        var sourceFile = Path.Combine(Path.GetTempPath(), "drishti-src-badresume-" + Guid.NewGuid().ToString("N") + ".bin");
        Directory.CreateDirectory(receiveDir);
        var payload = new byte[100_000];
        Random.Shared.NextBytes(payload);
        await File.WriteAllBytesAsync(sourceFile, payload);
        try
        {
            var resumeKey = await FileTransferRules.ComputeResumeKeyAsync(sourceFile);
            var partialPath = FileTransferRules.GetPartialPath(receiveDir, resumeKey);
            Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
            var corruptedPrefix = new byte[20_000];
            Array.Fill(corruptedPrefix, (byte)0xAA);
            await File.WriteAllBytesAsync(partialPath, corruptedPrefix);

            await using var host = await StartHostAsync(BaseOptions(port, receiveDir));
            await using var controller = await ConnectAsync(host, port);
            var result = await controller.SendFileAsync(sourceFile);

            Assert.False(result.Success);
            Assert.False(File.Exists(partialPath));
            Assert.Empty(Directory.GetFiles(receiveDir));
        }
        finally
        {
            try { Directory.Delete(receiveDir, true); } catch { }
            try { File.Delete(sourceFile); } catch { }
        }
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

            var badKeyId = Guid.NewGuid();
            Assert.True(await controller.SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.FileStart,
                TransferId = badKeyId.ToString("D"),
                FileName = "badkey.bin",
                FileSize = 3,
                ResumeKey = "../not-a-hash",
            }));
            await TestPorts.WaitUntilAsync(
                () => controls.Any(c => c.Type == ControlTypes.FileError && c.TransferId == badKeyId.ToString("D")),
                what: "invalid resume key rejected");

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
    public async Task DirectSession_ControllerFileOfferPromptsAndCanTrustSession()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-file-test-" + Guid.NewGuid().ToString("N"));
        var receiveDir = Path.Combine(root, "received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard());
            host.ConsentRequested += prompt => prompt.Allow();
            var promptCount = 0;
            var nextPrompt = new TaskCompletionSource<HostFileOfferPrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.FileOfferRequested += prompt =>
            {
                Interlocked.Increment(ref promptCount);
                nextPrompt.TrySetResult(prompt);
            };
            await host.StartAsync(BaseOptions(port, receiveDir));
            await TestPorts.WaitUntilAsync(() => host.Status.DirectListening, what: "direct listener started");
            await using var controller = await ConnectAsync(host, port);

            var sourcePath = Path.Combine(sourceDir, "report.bin");
            await File.WriteAllBytesAsync(sourcePath, new byte[4096]);

            var declinedTask = controller.SendFileAsync(sourcePath);
            var firstPrompt = await nextPrompt.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("File Controller", firstPrompt.ControllerName);
            Assert.Equal("report.bin", firstPrompt.FileName);
            Assert.Equal(4096, firstPrompt.FileSize);
            firstPrompt.Decline();
            var declined = await declinedTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(declined.Success);
            Assert.Contains("declined", declined.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(receiveDir));

            nextPrompt = new TaskCompletionSource<HostFileOfferPrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
            var trustedTask = controller.SendFileAsync(sourcePath);
            var secondPrompt = await nextPrompt.Task.WaitAsync(TimeSpan.FromSeconds(5));
            secondPrompt.Accept(autoAcceptForSession: true);
            var trusted = await trustedTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(trusted.Success, trusted.ErrorMessage);
            Assert.True(File.Exists(Path.Combine(receiveDir, "report.bin")));

            // The trusted-session choice suppresses prompts for later regular files from this controller.
            var auto = await controller.SendFileAsync(sourcePath).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(auto.Success, auto.ErrorMessage);
            Assert.Equal("report (1).bin", auto.SavedFileName);
            Assert.Equal(2, Volatile.Read(ref promptCount));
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
    public async Task DirectSession_LegacyFileStartWithoutResumeKeyStillCompletes()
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
            var transferId = Guid.NewGuid();
            var idText = transferId.ToString("D");

            Assert.True(await controller.SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.FileStart,
                TransferId = idText,
                FileName = "legacy.txt",
                FileSize = 0,
            }));
            await TestPorts.WaitUntilAsync(
                () => controls.Any(c => c.Type == ControlTypes.FileAccept && c.TransferId == idText),
                what: "legacy file accepted");
            var accept = controls.First(c => c.Type == ControlTypes.FileAccept && c.TransferId == idText);
            Assert.Equal(0, accept.ResumeOffset ?? 0);

            Assert.True(await controller.SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.FileComplete,
                TransferId = idText,
                FileSize = 0,
            }));
            await TestPorts.WaitUntilAsync(
                () => controls.Any(c => c.Type == ControlTypes.FileDone && c.TransferId == idText),
                what: "legacy file completed");

            var savedPath = Path.Combine(receiveDir, "legacy.txt");
            Assert.True(File.Exists(savedPath));
            Assert.Equal(0, new FileInfo(savedPath).Length);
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
    public async Task DirectSession_CancelledResumedTransferPreservesPartialAndCompletesOnRetry()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-file-test-" + Guid.NewGuid().ToString("N"));
        var receiveDir = Path.Combine(root, "received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;

        try
        {
            var sourcePath = Path.Combine(sourceDir, "resume.bin");
            var payload = new byte[200_000];
            new Random(2468).NextBytes(payload);
            await File.WriteAllBytesAsync(sourcePath, payload);

            var resumeKey = await FileTransferRules.ComputeResumeKeyAsync(sourcePath);
            const int prefixLength = 70_000;
            var partialPath = FileTransferRules.GetPartialPath(receiveDir, resumeKey);
            Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
            await File.WriteAllBytesAsync(partialPath, payload[..prefixLength]);

            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port, receiveDir));
            await using var controller = await ConnectAsync(host, port);

            using var cts = new CancellationTokenSource();
            var firstProgress = new List<FileTransferProgress>();
            var canceled = await controller.SendFileAsync(
                sourcePath,
                new SyncProgress<FileTransferProgress>(p =>
                {
                    firstProgress.Add(p);
                    if (p.Resumed && p.BytesTransferred == prefixLength)
                    {
                        cts.Cancel();
                    }
                }),
                cts.Token);

            Assert.False(canceled.Success);
            Assert.Contains("canceled", canceled.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(prefixLength, firstProgress[0].BytesTransferred);
            Assert.True(firstProgress[0].Resumed);
            Assert.True(File.Exists(partialPath));
            Assert.Equal(prefixLength, new FileInfo(partialPath).Length);
            Assert.False(File.Exists(Path.Combine(receiveDir, "resume.bin")));

            var secondProgress = new List<FileTransferProgress>();
            var resumed = await controller.SendFileAsync(
                sourcePath,
                new SyncProgress<FileTransferProgress>(secondProgress.Add));

            Assert.True(resumed.Success, resumed.ErrorMessage);
            Assert.True(resumed.Resumed);
            Assert.Equal("resume.bin", resumed.SavedFileName);
            Assert.Equal(prefixLength, secondProgress[0].BytesTransferred);
            Assert.True(secondProgress[0].Resumed);
            Assert.Equal(payload.Length, secondProgress[^1].BytesTransferred);
            Assert.Equal(100, secondProgress[^1].Percent);

            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(receiveDir, "resume.bin")));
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
