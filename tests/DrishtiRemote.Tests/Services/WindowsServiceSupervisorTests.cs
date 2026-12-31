using DrishtiRemote.App.Services;
using DrishtiRemote.Platform.Windows;

namespace DrishtiRemote.Tests.Services;

public class WindowsServiceSupervisorTests
{
    private sealed class FakeEnumerator : IInteractiveSessionEnumerator
    {
        public List<InteractiveSessionInfo> Sessions { get; set; } = [];

        public IReadOnlyList<InteractiveSessionInfo> GetActiveSessions() => Sessions;
    }

    private sealed class FakeProcess : IInteractiveSessionProcess
    {
        public int ProcessId { get; init; }
        public bool Exited { get; set; }
        public int ExitCodeValue { get; set; }
        public bool Terminated { get; private set; }
        public bool Disposed { get; private set; }
        public bool HasExited => Exited;
        public int ExitCode => ExitCodeValue;

        public void Terminate()
        {
            Terminated = true;
            Exited = true;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeLauncher : IInteractiveSessionLauncher
    {
        public List<(int SessionId, string CommandLine, string WorkingDirectory)> Calls { get; } = [];
        public List<FakeProcess> Processes { get; } = [];
        public int FailuresRemaining { get; set; }

        public IInteractiveSessionProcess Launch(int sessionId, string commandLine, string workingDirectory)
        {
            Calls.Add((sessionId, commandLine, workingDirectory));
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new InvalidOperationException("Simulated launch failure.");
            }

            var process = new FakeProcess { ProcessId = 500 + Processes.Count };
            Processes.Add(process);
            return process;
        }
    }

    [Fact]
    public void RunOnce_LaunchesOnlyActiveUserSessionsAndRestartsWithBackoff()
    {
        var enumerator = new FakeEnumerator
        {
            Sessions =
            [
                new InteractiveSessionInfo(1, "Alice", "Console", true),
                new InteractiveSessionInfo(2, "", "Console", true),
                new InteractiveSessionInfo(0, "SYSTEM", "Services", true),
                new InteractiveSessionInfo(3, "Bob", "RDP-Tcp#1", false),
            ],
        };
        var launcher = new FakeLauncher();
        var now = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var logs = new List<string>();
        using var supervisor = new InteractiveSessionSupervisor(
            enumerator,
            launcher,
            id => $"DrishtiRemote.exe --host --parent-pid {id}",
            @"C:\Apps\DrishtiRemote",
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(20),
            logs.Add,
            () => now);

        supervisor.RunOnce();

        var call = Assert.Single(launcher.Calls);
        Assert.Equal(1, call.SessionId);
        Assert.Equal("DrishtiRemote.exe --host --parent-pid 1", call.CommandLine);
        Assert.Equal(@"C:\Apps\DrishtiRemote", call.WorkingDirectory);
        Assert.Equal(1, supervisor.TrackedSessionCount);
        Assert.Equal(1, supervisor.ActiveHelperCount);
        var first = Assert.Single(launcher.Processes);

        // A live helper is not launched twice.
        supervisor.RunOnce();
        Assert.Single(launcher.Calls);

        // Exit schedules a 5 s backoff before relaunch.
        first.Exited = true;
        first.ExitCodeValue = 7;
        supervisor.RunOnce();
        Assert.Single(launcher.Calls);
        Assert.Contains(logs, entry => entry.Contains("exited") && entry.Contains("restarting in 5s"));
        Assert.True(first.Disposed);

        now += TimeSpan.FromSeconds(4);
        supervisor.RunOnce();
        Assert.Single(launcher.Calls);

        now += TimeSpan.FromSeconds(2);
        supervisor.RunOnce();
        Assert.Equal(2, launcher.Calls.Count);
        var second = launcher.Processes[1];

        // A second quick exit doubles the delay to 10 s.
        second.Exited = true;
        supervisor.RunOnce();
        Assert.Equal(2, launcher.Calls.Count);
        Assert.Contains(logs, entry => entry.Contains("restarting in 10s"));

        now += TimeSpan.FromSeconds(9);
        supervisor.RunOnce();
        Assert.Equal(2, launcher.Calls.Count);

        now += TimeSpan.FromSeconds(2);
        supervisor.RunOnce();
        Assert.Equal(3, launcher.Calls.Count);

        supervisor.StopAll();
        Assert.Equal(0, supervisor.TrackedSessionCount);
        Assert.Equal(0, supervisor.ActiveHelperCount);
        Assert.True(launcher.Processes[2].Terminated);
        Assert.True(launcher.Processes[2].Disposed);
    }

