using System.Text.RegularExpressions;
using DrishtiRemote.App.Services;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Storage;

namespace DrishtiRemote.Tests.App;

internal static class TempLogDirectory
{
    public static string Create()
    {
        var path = Path.Combine(Path.GetTempPath(), "DrishtiRemoteTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public static void Delete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of test temp data.
        }
    }
}

[CollectionDefinition("AppLog", DisableParallelization = true)]
public sealed class AppLogCollection;

public class RotatingLogWriterTests
{
    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    [Fact]
    public void Write_FormatsTimestampedSingleLineAndSanitizesControlCharacters()
    {
        var dir = TempLogDirectory.Create();
        try
        {
            var writer = new RotatingLogWriter(dir);
            writer.Info("Host", "Line1\r\nLine2\0\tend");
            writer.Error("Connect", "Boom", new InvalidOperationException("bad\r\nthing"));

            var content = File.ReadAllText(writer.ActiveLogPath);
            var lines = Normalize(content).TrimEnd('\n').Split('\n');

            Assert.Equal(2, lines.Length);
            Assert.Matches(
                new Regex(@"^\[\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z\] \[INFO \] \[Host\] Line1  Line2  end$"),
                lines[0]);
            Assert.Contains("[ERROR] [Connect] Boom | InvalidOperationException: bad  thing", lines[1]);
            var normalized = Normalize(content);
            Assert.False(normalized.Contains('\r'));
            Assert.False(normalized.Contains('\0'));
        }
        finally
        {
            TempLogDirectory.Delete(dir);
        }
    }

    [Fact]
    public void Write_TruncatesLongLevelsCategoriesAndMessages()
    {
        var dir = TempLogDirectory.Create();
        try
        {
            var writer = new RotatingLogWriter(dir);
            writer.Write("VERYLONGLEVEL", new string('C', 100), new string('x', 3000));

            var content = File.ReadAllText(writer.ActiveLogPath);
            Assert.Contains("[VERYL]", content);
            Assert.Contains("[" + new string('C', 32) + "]", content);
            Assert.DoesNotContain(new string('C', 33), content);
            Assert.Contains(new string('x', 2000), content);
            Assert.DoesNotContain(new string('x', 2001), content);
        }
        finally
        {
            TempLogDirectory.Delete(dir);
        }
    }

    [Fact]
    public void Write_RollsFilesAndKeepsConfiguredCountInOldestToNewestOrder()
    {
        var dir = TempLogDirectory.Create();
        try
        {
            var writer = new RotatingLogWriter(dir, maxFileBytes: 150, maxFiles: 3);
            for (var i = 0; i < 8; i++)
            {
                writer.Info("Host", $"message-{i:D4}");
            }

            var files = writer.GetLogFiles();
            Assert.Equal(3, files.Count);
            Assert.Equal(
                [
                    Path.Combine(Path.GetFullPath(dir), "drishti.2.log"),
                    Path.Combine(Path.GetFullPath(dir), "drishti.1.log"),
                    Path.Combine(Path.GetFullPath(dir), "drishti.log"),
                ],
                files);

            Assert.All(files, file => Assert.True(new FileInfo(file).Length <= 150));

            var report = writer.BuildReport();
            Assert.Contains("message-0007", report);
            Assert.Contains("message-0002", report);
            Assert.DoesNotContain("message-0000", report);
            Assert.DoesNotContain("message-0001", report);
            Assert.False(File.Exists(Path.Combine(dir, "drishti.3.log")));
        }
        finally
        {
            TempLogDirectory.Delete(dir);
        }
    }

    [Fact]
    public void Write_WithMaxFilesOne_TruncatesActiveFileAtLimit()
    {
        var dir = TempLogDirectory.Create();
        try
        {
            var writer = new RotatingLogWriter(dir, maxFileBytes: 100, maxFiles: 1);
            for (var i = 0; i < 4; i++)
            {
                writer.Info("Host", $"m{i}");
            }

            var files = writer.GetLogFiles();
            Assert.Single(files);
            Assert.Equal(writer.ActiveLogPath, files[0]);
            Assert.True(new FileInfo(writer.ActiveLogPath).Length <= 100);
            Assert.Contains("m3", File.ReadAllText(writer.ActiveLogPath));
            Assert.DoesNotContain("m0", File.ReadAllText(writer.ActiveLogPath));
            Assert.False(File.Exists(Path.Combine(dir, "drishti.1.log")));
        }
        finally
        {
            TempLogDirectory.Delete(dir);
        }
    }

