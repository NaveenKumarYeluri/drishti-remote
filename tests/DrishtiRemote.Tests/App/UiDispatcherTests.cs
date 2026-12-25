using Avalonia.Threading;

namespace DrishtiRemote.Tests;

public class UiDispatcherTests
{
    [Fact]
    public async Task PostedCallback_RunsOnPumpThread()
    {
        TestUiDispatcher.WaitReady();

        var ran = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() => ran.TrySetResult(Environment.CurrentManagedThreadId));
        var pumpThreadId = await ran.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotEqual(Environment.CurrentManagedThreadId, pumpThreadId);
    }

    [Fact]
    public void DispatcherTimer_StartAndStopFromTestThread_DoesNotThrow()
    {
        TestUiDispatcher.WaitReady();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) => { };
        timer.Start();
        timer.Stop();
    }
}
