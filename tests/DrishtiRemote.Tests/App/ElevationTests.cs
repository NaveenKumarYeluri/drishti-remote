using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Platform.Windows;

namespace DrishtiRemote.Tests.App;

public class ElevationTests
{
    private sealed class FakeElevationService : IElevationService
    {
        public bool IsElevated { get; set; }
        public bool StartResult { get; set; } = true;
        public string? Error { get; set; }
        public int StartCalls { get; private set; }

        public bool StartElevated(out string? error)
        {
            StartCalls++;
            error = Error;
            return StartResult;
        }
    }

    [Fact]
    public void RestartAsAdministrator_StartsElevatedCopyAndRequestsExit()
    {
        var settings = AppSettings.CreateDefault();
        var exits = 0;
        var elevation = new FakeElevationService();
        var vm = new SettingsViewModel(
            () => settings,
            () => Task.CompletedTask,
            () => { },
            requestAppExit: () => exits++,
            elevationService: elevation);

        Assert.False(vm.IsElevated);
        Assert.True(vm.CanRestartElevated);
        Assert.True(vm.RestartElevatedCommand.CanExecute(null));
        Assert.Equal("Running as a standard user", vm.ElevationStateText);
        Assert.False(vm.HasElevationStatus);

        vm.RestartElevatedCommand.Execute(null);

        Assert.Equal(1, elevation.StartCalls);
        Assert.Equal(1, exits);
        Assert.True(vm.IsElevationStatusSuccess);
        Assert.False(vm.IsElevationStatusError);
        Assert.True(vm.HasElevationStatus);
        Assert.Contains("elevated Drishti Remote is starting", vm.ElevationStatusMessage);
    }

    [Fact]
    public void RestartAsAdministrator_CancelShowsErrorAndDoesNotExit()
    {
        var settings = AppSettings.CreateDefault();
        var exits = 0;
        var elevation = new FakeElevationService
        {
            StartResult = false,
            Error = "Administrator elevation was cancelled.",
        };
        var vm = new SettingsViewModel(
            () => settings,
            () => Task.CompletedTask,
            () => { },
            requestAppExit: () => exits++,
            elevationService: elevation);

        vm.RestartElevatedCommand.Execute(null);

        Assert.Equal(1, elevation.StartCalls);
        Assert.Equal(0, exits);
        Assert.False(vm.IsElevationStatusSuccess);
        Assert.True(vm.IsElevationStatusError);
        Assert.Equal("Administrator elevation was cancelled.", vm.ElevationStatusMessage);
    }

    [Fact]
    public void RestartAsAdministrator_DisabledWhenAlreadyElevated()
    {
        var settings = AppSettings.CreateDefault();
        var exits = 0;
        var elevation = new FakeElevationService { IsElevated = true };
        var vm = new SettingsViewModel(
            () => settings,
            () => Task.CompletedTask,
            () => { },
            requestAppExit: () => exits++,
            elevationService: elevation);

        Assert.True(vm.IsElevated);
        Assert.False(vm.CanRestartElevated);
        Assert.False(vm.RestartElevatedCommand.CanExecute(null));
        Assert.Equal("Running as administrator", vm.ElevationStateText);
        Assert.Contains("UAC secure-desktop", vm.ElevationDetailText);

        vm.RestartElevatedCommand.Execute(null);
        Assert.Equal(0, elevation.StartCalls);
        Assert.Equal(0, exits);
    }

    [Fact]
    public void BuildElevatedArguments_HandlesExecutableAndDotnetHosts()
    {
        var exe = WindowsElevation.BuildElevatedArguments(
            @"C:\Program Files\Drishti Remote\DrishtiRemote.exe",
            null,
            1234);
        Assert.Equal("--wait-for-pid 1234", exe);

        var dotnet = WindowsElevation.BuildElevatedArguments(
            @"C:\Program Files\dotnet\dotnet.exe",
            @"C:\My Apps\Drishti Remote\DrishtiRemote.dll",
            77);
        Assert.Equal("\"C:\\My Apps\\Drishti Remote\\DrishtiRemote.dll\" --wait-for-pid 77", dotnet);
    }
}