    [Fact]
    public void BuildReport_IncludesHeaderMetadataAndAllFiles()
    {
        var dir = TempLogDirectory.Create();
        try
        {
            var empty = new RotatingLogWriter(dir);
            var emptyReport = empty.BuildReport(
                new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
                "9.9.9");
            Assert.StartsWith("Drishti Remote logs", emptyReport);
            Assert.Contains("Exported: 2026-01-02 03:04:05 UTC", emptyReport);
            Assert.Contains("App version: 9.9.9", emptyReport);
            Assert.Contains("Files: 0", emptyReport);
            Assert.Contains("(no log entries yet)", emptyReport);
            Assert.DoesNotContain("----- drishti.log -----", emptyReport);

            empty.Info("Host", "hello world");
            var report = empty.BuildReport(appVersion: "1.2.3");
            Assert.Contains("Files: 1", report);
            Assert.Contains("----- drishti.log -----", report);
            Assert.Contains("[Host] hello world", report);
            Assert.DoesNotContain("\n", report[^1].ToString());
            Assert.False(report.EndsWith('\n'));
        }
        finally
        {
            TempLogDirectory.Delete(dir);
        }
    }

    [Fact]
    public void Export_CreatesParentFolderAndWritesFullReport()
    {
        var dir = TempLogDirectory.Create();
        try
        {
            var writer = new RotatingLogWriter(dir);
            writer.Warn("Net", "relay could not be reached");

            var destination = Path.Combine(dir, "nested", "exports", "drishti-logs.txt");
            writer.Export(destination, appVersion: "4.5.6");

            Assert.True(File.Exists(destination));
            var exported = File.ReadAllText(destination);
            Assert.Contains("Drishti Remote logs", exported);
            Assert.Contains("App version: 4.5.6", exported);
            Assert.Contains("----- drishti.log -----", exported);
            Assert.Contains("[Net] relay could not be reached", exported);
            Assert.EndsWith(Environment.NewLine, exported);
        }
        finally
        {
            TempLogDirectory.Delete(dir);
        }
    }

