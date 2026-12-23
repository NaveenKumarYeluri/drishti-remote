using System.Collections.Concurrent;
using System.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;

namespace DrishtiRemote.Tests.Services;

public class ClipboardSyncIntegrationTests
{
    private static byte[] Png(params byte[] tail) =>
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. tail];

    private static HostOptions BaseOptions(int port, string receiveDirectory) => new()
    {
        DeviceId = "123456789",
        DisplayName = "Clipboard Host",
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

    private static async Task<(HostService Host, FakeClipboard Clipboard)> StartHostAsync(HostOptions options)
    {
        var clipboard = new FakeClipboard { Text = "host-initial" };
        var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), clipboard);
        host.ConsentRequested += prompt => prompt.Allow();
        await host.StartAsync(options);
        await TestPorts.WaitUntilAsync(() => host.Status.DirectListening, what: "direct listener started");
        return (host, clipboard);
    }

    private static async Task<ControllerService> ConnectAsync(
        HostService host,
        int port,
        string receiveDirectory,
        bool viewOnly = false)
    {
        var controller = new ControllerService();
        controller.VideoFrameReceived += _ => { };
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "Clipboard Controller",
            ViewOnly = viewOnly,
            ReceivedFilesDirectory = receiveDirectory,
        });
        Assert.True(result.Success, result.ErrorMessage);
        return controller;
    }

    private static async Task<Guid> WaitForSessionAsync(HostService host)
    {
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "host session active");
        // Let the clipboard loop capture its initial snapshot before the test changes the local clipboard.
        await Task.Delay(800);
        return host.Status.Sessions[0].Id;
    }

    [Fact]
    public async Task DirectSession_ClipboardImageSyncsBothDirectionsWithoutEcho()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-clipboard-test-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        Directory.CreateDirectory(root);
        HostService? host = null;
        FakeClipboard clipboard = null!;

        try
        {
            var port = TestPorts.GetFreeTcpPort();
            (host, clipboard) = await StartHostAsync(BaseOptions(port, hostReceiveDir));

            var hostImages = new ConcurrentQueue<byte[]>();
            var controllerImages = new ConcurrentQueue<byte[]>();
            await using var controller = await ConnectAsync(host, port, controllerReceiveDir);
            controller.ClipboardImageReceived += png => controllerImages.Enqueue(png);
            await WaitForSessionAsync(host);

            var hostPng = Png(1, 2, 3);
            clipboard.ImagePng = hostPng;
            await TestPorts.WaitUntilAsync(() => controllerImages.Count == 1, 6000, "host clipboard image pushed");
            Assert.True(controllerImages.TryDequeue(out var receivedHostPng));
            Assert.Equal(hostPng, receivedHostPng);
            Assert.Null(clipboard.Text);

            var controllerPng = Png(4, 5, 6);
            Assert.True(await controller.SendClipboardImageAsync(controllerPng));
            await TestPorts.WaitUntilAsync(
                () => clipboard.ImagePng is { } png && png.SequenceEqual(controllerPng),
                what: "controller clipboard image applied on host");
            Assert.Null(clipboard.Text);

            Assert.False(await controller.SendClipboardImageAsync([1, 2, 3]));

            // The host must not echo the image it just applied from the controller.
            await Task.Delay(1600);
            Assert.Empty(controllerImages);
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best effort test cleanup.
            }
        }
    }

    [Fact]
    public async Task DirectSession_CopiedFilesSyncBothDirectionsAndUpdateRemoteClipboard()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-clipboard-test-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;
        FakeClipboard clipboard = null!;

        try
        {
            var alpha = Path.Combine(sourceDir, "alpha.txt");
            var beta = Path.Combine(sourceDir, "beta.bin");
            var alphaBytes = System.Text.Encoding.UTF8.GetBytes("alpha content");
            var betaBytes = new byte[70_000];
            new Random(321).NextBytes(betaBytes);
            await File.WriteAllBytesAsync(alpha, alphaBytes);
            await File.WriteAllBytesAsync(beta, betaBytes);

            var port = TestPorts.GetFreeTcpPort();
            (host, clipboard) = await StartHostAsync(BaseOptions(port, hostReceiveDir));

            var offers = new ConcurrentQueue<HostFileOffer>();
            var completions = new ConcurrentQueue<FileTransferResult>();
            var progress = new ConcurrentQueue<FileTransferProgress>();
            var receivedClipboardFiles = new ConcurrentQueue<IReadOnlyList<string>>();
            await using var controller = await ConnectAsync(host, port, controllerReceiveDir);
            controller.HostFileOffered += offer => offers.Enqueue(offer);
            controller.HostFileCompleted += result => completions.Enqueue(result);
            controller.HostFileProgress += p => progress.Enqueue(p);
            controller.ClipboardFilesReceived += files => receivedClipboardFiles.Enqueue(files);
            await WaitForSessionAsync(host);

            // Host copies two files; the controller receives both without a prompt and saves them.
            clipboard.Files = [alpha, beta];
            await TestPorts.WaitUntilAsync(() => receivedClipboardFiles.Count == 1, 8000, "host copied files synced");

            Assert.True(receivedClipboardFiles.TryDequeue(out var syncedPaths));
            Assert.NotNull(syncedPaths);
            Assert.Equal(2, syncedPaths!.Count);
            Assert.All(syncedPaths, p => Assert.StartsWith(Path.GetFullPath(controllerReceiveDir), Path.GetFullPath(p), StringComparison.OrdinalIgnoreCase));
            var savedByName = syncedPaths.ToDictionary(p => Path.GetFileName(p) ?? string.Empty, p => File.ReadAllBytes(p), StringComparer.OrdinalIgnoreCase);
            Assert.Equal(alphaBytes, savedByName["alpha.txt"]);
            Assert.Equal(betaBytes, savedByName["beta.bin"]);
            Assert.Empty(offers);
            Assert.Empty(completions);
            Assert.Empty(progress);

            // Controller sends copied files back using one clipboard batch; the host's clipboard becomes them.
            var gamma = Path.Combine(sourceDir, "gamma.txt");
            var delta = Path.Combine(sourceDir, "delta.bin");
            var gammaBytes = System.Text.Encoding.UTF8.GetBytes("gamma content");
            var deltaBytes = new byte[80_000];
            new Random(654).NextBytes(deltaBytes);
            await File.WriteAllBytesAsync(gamma, gammaBytes);
            await File.WriteAllBytesAsync(delta, deltaBytes);

            var invalidGroupResult = await controller.SendFileAsync(gamma, clipboardGroup: "not-a-guid", clipboardLast: true);
            Assert.False(invalidGroupResult.Success);
            Assert.Contains("group", invalidGroupResult.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var group = Guid.NewGuid().ToString("D");
            var first = await controller.SendFileAsync(gamma, clipboardGroup: group, clipboardLast: false);
            Assert.True(first.Success, first.ErrorMessage);
            var second = await controller.SendFileAsync(delta, clipboardGroup: group, clipboardLast: true);
            Assert.True(second.Success, second.ErrorMessage);

            var expectedHostRoot = Path.GetFullPath(hostReceiveDir) + Path.DirectorySeparatorChar;
            await TestPorts.WaitUntilAsync(
                () => clipboard.Files.Count == 2 &&
                      clipboard.Files.All(p => Path.GetFullPath(p).StartsWith(expectedHostRoot, StringComparison.OrdinalIgnoreCase)),
                what: "controller copied files applied on host clipboard");
            var hostPaths = clipboard.Files;
            Assert.All(hostPaths, p => Assert.StartsWith(expectedHostRoot, Path.GetFullPath(p), StringComparison.OrdinalIgnoreCase));
            var hostByName = hostPaths.ToDictionary(p => Path.GetFileName(p) ?? string.Empty, p => File.ReadAllBytes(p), StringComparer.OrdinalIgnoreCase);
            Assert.Equal(gammaBytes, hostByName["gamma.txt"]);
            Assert.Equal(deltaBytes, hostByName["delta.bin"]);
            Assert.Null(clipboard.ImagePng);
            Assert.Null(clipboard.Text);

            // The host must not echo the applied clipboard file list back to the controller.
            await Task.Delay(1600);
            Assert.Empty(receivedClipboardFiles);
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best effort test cleanup.
            }
        }
    }

    [Fact]
    public async Task DirectSession_ClipboardFileBatchEnforcesCountAndSizeLimits()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-clipboard-limits-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;

        try
        {
            var oversized = Path.Combine(sourceDir, "oversized.bin");
            using (var stream = new FileStream(oversized, FileMode.CreateNew, FileAccess.Write))
            {
                stream.SetLength(ClipboardRules.MaxFileBytes + 1);
            }

            var port = TestPorts.GetFreeTcpPort();
            (host, var clipboard) = await StartHostAsync(BaseOptions(port, hostReceiveDir));
            await using var controller = await ConnectAsync(host, port, controllerReceiveDir);
            await WaitForSessionAsync(host);

            var group = Guid.NewGuid().ToString("D");
            var tooBig = await controller.SendFileAsync(oversized, clipboardGroup: group, clipboardLast: true);
            Assert.False(tooBig.Success);
            Assert.Contains("larger than", tooBig.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var files = new List<string>();
            for (var i = 0; i < ClipboardRules.MaxFiles; i++)
            {
                var path = Path.Combine(sourceDir, $"small{i}.txt");
                await File.WriteAllTextAsync(path, $"file {i}");
                files.Add(path);
            }

            foreach (var file in files)
            {
                var result = await controller.SendFileAsync(file, clipboardGroup: group, clipboardLast: false);
                Assert.True(result.Success, result.ErrorMessage);
            }

            var extra = Path.Combine(sourceDir, "extra.txt");
            await File.WriteAllTextAsync(extra, "extra");
            var rejected = await controller.SendFileAsync(extra, clipboardGroup: group, clipboardLast: true);
            Assert.False(rejected.Success);
            Assert.Contains("at most", rejected.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("host-initial", clipboard.Text);
            Assert.Null(clipboard.ImagePng);
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best effort test cleanup.
            }
        }
    }

    [Fact]
    public async Task DirectViewOnlySession_BlocksImageAndClipboardFileSync()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-clipboard-viewonly-" + Guid.NewGuid().ToString("N"));
        var hostReceiveDir = Path.Combine(root, "host-received");
        var controllerReceiveDir = Path.Combine(root, "controller-received");
        var sourceDir = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDir);
        HostService? host = null;
        FakeClipboard clipboard = null!;

        try
        {
            var file = Path.Combine(sourceDir, "blocked.txt");
            await File.WriteAllTextAsync(file, "blocked");
            var png = Png(9, 8, 7);

            var port = TestPorts.GetFreeTcpPort();
            (host, clipboard) = await StartHostAsync(BaseOptions(port, hostReceiveDir));

            var controllerImages = new ConcurrentQueue<byte[]>();
            var controllerFiles = new ConcurrentQueue<IReadOnlyList<string>>();
            await using var controller = await ConnectAsync(host, port, controllerReceiveDir, viewOnly: true);
            controller.ClipboardImageReceived += image => controllerImages.Enqueue(image);
            controller.ClipboardFilesReceived += files => controllerFiles.Enqueue(files);
            await WaitForSessionAsync(host);

            Assert.False(await controller.SendClipboardImageAsync(png));
            var fileResult = await controller.SendFileAsync(file, clipboardGroup: Guid.NewGuid().ToString("D"), clipboardLast: true);
            Assert.False(fileResult.Success);
            Assert.Contains("view-only", fileResult.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            clipboard.ImagePng = png;
            clipboard.Files = [file];
            await Task.Delay(1600);
            Assert.Empty(controllerImages);
            Assert.Empty(controllerFiles);
            Assert.True(!Directory.Exists(hostReceiveDir) || Directory.GetFiles(hostReceiveDir, "*", SearchOption.AllDirectories).Length == 0);
            Assert.True(!Directory.Exists(controllerReceiveDir) || Directory.GetFiles(controllerReceiveDir, "*", SearchOption.AllDirectories).Length == 0);
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best effort test cleanup.
            }
        }
    }
}
