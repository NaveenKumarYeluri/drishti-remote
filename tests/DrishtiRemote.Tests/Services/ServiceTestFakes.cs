using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Tests.Services;

public sealed class FakeScreenCapture : IScreenCapture
{
    public DisplayInfo[] Displays { get; set; } =
    [
        new DisplayInfo { Index = 0, Name = "DISPLAY1", X = 0, Y = 0, Width = 320, Height = 180, Primary = true },
    ];

    public byte[] Jpeg { get; set; } = [0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9];

    public long FrameHash { get; set; } = 1;

    public int CaptureCount => Volatile.Read(ref _captureCount);

    public int LastQuality;

    public double LastScale;

    private int _captureCount;

    public IReadOnlyList<DisplayInfo> GetDisplays() => Displays;

    public CapturedScreen? Capture(DisplayInfo display, int jpegQuality, double scale, bool includeCursor = true)
    {
        Interlocked.Increment(ref _captureCount);
        LastQuality = jpegQuality;
        LastScale = scale;
        return new CapturedScreen
        {
            Width = Math.Max(1, (int)Math.Round(display.Width * scale)),
            Height = Math.Max(1, (int)Math.Round(display.Height * scale)),
            X = display.X,
            Y = display.Y,
            Jpeg = Jpeg,
            FrameHash = FrameHash,
        };
    }

    public void Dispose()
    {
    }
}

public abstract record InputCall;

public sealed record MouseMoveCall(double Nx, double Ny, DisplayInfo Display) : InputCall;

public sealed record MouseButtonCall(string Button, bool Down, double Nx, double Ny, DisplayInfo Display) : InputCall;

public sealed record MouseWheelCall(int Delta) : InputCall;

public sealed record KeyCall(int VirtualKey, bool Down, bool Extended) : InputCall;

public sealed record TextCall(string Text) : InputCall;

public sealed class FakeInputSink : IInputSink
{
    public ConcurrentQueue<InputCall> Calls { get; } = new();

    public void MouseMove(double nx, double ny, DisplayInfo display) => Calls.Enqueue(new MouseMoveCall(nx, ny, display));

    public void MouseButton(string button, bool down, double nx, double ny, DisplayInfo display) =>
        Calls.Enqueue(new MouseButtonCall(button, down, nx, ny, display));

    public void MouseWheel(int delta) => Calls.Enqueue(new MouseWheelCall(delta));

    public void Key(int virtualKey, bool down, bool extended = false) => Calls.Enqueue(new KeyCall(virtualKey, down, extended));

    public void Text(string text) => Calls.Enqueue(new TextCall(text));
}

public sealed class FakeClipboard : IClipboardAccess
{
    public volatile string? Text;

    public string? GetText() => Text;

    public bool SetText(string value)
    {
        Text = value;
        return true;
    }
}

public static class TestPorts
{
    public static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 6000, string? what = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                if (condition())
                {
                    return;
                }
            }
            catch
            {
                // Retry until the timeout; the condition may observe collections mid-update.
            }

            await Task.Delay(25);
        }

        Xunit.Assert.Fail($"Condition was not met within {timeoutMs} ms{(what is null ? "." : ": " + what)}");
    }
}
