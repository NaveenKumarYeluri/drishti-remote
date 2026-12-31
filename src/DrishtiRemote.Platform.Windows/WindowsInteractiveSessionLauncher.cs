using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using DrishtiRemote.Platform.Windows.Win32;

namespace DrishtiRemote.Platform.Windows;

/// <summary>Enumerates active interactive Windows logon sessions (excluding session 0 and the logon screen).</summary>
public sealed class WindowsInteractiveSessionEnumerator : IInteractiveSessionEnumerator
{
    public IReadOnlyList<InteractiveSessionInfo> GetActiveSessions()
    {
        var sessions = new List<InteractiveSessionInfo>();
        if (!ServiceNativeMethods.WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buffer, out var count))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not enumerate Windows Terminal Services sessions.");
        }

        try
        {
            var size = Marshal.SizeOf<ServiceNativeMethods.WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<ServiceNativeMethods.WTS_SESSION_INFO>(
                    IntPtr.Add(buffer, i * size));
                var isActive = info.State == 0; // WTSActive
                if (!isActive || info.SessionId <= 0)
                {
                    continue;
                }

                var userName = QueryString(info.SessionId, ServiceNativeMethods.WTSUserName);
                if (string.IsNullOrWhiteSpace(userName))
                {
                    continue; // Logon screen or no user signed in.
                }

                sessions.Add(new InteractiveSessionInfo(
                    info.SessionId,
                    userName!,
                    info.pWinStationName ?? string.Empty,
                    true));
            }
        }
        finally
        {
            ServiceNativeMethods.WTSFreeMemory(buffer);
        }

        return sessions;
    }

    private static string? QueryString(int sessionId, int infoClass)
    {
        if (!ServiceNativeMethods.WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out var buffer, out var bytes))
        {
            return null;
        }

        try
        {
            if (buffer == IntPtr.Zero || bytes <= 2)
            {
                return string.Empty;
            }

            return Marshal.PtrToStringUni(buffer) ?? string.Empty;
        }
        finally
        {
            ServiceNativeMethods.WTSFreeMemory(buffer);
        }
    }
}

/// <summary>
/// Launches a helper process as the logged-in user in a specific interactive session using
/// <c>WTSQueryUserToken</c> and <c>CreateProcessAsUser</c>. Requires the service to run as
/// LocalSystem (or an account with the required token privileges).
/// </summary>
public sealed class WindowsInteractiveSessionLauncher : IInteractiveSessionLauncher
{
    public IInteractiveSessionProcess Launch(int sessionId, string commandLine, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            throw new ArgumentException("A command line is required.", nameof(commandLine));
        }

        if (!ServiceNativeMethods.WTSQueryUserToken(sessionId, out var userToken))
        {
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                $"Could not query the user token for session {sessionId}. The service must run as LocalSystem.");
        }

        try
        {
            if (!ServiceNativeMethods.DuplicateTokenEx(
                    userToken,
                    ServiceNativeMethods.TOKEN_ALL_ACCESS,
                    IntPtr.Zero,
                    ServiceNativeMethods.SecurityImpersonation,
                    ServiceNativeMethods.TokenPrimary,
                    out var primaryToken))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not duplicate the user token.");
            }

            try
            {
                var environment = IntPtr.Zero;
                if (!ServiceNativeMethods.CreateEnvironmentBlock(out environment, primaryToken, false))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the user environment block.");
                }

                try
                {
                    var startup = new ServiceNativeMethods.STARTUPINFO
                    {
                        cb = Marshal.SizeOf<ServiceNativeMethods.STARTUPINFO>(),
                        lpDesktop = @"winsta0\default",
                    };

                    var commandLineBuffer = new StringBuilder(commandLine);
                    if (!ServiceNativeMethods.CreateProcessAsUserW(
                            primaryToken,
                            null,
                            commandLineBuffer,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            false,
                            ServiceNativeMethods.CREATE_UNICODE_ENVIRONMENT,
                            environment,
                            string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                            ref startup,
                            out var processInfo))
                    {
                        throw new Win32Exception(
                            Marshal.GetLastWin32Error(),
                            $"Could not start the interactive host in session {sessionId}.");
                    }

                    ServiceNativeMethods.CloseHandle(processInfo.hThread);
                    return new WindowsInteractiveSessionProcess(
                        processInfo.hProcess,
                        unchecked((int)processInfo.dwProcessId),
                        sessionId);
                }
                finally
                {
                    ServiceNativeMethods.DestroyEnvironmentBlock(environment);
                }
            }
            finally
            {
                ServiceNativeMethods.CloseHandle(primaryToken);
            }
        }
        finally
        {
            ServiceNativeMethods.CloseHandle(userToken);
        }
    }

    private sealed class WindowsInteractiveSessionProcess : IInteractiveSessionProcess
    {
        private IntPtr _handle;

        public WindowsInteractiveSessionProcess(IntPtr handle, int processId, int sessionId)
        {
            _handle = handle;
            ProcessId = processId;
            SessionId = sessionId;
        }

        public int ProcessId { get; }

        public int SessionId { get; }

        public bool HasExited
        {
            get
            {
                var handle = _handle;
                if (handle == IntPtr.Zero)
                {
                    return true;
                }

                var wait = ServiceNativeMethods.WaitForSingleObject(handle, 0);
                return wait == ServiceNativeMethods.WAIT_OBJECT_0;
            }
        }

        public int ExitCode
        {
            get
            {
                var handle = _handle;
                if (handle == IntPtr.Zero || !ServiceNativeMethods.GetExitCodeProcess(handle, out var code))
                {
                    return 0;
                }

                return unchecked((int)code);
            }
        }

        public void Terminate()
        {
            var handle = _handle;
            if (handle != IntPtr.Zero)
            {
                ServiceNativeMethods.TerminateProcess(handle, 1);
            }
        }

        public void Dispose()
        {
            var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (handle != IntPtr.Zero)
            {
                ServiceNativeMethods.CloseHandle(handle);
            }
        }
    }
}
