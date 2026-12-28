using System.Net;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Tests.Services;
using SkiaSharp;

namespace DrishtiRemote.Tests.App;

/// <summary>Shared setup for headless view-model tests: temp folders, valid JPEGs, and real loopback sessions.</summary>
internal static class ViewModelTestHarness
{
    public static byte[] ValidJpeg(int width = 16, int height = 12)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.CornflowerBlue);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 80);
        return data.ToArray();
    }

    public static string NewTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"drishti-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void TryDelete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort test cleanup.
        }
    }

    public static async Task<byte[]> WriteFileAsync(string path, int size, int seed = 1)
    {
        var bytes = new byte[size];
        var random = new Random(seed);
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)random.Next(256);
        }

        await File.WriteAllBytesAsync(path, bytes);
        return bytes;
    }

    public static HostOptions DirectHostOptions(
        int port,
        string? receiveDirectory = null,
        string displayName = "Test Host",
        string deviceId = "123456789",
        bool allowIncoming = true,
        bool shareAudio = false) => new()
    {
        DeviceId = deviceId,
        DisplayName = displayName,
        ListenAddress = IPAddress.Loopback,
        DirectPort = port,
        EnableRelay = false,
        EnableLanDiscovery = false,
        EnableDirectListener = true,
        AllowIncoming = allowIncoming,
        AllowAttended = true,
        ShareAudio = shareAudio,
        DefaultJpegQuality = 72,
        DefaultMaxFps = 10,
        DefaultScale = 1.0,
        ApprovalTimeout = TimeSpan.FromSeconds(5),
        CodeRotationInterval = TimeSpan.FromMinutes(10),
        ReceivedFilesDirectory = receiveDirectory,
    };

    public static async Task<HostService> StartHostAsync(
        HostOptions options,
        FakeClipboard? clipboard = null,
        FakeScreenCapture? capture = null,
        FakeInputSink? input = null,
        Action<ConsentPrompt>? onConsent = null,
        Func<IAudioCapture?>? audioFactory = null)
    {
        var host = new HostService(
            capture ?? new FakeScreenCapture(),
            input ?? new FakeInputSink(),
            clipboard ?? new FakeClipboard(),
            audioFactory);
        host.ConsentRequested += onConsent ?? (prompt => prompt.Allow());
        host.FileOfferRequested += prompt => prompt.Accept();
        await host.StartAsync(options);
        await TestPorts.WaitUntilAsync(() => host.Status.DirectListening, what: "direct listener started");
        return host;
    }

    public static async Task<ControllerService> ConnectDirectAsync(
        HostService host,
        int port,
        string controllerName,
        string? receiveDirectory = null,
        bool viewOnly = false,
        Action<ControllerService>? configure = null)
    {
        var controller = new ControllerService();
        // Keep a frame subscriber attached so the video pump behaves like a viewer before ViewerViewModel attaches.
        controller.VideoFrameReceived += _ => { };
        configure?.Invoke(controller);
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = controllerName,
            ViewOnly = viewOnly,
            ReceivedFilesDirectory = receiveDirectory,
        });
        Assert.True(result.Success, result.ErrorMessage ?? result.ErrorCode);
        await TestPorts.WaitUntilAsync(
            () => host.Status.Sessions.Any(s => s.ControllerName == controllerName),
            what: $"host session for {controllerName}");
        return controller;
    }

    public static async Task<Guid> WaitForSessionAsync(HostService host, string controllerName)
    {
        await TestPorts.WaitUntilAsync(
            () => host.Status.Sessions.Any(s => s.ControllerName == controllerName),
            what: $"host session for {controllerName}");
        return host.Status.Sessions.First(s => s.ControllerName == controllerName).Id;
    }

    public static async Task RunAsync(AsyncRelayCommand command, object? parameter = null)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EventArgs e)
        {
            if (!command.IsRunning)
            {
                finished.TrySetResult();
            }
        }

        command.CanExecuteChanged += OnChanged;
        try
        {
            command.Execute(parameter);
            if (!command.IsRunning)
            {
                return;
            }

            await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            command.CanExecuteChanged -= OnChanged;
        }
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 8000, string? what = null)
    {
        await TestPorts.WaitUntilAsync(condition, timeoutMs, what);
    }
}
