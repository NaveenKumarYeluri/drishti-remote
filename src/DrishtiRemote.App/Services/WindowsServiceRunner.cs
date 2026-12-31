using System.Globalization;
using System.Reflection;
using System.Text;
using DrishtiRemote.App.Services;
using DrishtiRemote.Platform.Windows;

namespace DrishtiRemote.App.Services;

/// <summary>Builds command lines for the service-launched per-session interactive helper.</summary>
public static class ServiceCommandLine
{
    /// <summary>
    /// Builds <c>"...\DrishtiRemote.exe" --host --parent-pid N</c> (or prefixes the managed DLL
    /// when the current process is <c>dotnet.exe</c>, which mainly helps development testing).
    /// </summary>
    public static string BuildHostHelper(
        string processPath,
        string? entryAssemblyPath,
        int parentProcessId,
        string? settingsDirectory = null,
        string? logDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(processPath))
        {
            throw new ArgumentException("A process path is required.", nameof(processPath));
        }

        if (parentProcessId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(parentProcessId), "Parent process ID must be positive.");
        }

        var parts = new List<string>();
        var fileName = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(entryAssemblyPath))
        {
            parts.Add(Quote(processPath));
            parts.Add(Quote(entryAssemblyPath!));
        }
        else
        {
            parts.Add(Quote(processPath));
        }

        parts.Add("--host");
        parts.Add("--parent-pid");
        parts.Add(parentProcessId.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(settingsDirectory))
        {
            parts.Add("--settings-directory");
            parts.Add(Quote(settingsDirectory));
        }

        if (!string.IsNullOrWhiteSpace(logDirectory))
        {
            parts.Add("--log-directory");
            parts.Add(Quote(logDirectory));
        }

        return string.Join(" ", parts);
    }

    /// <summary>Quotes one Windows command-line argument using CommandLineToArgvW-compatible rules.</summary>
    public static string Quote(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        if (!value.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            return value;
        }

        var builder = new StringBuilder();
        builder.Append('"');
        var backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }

            if (ch == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
                backslashes = 0;
                continue;
            }

            if (backslashes > 0)
            {
                builder.Append('\\', backslashes);
                backslashes = 0;
            }

            builder.Append(ch);
        }

        if (backslashes > 0)
        {
            builder.Append('\\', backslashes * 2);
        }

        builder.Append('"');
        return builder.ToString();
    }
}

/// <summary>Composes the Windows service supervisor using the real SCM/session/WTS platform code.</summary>
public sealed class WindowsServiceRunner
{
    private readonly IInteractiveSessionEnumerator _enumerator;
    private readonly IInteractiveSessionLauncher _launcher;
    private readonly Func<int, string> _commandLineFactory;
    private readonly string _workingDirectory;
    private readonly TimeSpan _pollInterval;

    public WindowsServiceRunner(
        IInteractiveSessionEnumerator enumerator,
        IInteractiveSessionLauncher launcher,
        Func<int, string> commandLineFactory,
        string workingDirectory,
        TimeSpan? pollInterval = null)
    {
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _commandLineFactory = commandLineFactory ?? throw new ArgumentNullException(nameof(commandLineFactory));
        _workingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? AppContext.BaseDirectory : workingDirectory;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
    }

    public static WindowsServiceRunner CreateDefault()
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            throw new InvalidOperationException("Could not determine the Drishti Remote executable path.");
        }

        var entryAssembly = Assembly.GetEntryAssembly()?.Location;
        var commandLine = ServiceCommandLine.BuildHostHelper(
            processPath,
            entryAssembly,
            Environment.ProcessId);
        var workingDirectory = Path.GetDirectoryName(processPath) ?? AppContext.BaseDirectory;
        return new WindowsServiceRunner(
            new WindowsInteractiveSessionEnumerator(),
            new WindowsInteractiveSessionLauncher(),
            _ => commandLine,
            workingDirectory);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        AppLog.Info("Service", "Windows service supervisor started.");
        using var supervisor = new InteractiveSessionSupervisor(
            _enumerator,
            _launcher,
            _commandLineFactory,
            _workingDirectory,
            log: message => AppLog.Info("Service", message));
        try
        {
            await supervisor.RunAsync(cancellationToken, _pollInterval).ConfigureAwait(false);
        }
        finally
        {
            AppLog.Info("Service", "Windows service supervisor stopped.");
        }
    }
}