    [Fact]
    public void Constructor_AndExport_ValidateArguments()
    {
        Assert.Throws<ArgumentException>(() => new RotatingLogWriter("   "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RotatingLogWriter(Path.GetTempPath(), maxFileBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RotatingLogWriter(Path.GetTempPath(), maxFiles: 0));

        var writer = new RotatingLogWriter(Path.GetTempPath());
        Assert.Throws<ArgumentException>(() => writer.Export("  "));
    }

    [Fact]
    public void Write_WhenDirectoryCannotBeCreated_DoesNotThrow()
    {
        var root = TempLogDirectory.Create();
        try
        {
            var blocker = Path.Combine(root, "blocker");
            File.WriteAllText(blocker, "file blocks directory creation");

            var writer = new RotatingLogWriter(Path.Combine(blocker, "logs"));
            writer.Info("Host", "should not throw");
            writer.Error("Host", "still should not throw", new InvalidOperationException("ignored"));

            Assert.Empty(writer.GetLogFiles());
            Assert.Contains("(no log entries yet)", writer.BuildReport());
        }
        finally
        {
            TempLogDirectory.Delete(root);
        }
    }

    [Fact]
    public void DeleteLogsOlderThan_KeepLatestAndDeleteAll_ManageRetainedFiles()
    {
        var dir = TempLogDirectory.Create();
        try
        {
            Directory.CreateDirectory(dir);
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var activePath = Path.Combine(dir, "drishti.log");
            File.WriteAllLines(activePath,
            [
                "[2026-12-01T10:00:00.000Z] [INFO ] [Old] old line",
                "[2026-12-28T10:00:00.000Z] [INFO ] [New] new line",
            ]);
            var newerRotated = Path.Combine(dir, "drishti.1.log");
            File.WriteAllText(newerRotated, "[2026-12-27T10:00:00.000Z] [INFO ] [New] rotated\n");
            File.SetLastWriteTimeUtc(newerRotated, now.AddDays(-1).UtcDateTime);
            var olderRotated = Path.Combine(dir, "drishti.2.log");
            File.WriteAllText(olderRotated, "[2026-12-01T10:00:00.000Z] [INFO ] [Old] rotated\n");
            File.SetLastWriteTimeUtc(olderRotated, now.AddDays(-20).UtcDateTime);

            var writer = new RotatingLogWriter(dir, maxFileBytes: 1024 * 1024, maxFiles: 4);
            var entries = writer.GetLogFileEntries();
            Assert.Equal(3, entries.Count);
            Assert.Equal("drishti.log", entries[0].FileName);

            Assert.Equal(2, writer.DeleteLogsOlderThan(7, now));
            Assert.False(File.Exists(olderRotated));
            Assert.True(File.Exists(newerRotated));
            var activeContent = File.ReadAllText(activePath);
            Assert.DoesNotContain("old line", activeContent);
            Assert.Contains("new line", activeContent);

            Assert.Equal(1, writer.KeepLatestLogs(1));
            Assert.False(File.Exists(newerRotated));
            Assert.True(File.Exists(activePath));
            Assert.Equal(0, writer.KeepLatestLogs(1));

            Assert.Equal(1, writer.DeleteAllLogs());
            Assert.Empty(writer.GetLogFiles());
            Assert.Equal(0, writer.DeleteAllLogs());
        }
        finally
        {
            TempLogDirectory.Delete(dir);
        }
    }
}

[Collection("AppLog")]
public class AppLogTests
{
    [Fact]
    public void BeforeInitialize_LoggingIsDisabledAndExportFails()
    {
        AppLog.Shutdown();

        Assert.False(AppLog.IsEnabled);
        var expectedDefault = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DrishtiRemote",
            "logs");
        Assert.Equal(expectedDefault, AppLog.DefaultDirectory);
        Assert.Equal(expectedDefault, AppLog.LogDirectory);
        Assert.Equal(Path.Combine(expectedDefault, RotatingLogWriter.ActiveFileName), AppLog.ActiveLogPath);

        // Must be harmless no-ops before initialization.
        AppLog.Info("App", "ignored");
        AppLog.Warn("App", "ignored");
        AppLog.Error("App", "ignored", new InvalidOperationException("ignored"));

        Assert.Contains("Logging is not initialized.", AppLog.BuildReport());
        Assert.Throws<InvalidOperationException>(() => AppLog.Export(Path.Combine(Path.GetTempPath(), "drishti-should-not-exist.txt")));
    }

    [Fact]
    public void Initialize_WritesEntriesExportsReportAndShutdownStopsWriting()
    {
        var dir = TempLogDirectory.Create();
        try
        {
            AppLog.Initialize(dir, maxFileBytes: 64 * 1024, maxFiles: 2);
            Assert.True(AppLog.IsEnabled);
            Assert.Equal(Path.GetFullPath(dir), AppLog.LogDirectory);
            Assert.Equal(Path.Combine(Path.GetFullPath(dir), RotatingLogWriter.ActiveFileName), AppLog.ActiveLogPath);
            Assert.Equal(Path.GetFullPath(dir), AppLog.EnsureLogDirectory());

            AppLog.Info("Test", "marker-info");
            AppLog.Warn("Test", "marker-warn");
            AppLog.Error("Test", "marker-error", new InvalidOperationException("marker-exception"));

            var report = AppLog.BuildReport();
            Assert.Contains("App version: " + AppInfo.Version, report);
            Assert.Contains("marker-info", report);
            Assert.Contains("marker-warn", report);
            Assert.Contains("marker-error", report);
            Assert.Contains("marker-exception", report);
            Assert.True(File.Exists(AppLog.ActiveLogPath));

            var destination = Path.Combine(dir, "export", "logs.txt");
            AppLog.Export(destination);
            Assert.True(File.Exists(destination));
            Assert.Contains("marker-info", File.ReadAllText(destination));

            AppLog.Shutdown();
            Assert.False(AppLog.IsEnabled);
            AppLog.Info("Test", "after-shutdown");
            Assert.DoesNotContain("after-shutdown", File.ReadAllText(Path.Combine(dir, RotatingLogWriter.ActiveFileName)));
        }
        finally
        {
            AppLog.Shutdown();
            TempLogDirectory.Delete(dir);
        }
    }
}

[Collection("AppLog")]
public class SettingsLogStatusTests
{
    private static SettingsViewModel Create()
    {
        var settings = AppSettings.CreateDefault();
        return new SettingsViewModel(
            () => settings,
            () => Task.CompletedTask,
            () => { });
    }

