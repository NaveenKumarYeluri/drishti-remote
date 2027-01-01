namespace DrishtiRemote.App.Services;

public enum AppLaunchMode
{
    Gui,
    HeadlessHost,
    WindowsService,
    Help,
}

/// <summary>
/// Parsed command-line options for DrishtiRemote.exe. The GUI remains the default when no
/// hosting/service switch is passed; headless/service modes are used by unattended deployments
/// and by the Windows service supervisor.
/// </summary>
public sealed record AppCommandLine
{
    public const string DefaultServiceName = "DrishtiRemoteHost";

    public AppLaunchMode Mode { get; init; } = AppLaunchMode.Gui;
    public string? SettingsDirectory { get; init; }
    public string? LogDirectory { get; init; }
    public int? ParentProcessId { get; init; }
    public int? WaitForProcessId { get; init; }
    public string? ServiceName { get; init; }
    public string? Error { get; init; }

    public static AppCommandLine Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var mode = AppLaunchMode.Gui;
        var modeSet = false;
        string? settingsDirectory = null;
        string? logDirectory = null;
        int? parentPid = null;
        int? waitPid = null;
        string? serviceName = null;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i] ?? string.Empty;
            switch (arg.ToLowerInvariant())
            {
                case "--help":
                case "-h":
                case "/?":
                    return new AppCommandLine { Mode = AppLaunchMode.Help };
                case "--host":
                    if (modeSet && mode != AppLaunchMode.HeadlessHost)
                    {
                        return Invalid("--host and --service cannot be used together.");
                    }

                    mode = AppLaunchMode.HeadlessHost;
                    modeSet = true;
                    break;
                case "--service":
                    if (modeSet && mode != AppLaunchMode.WindowsService)
                    {
                        return Invalid("--host and --service cannot be used together.");
                    }

                    mode = AppLaunchMode.WindowsService;
                    modeSet = true;
                    break;
                case "--settings-directory":
                    if (!TryTakeValue(args, ref i, arg, out var settingsValue, out var settingsError))
                    {
                        return Invalid(settingsError!);
                    }

                    settingsDirectory = NormalizeDirectory(settingsValue);
                    break;
                case "--log-directory":
                    if (!TryTakeValue(args, ref i, arg, out var logValue, out var logError))
                    {
                        return Invalid(logError!);
                    }

                    logDirectory = NormalizeDirectory(logValue);
                    break;
                case "--parent-pid":
                    if (!TryTakePositiveInt(args, ref i, arg, out parentPid, out var parentError))
                    {
                        return Invalid(parentError!);
                    }

                    break;
                case "--wait-for-pid":
                    if (!TryTakePositiveInt(args, ref i, arg, out waitPid, out var waitError))
                    {
                        return Invalid(waitError!);
                    }

                    break;
                case "--service-name":
                    if (!TryTakeValue(args, ref i, arg, out var nameValue, out var nameError))
                    {
                        return Invalid(nameError!);
                    }

                    serviceName = nameValue.Trim();
                    if (serviceName.Length == 0 || serviceName.Length > 128)
                    {
                        return Invalid("--service-name requires a non-empty name of at most 128 characters.");
                    }

                    break;
                default:
                    return Invalid($"Unknown argument: {arg}");
            }
        }

        return new AppCommandLine
        {
            Mode = mode,
            SettingsDirectory = settingsDirectory,
            LogDirectory = logDirectory,
            ParentProcessId = parentPid,
            WaitForProcessId = waitPid,
            ServiceName = serviceName ?? DefaultServiceName,
        };
    }

    public static string HelpText =>
        "Drishti Remote" + Environment.NewLine +
        "  (no arguments)              Start the desktop app (host + controller)" + Environment.NewLine +
        "  --host                      Run a headless unattended host for this session" + Environment.NewLine +
        "  --service                   Run the Windows service supervisor (Windows only; started by Service Control Manager)" + Environment.NewLine +
        "  --service-name <name>       Windows service name (default: DrishtiRemoteHost)" + Environment.NewLine +
        "  --settings-directory <dir>  Override the settings folder" + Environment.NewLine +
        "  --log-directory <dir>       Override the rotating log folder" + Environment.NewLine +
        "  --parent-pid <pid>          Stop --host when the service/parent process exits" + Environment.NewLine +
        "  --wait-for-pid <pid>        Wait for another app process (for example before an elevated restart)" + Environment.NewLine +
        "  --help                      Show this help";

    private static AppCommandLine Invalid(string error) => new() { Error = error };

    private static bool TryTakeValue(
        IReadOnlyList<string> args,
        ref int index,
        string option,
        out string value,
        out string? error)
    {
        value = string.Empty;
        error = null;
        if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            error = $"{option} requires a value.";
            return false;
        }

        value = args[++index];
        return true;
    }

    private static bool TryTakePositiveInt(
        IReadOnlyList<string> args,
        ref int index,
        string option,
        out int? value,
        out string? error)
    {
        value = null;
        error = null;
        if (!TryTakeValue(args, ref index, option, out var raw, out error))
        {
            return false;
        }

        if (!int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
        {
            error = $"{option} requires a positive process ID.";
            return false;
        }

        value = parsed;
        return true;
    }

    private static string NormalizeDirectory(string value)
    {
        try
        {
            return Path.GetFullPath(value.Trim());
        }
        catch
        {
            return value.Trim();
        }
    }
}
