using System.Runtime.InteropServices;
using DrishtiRemote.Platform.Windows.Win32;

namespace DrishtiRemote.Platform.Windows;

/// <summary>
/// Minimal Windows Service Control Manager host. The process must have been started by the
/// Service Control Manager with <c>--service</c>; otherwise <see cref="TryRun"/> returns false
/// with <see cref="ErrorFailedServiceControllerConnect"/>.
/// </summary>
public static class WindowsServiceHost
{
    public const int ErrorFailedServiceControllerConnect = ServiceNativeMethods.ErrorFailedServiceControllerConnect;

    private static readonly object Gate = new();
    private static ServiceNativeMethods.ServiceMainDelegate? _serviceMain;
    private static ServiceNativeMethods.ServiceControlHandlerEx? _controlHandler;
    private static string _serviceName = "DrishtiRemoteHost";
    private static Func<CancellationToken, Task>? _runAsync;
    private static CancellationTokenSource? _cts;
    private static ManualResetEventSlim? _stopEvent;
    private static Task? _workTask;
    private static IntPtr _statusHandle;
    private static uint _currentState;
    private static uint _checkPoint;
    private static volatile bool _workFailed;

    /// <summary>
    /// Runs the callback under the Service Control Manager until stop or shutdown. Returns false
    /// when the process was not launched as a Windows service (or registration failed).
    /// </summary>
    public static bool TryRun(string serviceName, Func<CancellationToken, Task> runAsync, out int errorCode)
    {
        ArgumentNullException.ThrowIfNull(runAsync);
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            throw new ArgumentException("A service name is required.", nameof(serviceName));
        }

        lock (Gate)
        {
            _serviceName = serviceName;
            _runAsync = runAsync;
            _serviceMain = ServiceMain;
            _controlHandler = ControlHandler;
            _workFailed = false;
            _currentState = ServiceNativeMethods.SERVICE_STOPPED;
            _checkPoint = 0;
            _statusHandle = IntPtr.Zero;
        }

        try
        {
            var table = new[]
            {
                new ServiceNativeMethods.SERVICE_TABLE_ENTRY
                {
                    lpServiceName = serviceName,
                    lpServiceProc = Marshal.GetFunctionPointerForDelegate(_serviceMain),
                },
                default,
            };

            if (!ServiceNativeMethods.StartServiceCtrlDispatcherW(table))
            {
                errorCode = Marshal.GetLastWin32Error();
                CleanupReferences();
                return false;
            }

            errorCode = 0;
            CleanupReferences();
            return true;
        }
        catch
        {
            CleanupReferences();
            throw;
        }
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        _statusHandle = ServiceNativeMethods.RegisterServiceCtrlHandlerExW(_serviceName, _controlHandler!, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            _stopEvent?.Set();
            return;
        }

        ReportStatus(ServiceNativeMethods.SERVICE_START_PENDING, ServiceNativeMethods.NO_ERROR, 0, 5000, resetCheckPoint: true);
        _cts = new CancellationTokenSource();
        _stopEvent = new ManualResetEventSlim(false);
        _workTask = Task.Run(async () =>
        {
            try
            {
                await _runAsync!(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                _workFailed = true;
            }
        });

        ReportStatus(ServiceNativeMethods.SERVICE_RUNNING, ServiceNativeMethods.NO_ERROR, 0, 0, resetCheckPoint: true);

        while (!_workTask.Wait(100))
        {
            if (_stopEvent.IsSet)
            {
                break;
            }
        }

        var stoppedByRequest = _stopEvent.IsSet;
        if (!stoppedByRequest)
        {
            _workFailed = true;
        }

        ReportStatus(ServiceNativeMethods.SERVICE_STOP_PENDING, ServiceNativeMethods.NO_ERROR, 0, 8000, resetCheckPoint: true);
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // ignored
        }

        try
        {
            _workTask.Wait(TimeSpan.FromSeconds(8));
        }
        catch
        {
            // ignored
        }

        var exitCode = _workFailed ? ServiceNativeMethods.ERROR_SERVICE_SPECIFIC_ERROR : ServiceNativeMethods.NO_ERROR;
        ReportStatus(ServiceNativeMethods.SERVICE_STOPPED, exitCode, _workFailed ? 1u : 0u, 0, resetCheckPoint: true);

        _cts.Dispose();
        _cts = null;
        _stopEvent.Dispose();
        _stopEvent = null;
        _workTask = null;
        _statusHandle = IntPtr.Zero;
    }

    private static uint ControlHandler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ServiceNativeMethods.SERVICE_CONTROL_STOP:
            case ServiceNativeMethods.SERVICE_CONTROL_SHUTDOWN:
                if (_statusHandle != IntPtr.Zero && _currentState == ServiceNativeMethods.SERVICE_RUNNING)
                {
                    ReportStatus(ServiceNativeMethods.SERVICE_STOP_PENDING, ServiceNativeMethods.NO_ERROR, 0, 8000, resetCheckPoint: true);
                }

                try
                {
                    _cts?.Cancel();
                }
                catch
                {
                    // ignored
                }

                try
                {
                    _stopEvent?.Set();
                }
                catch
                {
                    // ignored
                }

                return ServiceNativeMethods.NO_ERROR;

            case ServiceNativeMethods.SERVICE_CONTROL_INTERROGATE:
                return ServiceNativeMethods.NO_ERROR;

            default:
                return ServiceNativeMethods.ErrorCallNotImplemented;
        }
    }

    private static void ReportStatus(uint state, uint win32ExitCode, uint serviceSpecificExitCode, uint waitHint, bool resetCheckPoint)
    {
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        if (resetCheckPoint)
        {
            _checkPoint = 0;
        }
        else
        {
            _checkPoint++;
        }

        _currentState = state;
        var status = new ServiceNativeMethods.SERVICE_STATUS
        {
            dwServiceType = ServiceNativeMethods.SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = state == ServiceNativeMethods.SERVICE_RUNNING
                ? ServiceNativeMethods.SERVICE_ACCEPT_STOP | ServiceNativeMethods.SERVICE_ACCEPT_SHUTDOWN
                : 0,
            dwWin32ExitCode = win32ExitCode,
            dwServiceSpecificExitCode = serviceSpecificExitCode,
            dwCheckPoint = _checkPoint,
            dwWaitHint = waitHint,
        };
        ServiceNativeMethods.SetServiceStatus(_statusHandle, ref status);
    }

    private static void CleanupReferences()
    {
        lock (Gate)
        {
            _serviceMain = null;
            _controlHandler = null;
            _runAsync = null;
        }
    }
}