    [Fact]
    public void LogStatus_StartsEmpty()
    {
        var vm = Create();
        Assert.False(vm.HasLogStatus);
        Assert.Equal(string.Empty, vm.LogStatusMessage);
        Assert.False(vm.IsLogStatusSuccess);
        Assert.False(vm.IsLogStatusError);
    }

    [Fact]
    public void ReportLogExported_ShowsSuccessWithFileNameOnly()
    {
        var vm = Create();
        vm.ReportLogExported(@"C:\Users\Someone\Exports\drishti-logs-20261221.txt");

        Assert.True(vm.HasLogStatus);
        Assert.Equal("Logs exported to drishti-logs-20261221.txt.", vm.LogStatusMessage);
        Assert.True(vm.IsLogStatusSuccess);
        Assert.False(vm.IsLogStatusError);
    }

    [Fact]
    public void ReportLogErrors_ShowErrorAndClearSuccessFlag()
    {
        var vm = Create();
        vm.ReportLogExported("drishti-logs.txt");
        Assert.True(vm.IsLogStatusSuccess);

        vm.ReportLogExportError("disk full");
        Assert.Equal("Could not export logs: disk full", vm.LogStatusMessage);
        Assert.False(vm.IsLogStatusSuccess);
        Assert.True(vm.IsLogStatusError);

        vm.ReportLogFolderError("access denied");
        Assert.Equal("Could not open the logs folder: access denied", vm.LogStatusMessage);
        Assert.False(vm.IsLogStatusSuccess);
        Assert.True(vm.IsLogStatusError);
    }

    [Fact]
    public void LogDirectory_ReflectsInitializedAppLogAndReloadNotifies()
    {
        var dir = TempLogDirectory.Create();
        try
        {
            AppLog.Initialize(dir);
            var vm = Create();
            Assert.Equal(Path.GetFullPath(dir), vm.LogDirectory);

            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            vm.LoadFromSettings();

            Assert.Contains(nameof(SettingsViewModel.LogDirectory), changed);
        }
        finally
        {
            AppLog.Shutdown();
            TempLogDirectory.Delete(dir);
        }
    }
}

[Collection("AppLog")]
public class LogsViewModelTests
{
    [Fact]
    public void RefreshDeleteOlderKeepLatestAndDeleteAll_UpdateRowsAndStatus()
    {
        TestUiDispatcher.WaitReady();
        var dir = TempLogDirectory.Create();
        try
        {
            AppLog.Initialize(dir, maxFileBytes: 1024 * 1024, maxFiles: 5);
            AppLog.Info("Test", "active entry");
            var now = DateTimeOffset.UtcNow;
            var oldRotated = Path.Combine(dir, "drishti.2.log");
            File.WriteAllText(oldRotated, "[2020-01-01T00:00:00.000Z] [INFO ] [Old] old\n");
            File.SetLastWriteTimeUtc(oldRotated, now.AddDays(-20).UtcDateTime);
            var recentRotated = Path.Combine(dir, "drishti.1.log");
            File.WriteAllText(recentRotated, "[2026-12-27T00:00:00.000Z] [INFO ] [New] recent\n");
            File.SetLastWriteTimeUtc(recentRotated, now.AddDays(-1).UtcDateTime);

            var vm = new LogsViewModel();
            Assert.Equal(3, vm.Files.Count);
            Assert.Equal(3, vm.Files.Count);
            Assert.Contains("3 log files", vm.SummaryText);

            vm.DeleteDays = 7;
            Assert.True(vm.DeleteOlder());
            Assert.DoesNotContain(vm.Files, f => f.FileName == "drishti.2.log");
            Assert.Contains("Deleted or trimmed logs older than 7 days", vm.StatusMessage);
            Assert.True(vm.IsStatusSuccess);

            vm.KeepFiles = 1;
            Assert.True(vm.KeepLatest());
            Assert.Single(vm.Files);
            Assert.Equal("drishti.log", vm.Files[0].FileName);
            Assert.Contains("kept the latest 1", vm.StatusMessage);

            Assert.True(vm.DeleteAll());
            Assert.Empty(vm.Files);
            Assert.True(vm.IsEmpty);
            Assert.Contains("Deleted 1 log file", vm.StatusMessage);
            Assert.False(vm.DeleteFile(Path.Combine(dir, "missing.log")));
            Assert.True(vm.IsStatusError);
        }
        finally
        {
            AppLog.Shutdown();
            TempLogDirectory.Delete(dir);
        }
    }
}
