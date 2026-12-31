using System.Runtime.CompilerServices;
using Avalonia.Threading;

namespace DrishtiRemote.Tests;

/// <summary>
/// Runs a background Avalonia dispatcher loop for every test in this assembly. View models post
/// their receive-loop callbacks through <see cref="Dispatcher.UIThread"/>, which needs an owner
/// thread pumping jobs in headless test runs (normally the Avalonia UI loop). Test classes that
/// touch a view model call <see cref="WaitReady"/> first so the dispatcher is bound to the pump
/// thread rather than the test thread.
/// </summary>
internal static class TestUiDispatcher
{
    private static readonly ManualResetEventSlim Ready = new(false);
    private static Exception? _startupError;

    static TestUiDispatcher()
    {
        var pump = new Thread(PumpLoop)
        {
            IsBackground = true,
            Name = "DrishtiRemote test UI dispatcher",
        };
        // Start the thread without waiting: a module initializer must not block waiting for new
        // threads in this assembly, because those threads wait for module initialization too.
        pump.Start();
    }

    [ModuleInitializer]
    internal static void Initialize()
    {
        // Accessing the type runs its static constructor before any test runs.
    }

    /// <summary>Waits until the background dispatcher thread owns <see cref="Dispatcher.UIThread"/>.</summary>
    /// <summary>Runs a UI-thread action on the background dispatcher pump and waits for it to finish.</summary>
    public static void Invoke(Action action)
    {
        WaitReady();
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        using var completed = new ManualResetEventSlim(false);
        Exception? failure = null;
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                completed.Set();
            }
        });

        if (!completed.Wait(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("The test UI dispatcher did not run the action in time.");
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    public static void WaitReady()
    {
        if (!Ready.Wait(TimeSpan.FromSeconds(10)))
        {
            throw new InvalidOperationException("The test UI dispatcher did not start.");
        }

        if (_startupError is not null)
        {
            throw new InvalidOperationException("The test UI dispatcher failed to start.", _startupError);
        }
    }

    private static void PumpLoop()
    {
        try
        {
            // The first access on this thread binds Dispatcher.UIThread to the pump thread.
            var dispatcher = Dispatcher.UIThread;
            Ready.Set();
            while (true)
            {
                try
                {
                    dispatcher.RunJobs();
                }
                catch
                {
                    // A failing posted callback must not stop the pump for other tests.
                }

                Thread.Sleep(2);
            }
        }
        catch (Exception ex)
        {
            _startupError = ex;
            Ready.Set();
        }
    }
}