    [Fact]
    public void RunOnce_StopsHelperWhenSessionEndsOrUserChanges()
    {
        var enumerator = new FakeEnumerator
        {
            Sessions = [new InteractiveSessionInfo(4, "Carol", "Console", true)],
        };
        var launcher = new FakeLauncher();
        var logs = new List<string>();
        using var supervisor = new InteractiveSessionSupervisor(
            enumerator,
            launcher,
            _ => "helper",
            @"C:\Apps",
            log: logs.Add);

        supervisor.RunOnce();
        var process = Assert.Single(launcher.Processes);
        Assert.False(process.Terminated);

        // Different user in the same session id replaces the helper.
        enumerator.Sessions = [new InteractiveSessionInfo(4, "Dave", "Console", true)];
        supervisor.RunOnce();
        Assert.True(process.Terminated);
        Assert.True(process.Disposed);
        Assert.Equal(2, launcher.Calls.Count);

        // Session disappearing (logoff/lock) stops the remaining helper.
        enumerator.Sessions = [];
        supervisor.RunOnce();
        Assert.True(launcher.Processes[1].Terminated);
        Assert.Equal(0, supervisor.TrackedSessionCount);
        Assert.Contains(logs, entry => entry.Contains("session ended"));
    }

    [Fact]
    public void RunOnce_LaunchFailureBacksOffAndRetries()
    {
        var enumerator = new FakeEnumerator
        {
            Sessions = [new InteractiveSessionInfo(1, "Alice", "Console", true)],
        };
        var launcher = new FakeLauncher { FailuresRemaining = 1 };
        var now = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var logs = new List<string>();
        using var supervisor = new InteractiveSessionSupervisor(
            enumerator,
            launcher,
            _ => "helper",
            @"C:\Apps",
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(20),
            logs.Add,
            () => now);

        supervisor.RunOnce();
        Assert.Single(launcher.Calls);
        Assert.Empty(launcher.Processes);
        Assert.Equal(0, supervisor.ActiveHelperCount);
        Assert.Contains(logs, entry => entry.Contains("Could not launch") && entry.Contains("Retrying in 5s"));

        now += TimeSpan.FromSeconds(4);
        supervisor.RunOnce();
        Assert.Single(launcher.Calls);

        now += TimeSpan.FromSeconds(2);
        supervisor.RunOnce();
        Assert.Equal(2, launcher.Calls.Count);
        Assert.Single(launcher.Processes);
        Assert.Equal(1, supervisor.ActiveHelperCount);
    }

    [Fact]
    public void ServiceCommandLine_BuildsQuotedExecutableAndDotnetInvocations()
    {
        var exe = ServiceCommandLine.BuildHostHelper(
            @"C:\Program Files\Drishti Remote\DrishtiRemote.exe",
            null,
            4242);
        Assert.Equal("\"C:\\Program Files\\Drishti Remote\\DrishtiRemote.exe\" --host --parent-pid 4242", exe);

        var dotnet = ServiceCommandLine.BuildHostHelper(
            @"C:\Program Files\dotnet\dotnet.exe",
            @"C:\My Apps\Drishti Remote\DrishtiRemote.dll",
            42,
            @"C:\Users\Test User\AppData\Roaming\DrishtiRemote",
            @"C:\Logs\Drishti Remote");
        Assert.Equal(
            "\"C:\\Program Files\\dotnet\\dotnet.exe\" \"C:\\My Apps\\Drishti Remote\\DrishtiRemote.dll\" --host --parent-pid 42 " +
            "--settings-directory \"C:\\Users\\Test User\\AppData\\Roaming\\DrishtiRemote\" --log-directory \"C:\\Logs\\Drishti Remote\"",
            dotnet);

        Assert.Equal("simple", ServiceCommandLine.Quote("simple"));
        Assert.Equal("\"\"", ServiceCommandLine.Quote(string.Empty));
        Assert.Equal("\"say \\\"hi\\\"\"", ServiceCommandLine.Quote("say \"hi\""));
    }

    [Fact]
    public void WindowsServiceHost_WhenNotLaunchedByScm_ReturnsFailedControllerConnect()
    {
        static (bool Started, int Error) Run()
        {
            var started = WindowsServiceHost.TryRun("DrishtiRemoteTestService", _ => Task.CompletedTask, out var error);
            return (started, error);
        }

        var task = Task.Run(Run);
        Assert.True(task.Wait(TimeSpan.FromSeconds(3)), "StartServiceCtrlDispatcher should return immediately outside the SCM.");
        var (started, error) = task.Result;
        Assert.False(started);
        Assert.Equal(WindowsServiceHost.ErrorFailedServiceControllerConnect, error);
    }
}
