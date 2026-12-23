using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Tests.Services;

namespace DrishtiRemote.Tests.App;

public class LocalRelayTests
{
    private static readonly DotnetRuntimeHost FakeRuntime = new("C:\\fake\\dotnet.exe", "11.0.1", "11.0.1");

    private static LocalRelayStatus ReadyStoppedStatus() => new()
    {
        State = LocalRelayState.Stopped,
        RuntimeAvailable = true,
        RuntimeDetail = FakeRuntime.Detail,
        ServerAvailable = true,
        ServerAssemblyPath = "DrishtiRemote.Server.dll",
        HostPath = FakeRuntime.HostPath,
        Port = 47800,
        RelayUrl = "ws://127.0.0.1:47800",
    };

    private static async Task RunAsync(AsyncRelayCommand command, object? parameter = null)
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

            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            command.CanExecuteChanged -= OnChanged;
        }
    }

    // ---------- Runtime probe parsing ----------

    [Fact]
    public void RuntimeProbe_ParsesRequiredFrameworks()
    {
        const string output = """
            Microsoft.AspNetCore.App 10.0.16 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]
            Microsoft.NETCore.App 10.0.16 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]
            Microsoft.AspNetCore.App 11.0.1 [C:\Users\Test\.dotnet\shared\Microsoft.AspNetCore.App]
            Microsoft.NETCore.App 11.0.2 [C:\Users\Test\.dotnet\shared\Microsoft.NETCore.App]
            Microsoft.NETCore.App 11.0.1 [C:\Users\Test\.dotnet\shared\Microsoft.NETCore.App]
            Microsoft.WindowsDesktop.App 11.0.1 [C:\Users\Test\.dotnet\shared\Microsoft.WindowsDesktop.App]
            """;

        Assert.True(DotnetRuntimeProbe.TryParseListRuntimes(output, "C:\\fake\\dotnet.exe", out var host));
        Assert.NotNull(host);
        Assert.Equal("C:\\fake\\dotnet.exe", host!.HostPath);
        Assert.Equal("11.0.2", host.NetCoreVersion);
        Assert.Equal("11.0.1", host.AspNetCoreVersion);
        Assert.Contains("ASP.NET Core 11.0.1", host.Detail);
    }

    [Fact]
    public void RuntimeProbe_RejectsHostMissingNetCore11()
    {
        const string output = """
            Microsoft.AspNetCore.App 11.0.1 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]
            Microsoft.NETCore.App 10.0.16 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]
            Microsoft.WindowsDesktop.App 10.0.16 [C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App]
            """;

        Assert.False(DotnetRuntimeProbe.TryParseListRuntimes(output, "C:\\fake\\dotnet.exe", out var host));
        Assert.Null(host);
    }

    [Fact]
    public void RuntimeProbe_RejectsHostMissingAspNetCore11()
    {
        const string output = """
            Microsoft.AspNetCore.App 10.0.16 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]
            Microsoft.NETCore.App 11.0.1 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]
            """;

        Assert.False(DotnetRuntimeProbe.TryParseListRuntimes(output, "C:\\fake\\dotnet.exe", out _));
        Assert.False(DotnetRuntimeProbe.TryParseListRuntimes("", "C:\\fake\\dotnet.exe", out _));
        Assert.False(DotnetRuntimeProbe.TryParseListRuntimes(null, "C:\\fake\\dotnet.exe", out _));
    }

    // ---------- Server locator ----------

    [Fact]
    public void RelayServerLocator_PrefersPackagedRelayFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "DrishtiRemoteTests", Guid.NewGuid().ToString("N"));
        try
        {
            var app = Path.Combine(root, "app");
            var packaged = Path.Combine(app, "relay", RelayServerLocator.ServerAssemblyFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(packaged)!);
            File.WriteAllText(packaged, "stub");

            Assert.Equal(packaged, RelayServerLocator.FindFrom(app));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RelayServerLocator_FindsDevServerOutputFromAppOutputDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "DrishtiRemoteTests", Guid.NewGuid().ToString("N"));
        try
        {
            var appOutput = Path.Combine(root, "src", "DrishtiRemote.App", "bin", "Debug", "net11.0-windows");
            var serverOutput = Path.Combine(root, "src", "DrishtiRemote.Server", "bin", "Debug", "net11.0");
            Directory.CreateDirectory(appOutput);
            Directory.CreateDirectory(serverOutput);
            var serverDll = Path.Combine(serverOutput, RelayServerLocator.ServerAssemblyFileName);
            File.WriteAllText(serverDll, "stub");

            Assert.Equal(serverDll, RelayServerLocator.FindFrom(appOutput));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---------- Endpoint parsing ----------

    [Theory]
    [InlineData("ws://127.0.0.1:47800", 47800, "ws://127.0.0.1:47800")]
    [InlineData("ws://127.0.0.1:47800/", 47800, "ws://127.0.0.1:47800")]
    [InlineData("http://127.0.0.1:47800", 47800, "ws://127.0.0.1:47800")]
    [InlineData("  ws://10.171.247.202:49000  ", 49000, "ws://10.171.247.202:49000")]
    public void RelayUrl_AcceptsPlainWebSocketRootUrls(string input, int expectedPort, string expectedUrl)
    {
        Assert.True(LocalRelayService.TryParseLocalRelayUrl(input, out var port, out var url, out var problem));
        Assert.Equal(expectedPort, port);
        Assert.Equal(expectedUrl, url);
        Assert.Equal(string.Empty, problem);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://127.0.0.1:47800")]
    public void RelayUrl_RejectsMalformedOrUnsupportedSchemes(string input)
    {
        Assert.False(LocalRelayService.TryParseLocalRelayUrl(input, out _, out _, out var problem));
        Assert.NotEmpty(problem);
    }

    [Fact]
    public void RelayUrl_RejectsTlsAndCustomPathsForLocalRelay()
    {
        Assert.False(LocalRelayService.TryParseLocalRelayUrl("wss://relay.example.com", out _, out _, out var tlsProblem));
        Assert.Contains("ws://", tlsProblem);

        Assert.False(LocalRelayService.TryParseLocalRelayUrl("ws://127.0.0.1:47800/custom", out _, out _, out var pathProblem));
        Assert.Contains("root path", pathProblem);
    }

    // ---------- Service availability gates ----------

    [Fact]
    public async Task Service_MissingRuntime_DisablesControlsAndRefusesStart()
    {
        var starts = 0;
        using var service = new LocalRelayService(
            () => "ws://127.0.0.1:47800",
            runtimeProbe: () => null,
            serverLocator: () => null,
            processStarter: _ =>
            {
                starts++;
                return null;
            });

        service.RefreshAvailability();
        var status = service.Current;

        Assert.Equal(LocalRelayState.Unavailable, status.State);
        Assert.False(status.RuntimeAvailable);
        Assert.False(status.CanStart);
        Assert.False(status.CanPause);
        Assert.False(status.CanStop);
        Assert.False(status.CanClose);
        Assert.Contains(".NET 11", status.Message);

        Assert.False(await service.StartAsync());
        Assert.Equal(0, starts);
        Assert.Equal(LocalRelayState.Unavailable, service.Current.State);
    }

    [Fact]
    public async Task Service_MissingServerFiles_DisablesStart()
    {
        var starts = 0;
        using var service = new LocalRelayService(
            () => "ws://127.0.0.1:47800",
            runtimeProbe: () => FakeRuntime,
            serverLocator: () => null,
            processStarter: _ =>
            {
                starts++;
                return null;
            });

        service.RefreshAvailability();
        var status = service.Current;

        Assert.Equal(LocalRelayState.Unavailable, status.State);
        Assert.True(status.RuntimeAvailable);
        Assert.False(status.ServerAvailable);
        Assert.False(status.CanStart);
        Assert.Contains("DrishtiRemote.Server.dll", status.Message);

        Assert.False(await service.StartAsync());
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task Service_InvalidOrNonLocalRelayUrl_DisablesStartUntilUrlIsValid()
    {
        var root = Path.Combine(Path.GetTempPath(), "DrishtiRemoteTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var serverFile = Path.Combine(root, RelayServerLocator.ServerAssemblyFileName);
        File.WriteAllText(serverFile, "stub");

        try
        {
            var url = "wss://relay.example.com";
            var starts = 0;
            using var service = new LocalRelayService(
                () => url,
                runtimeProbe: () => FakeRuntime,
                serverLocator: () => serverFile,
                processStarter: _ =>
                {
                    starts++;
                    return null;
                });

            service.RefreshAvailability();
            Assert.Equal(LocalRelayState.Stopped, service.Current.State);
            Assert.True(service.Current.RuntimeAvailable);
            Assert.True(service.Current.ServerAvailable);
            Assert.False(service.Current.CanStart);
            Assert.Contains("plain WebSocket", service.Current.UrlProblem);
            Assert.False(await service.StartAsync());
            Assert.Equal(0, starts);

            url = "ws://127.0.0.1:47800";
            service.RefreshAvailability();
            Assert.True(service.Current.CanStart);
            Assert.Equal(47800, service.Current.Port);
            Assert.Equal(string.Empty, service.Current.UrlProblem);

            url = "ws://127.0.0.1:47800/custom";
            service.RefreshAvailability();
            Assert.False(service.Current.CanStart);
            Assert.Contains("root path", service.Current.UrlProblem);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---------- View model ----------

    [Fact]
    public void ViewModel_MissingRuntime_DisablesButtonsAndExplainsRequirement()
    {
        var fake = new FakeRelayService
        {
            Current = new LocalRelayStatus
            {
                State = LocalRelayState.Unavailable,
                RuntimeAvailable = false,
                RuntimeDetail = DotnetRuntimeProbe.MissingRuntimeDetail,
                Message = DotnetRuntimeProbe.MissingRuntimeDetail,
            },
        };
        using var vm = new LocalRelayViewModel(fake, action => action());

        Assert.False(vm.RuntimeAvailable);
        Assert.True(vm.ShowRuntimeMissing);
        Assert.False(vm.ShowServerMissing);
        Assert.True(vm.HasProblem);
        Assert.Contains(".NET 11", vm.ProblemText);
        Assert.Contains("missing", vm.RuntimeText);
        Assert.Equal("Unavailable", vm.StateText);
        Assert.True(vm.IsChipError);
        Assert.False(vm.StartCommand.CanExecute(null));
        Assert.False(vm.PauseCommand.CanExecute(null));
        Assert.False(vm.StopCommand.CanExecute(null));
        Assert.False(vm.CloseCommand.CanExecute(null));
        Assert.True(vm.RefreshCommand.CanExecute(null));
        Assert.False(vm.HasDetail);
    }

    [Fact]
    public async Task ViewModel_StartPauseResumeStop_UpdatesCommandsAndLabels()
    {
        var ready = ReadyStoppedStatus();
        var fake = new FakeRelayService { Current = ready };
        fake.OnStart = status => status with
        {
            State = LocalRelayState.Running,
            ProcessId = 4321,
            Message = "The local relay is running on port 47800 and accepting connections.",
        };
        fake.OnTogglePause = status => status.IsPaused
            ? status with { State = LocalRelayState.Running, Message = "The local relay is running on port 47800 and accepting connections." }
            : status with { State = LocalRelayState.Paused, Message = "The local relay is paused on port 47800." };
        fake.OnStop = status => status with { State = LocalRelayState.Stopped, ProcessId = null, Message = "Local relay stopped. Port 47800 is free." };

        using var vm = new LocalRelayViewModel(fake, action => action());

        Assert.True(vm.CanStart);
        Assert.True(vm.StartCommand.CanExecute(null));
        Assert.False(vm.PauseCommand.CanExecute(null));
        Assert.False(vm.StopCommand.CanExecute(null));
        Assert.False(vm.CloseCommand.CanExecute(null));
        Assert.Equal("Stopped", vm.StateText);
        Assert.Contains("47800", vm.DetailText);

        await RunAsync(vm.StartCommand);
        Assert.Equal(1, fake.StartCount);
        Assert.Equal("Running", vm.StateText);
        Assert.True(vm.IsChipOnline);
        Assert.Contains("Runtime ready", vm.RuntimeText);
        Assert.True(vm.CanPause);
        Assert.True(vm.CanStop);
        Assert.True(vm.CanClose);
        Assert.False(vm.CanStart);
        Assert.Equal("Pause", vm.PauseButtonText);
        Assert.Contains("accepting connections", vm.DetailText);

        await RunAsync(vm.PauseCommand);
        Assert.Equal(1, fake.PauseCount);
        Assert.Equal("Paused", vm.StateText);
        Assert.Equal("Resume", vm.PauseButtonText);
        Assert.True(vm.IsChipWarn);
        Assert.False(vm.IsChipOnline);
        Assert.True(vm.CanPause);
        Assert.True(vm.CanStop);
        Assert.True(vm.CanClose);

        await RunAsync(vm.PauseCommand);
        Assert.Equal(2, fake.PauseCount);
        Assert.Equal("Running", vm.StateText);
        Assert.Equal("Pause", vm.PauseButtonText);

        await RunAsync(vm.StopCommand);
        Assert.Equal(1, fake.StopCount);
        Assert.Equal("Stopped", vm.StateText);
        Assert.True(vm.CanStart);
        Assert.True(vm.StartCommand.CanExecute(null));
        Assert.False(vm.PauseCommand.CanExecute(null));
        Assert.False(vm.StopCommand.CanExecute(null));
        Assert.False(vm.CloseCommand.CanExecute(null));
        Assert.False(vm.IsChipOnline);
        Assert.Contains("stopped", vm.DetailText);
    }

    [Fact]
    public async Task ViewModel_CloseAndFailureStates_UpdateStatus()
    {
        var fake = new FakeRelayService { Current = ReadyStoppedStatus() };
        fake.OnStart = status => status with
        {
            State = LocalRelayState.Faulted,
            IsError = true,
            Message = "Port 47800 is already in use.",
        };

        using var vm = new LocalRelayViewModel(fake, action => action());
        await RunAsync(vm.StartCommand);

        Assert.Equal("Error", vm.StateText);
        Assert.True(vm.IsChipError);
        Assert.True(vm.IsStatusError);
        Assert.Contains("already in use", vm.DetailText);
        Assert.True(vm.CanStart);

        fake.Current = ReadyStoppedStatus() with { State = LocalRelayState.Running, ProcessId = 99 };
        fake.RaiseChanged();
        Assert.True(vm.CanClose);

        fake.OnClose = status => status with
        {
            State = LocalRelayState.Stopped,
            ProcessId = null,
            Message = "Local relay closed and active sessions were disconnected. Port 47800 is free.",
        };
        await RunAsync(vm.CloseCommand);
        Assert.Equal(1, fake.CloseCount);
        Assert.Equal("Stopped", vm.StateText);
        Assert.Contains("closed", vm.DetailText);
        Assert.True(vm.CanStart);
    }

    [Fact]
    public void ViewModel_Refresh_PicksUpNewAvailability()
    {
        var fake = new FakeRelayService
        {
            Current = new LocalRelayStatus
            {
                State = LocalRelayState.Unavailable,
                RuntimeAvailable = false,
                RuntimeDetail = DotnetRuntimeProbe.MissingRuntimeDetail,
            },
        };
        using var vm = new LocalRelayViewModel(fake, action => action());
        Assert.False(vm.CanStart);

        fake.OnRefresh = () =>
        {
            fake.Current = ReadyStoppedStatus();
            fake.RaiseChanged();
        };
        vm.Refresh();

        Assert.Equal(1, fake.RefreshCount);
        Assert.True(vm.RuntimeAvailable);
        Assert.False(vm.HasProblem);
        Assert.True(vm.CanStart);
    }

    [Fact]
    public void SettingsViewModel_ExposesLocalRelayAndRefreshesOnLoad()
    {
        var settings = AppSettings.CreateDefault();
        var fake = new FakeRelayService { Current = ReadyStoppedStatus() };
        var vm = new SettingsViewModel(() => settings, () => Task.CompletedTask, () => { }, fake);

        Assert.NotNull(vm.LocalRelay);
        Assert.True(fake.RefreshCount >= 1);

        var before = fake.RefreshCount;
        settings.RelayUrl = "ws://127.0.0.1:49000";
        vm.LoadFromSettings();
        Assert.True(fake.RefreshCount > before);
        vm.Dispose();
    }

    // ---------- Real child relay process integration ----------

    [Fact]
    public async Task Service_ControlsRealRelayProcess_StartPauseResumeStop()
    {
        var port = TestPorts.GetFreeTcpPort();
        var url = $"ws://127.0.0.1:{port}";
        using var service = new LocalRelayService(() => url);
        service.RefreshAvailability();

        Assert.True(service.Current.RuntimeAvailable, service.Current.RuntimeDetail);
        Assert.True(service.Current.ServerAvailable, service.Current.Message);
        Assert.Equal(LocalRelayState.Stopped, service.Current.State);
        Assert.True(service.Current.CanStart);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };

        Assert.True(await service.StartAsync(), service.Current.Message);
        var running = service.Current;
        Assert.Equal(LocalRelayState.Running, running.State);
        Assert.True(running.IsRunning);
        Assert.NotNull(running.ProcessId);
        Assert.True(running.CanPause);
        Assert.True(running.CanStop);
        Assert.True(running.CanClose);
        Assert.False(running.CanStart);

        var health = await http.GetFromJsonAsync<Dictionary<string, JsonElement>>($"http://127.0.0.1:{port}/healthz");
        Assert.Equal("ok", health!["status"].GetString());
        Assert.Equal("drishti-relay", health["service"].GetString());
        Assert.False(health["paused"].GetBoolean());

        Assert.True(await service.TogglePauseAsync());
        Assert.Equal(LocalRelayState.Paused, service.Current.State);
        health = await http.GetFromJsonAsync<Dictionary<string, JsonElement>>($"http://127.0.0.1:{port}/healthz");
        Assert.True(health!["paused"].GetBoolean());

        Assert.True(await service.TogglePauseAsync());
        Assert.Equal(LocalRelayState.Running, service.Current.State);
        health = await http.GetFromJsonAsync<Dictionary<string, JsonElement>>($"http://127.0.0.1:{port}/healthz");
        Assert.False(health!["paused"].GetBoolean());

        Assert.True(await service.StopAsync());
        Assert.Equal(LocalRelayState.Stopped, service.Current.State);
        Assert.Null(service.Current.ProcessId);
        Assert.True(service.Current.CanStart);
        Assert.Null(service.Current.ProcessId);
        await TestPorts.WaitUntilAsync(() => !CanConnect(port), what: "relay port released after stop");
    }

    [Fact]
    public async Task Service_Close_ForceStopsRealRelayProcess()
    {
        var port = TestPorts.GetFreeTcpPort();
        using var service = new LocalRelayService(() => $"ws://127.0.0.1:{port}");
        service.RefreshAvailability();
        Assert.True(service.Current.RuntimeAvailable, service.Current.RuntimeDetail);
        Assert.True(service.Current.ServerAvailable, service.Current.Message);

        Assert.True(await service.StartAsync(), service.Current.Message);
        var pid = service.Current.ProcessId;
        Assert.NotNull(pid);

        Assert.True(await service.CloseAsync());
        Assert.Equal(LocalRelayState.Stopped, service.Current.State);
        Assert.Null(service.Current.ProcessId);
        Assert.Contains("closed", service.Current.Message);
        await TestPorts.WaitUntilAsync(() => !CanConnect(port), what: "relay port released after close");
    }

    [Fact]
    public async Task Service_Start_WhenPortIsBusy_FaultsWithoutLeavingProcess()
    {
        var port = TestPorts.GetFreeTcpPort();
        using var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        try
        {
            using var service = new LocalRelayService(() => $"ws://127.0.0.1:{port}");
            service.RefreshAvailability();
            Assert.True(service.Current.RuntimeAvailable, service.Current.RuntimeDetail);
            Assert.True(service.Current.ServerAvailable, service.Current.Message);

            Assert.False(await service.StartAsync());
            var status = service.Current;
            Assert.Equal(LocalRelayState.Faulted, status.State);
            Assert.True(status.IsError);
            Assert.Null(status.ProcessId);
            Assert.Contains("already in use", status.Message);
            Assert.True(status.CanStart);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static bool CanConnect(int port)
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(IPAddress.Loopback, port);
            return connect.Wait(300) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private sealed class FakeRelayService : ILocalRelayService
    {
        public LocalRelayStatus Current { get; set; } = ReadyStoppedStatus();
        public event Action? StatusChanged;

        public int RefreshCount { get; private set; }
        public int StartCount { get; private set; }
        public int PauseCount { get; private set; }
        public int StopCount { get; private set; }
        public int CloseCount { get; private set; }

        public Action? OnRefresh { get; set; }
        public Func<LocalRelayStatus, LocalRelayStatus>? OnStart { get; set; }
        public Func<LocalRelayStatus, LocalRelayStatus>? OnTogglePause { get; set; }
        public Func<LocalRelayStatus, LocalRelayStatus>? OnStop { get; set; }
        public Func<LocalRelayStatus, LocalRelayStatus>? OnClose { get; set; }

        public void RefreshAvailability()
        {
            RefreshCount++;
            if (OnRefresh is not null)
            {
                OnRefresh();
            }
            else
            {
                RaiseChanged();
            }
        }

        public Task<bool> StartAsync()
        {
            StartCount++;
            if (OnStart is not null)
            {
                SetStatus(OnStart(Current));
            }

            return Task.FromResult(true);
        }

        public Task<bool> TogglePauseAsync()
        {
            PauseCount++;
            if (OnTogglePause is not null)
            {
                SetStatus(OnTogglePause(Current));
            }

            return Task.FromResult(true);
        }

        public Task<bool> StopAsync()
        {
            StopCount++;
            if (OnStop is not null)
            {
                SetStatus(OnStop(Current));
            }

            return Task.FromResult(true);
        }

        public Task<bool> CloseAsync()
        {
            CloseCount++;
            if (OnClose is not null)
            {
                SetStatus(OnClose(Current));
            }

            return Task.FromResult(true);
        }

        public void SetStatus(LocalRelayStatus status)
        {
            Current = status;
            RaiseChanged();
        }

        public void RaiseChanged() => StatusChanged?.Invoke();

        public void Dispose()
        {
        }
    }
}
