using System.Reflection;
using System.Text;

namespace DrishtiRemote.Platform.Linux;

/// <summary>
/// Manages a per-user XDG autostart entry (<c>~/.config/autostart/drishti-remote.desktop</c>).
/// No root privileges are required.
/// </summary>
public static class LinuxStartupManager
{
    public const string DesktopFileName = "drishti-remote.desktop";

    public static string ResolveAutostartDirectory(string? configHome = null)
    {
        var baseDirectory = configHome;
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            baseDirectory = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        }

        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            baseDirectory = Path.Combine(string.IsNullOrWhiteSpace(home) ? "." : home, ".config");
        }

        return Path.Combine(baseDirectory, "autostart");
    }

    public static string GetDesktopFilePath(string? configHome = null) =>
        Path.Combine(ResolveAutostartDirectory(configHome), DesktopFileName);

    public static bool IsEnabled(string? configHome = null)
    {
        try
        {
            var path = GetDesktopFilePath(configHome);
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(
        bool enabled,
        string? executablePath = null,
        string? configHome = null,
        string? entryAssemblyPath = null)
    {
        try
        {
            var path = GetDesktopFilePath(configHome);
            if (!enabled)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return true;
            }

            var processPath = executablePath ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath))
            {
                return false;
            }

            Directory.CreateDirectory(ResolveAutostartDirectory(configHome));
            var exec = BuildExecLine(processPath!, entryAssemblyPath ?? Assembly.GetEntryAssembly()?.Location);
            File.WriteAllText(path, BuildDesktopEntry(exec), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Builds the Desktop Entry Exec value, including quoting for paths with spaces.</summary>
    public static string BuildExecLine(string executablePath, string? entryAssemblyPath = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("An executable path is required.", nameof(executablePath));
        }

        var isDotnet = string.Equals(Path.GetFileNameWithoutExtension(executablePath), "dotnet", StringComparison.OrdinalIgnoreCase);
        var command = isDotnet && !string.IsNullOrWhiteSpace(entryAssemblyPath)
            ? $"{QuoteDesktopExec(executablePath)} {QuoteDesktopExec(entryAssemblyPath!)}"
            : QuoteDesktopExec(executablePath);
        return command;
    }

    public static string BuildDesktopEntry(string execLine)
    {
        if (string.IsNullOrWhiteSpace(execLine))
        {
            throw new ArgumentException("An Exec line is required.", nameof(execLine));
        }

        return "[Desktop Entry]" + "\n" +
               "Type=Application" + "\n" +
               "Name=Drishti Remote" + "\n" +
               "Comment=Remote desktop host and controller" + "\n" +
               $"Exec={execLine}" + "\n" +
               "Terminal=false" + "\n" +
               "X-GNOME-Autostart-enabled=true" + "\n";
    }

    private static string QuoteDesktopExec(string path)
    {
        var cleaned = new string(path.Where(ch => !char.IsControl(ch)).ToArray()).Replace("%", "%%", StringComparison.Ordinal);
        if (!cleaned.Any(c => char.IsWhiteSpace(c) || c is '"' or '`' or '$' or '\\'))
        {
            return cleaned;
        }

        var builder = new StringBuilder();
        builder.Append('"');
        foreach (var ch in cleaned)
        {
            if (ch is '"' or '`' or '$' or '\\')
            {
                builder.Append('\\');
            }

            builder.Append(ch);
        }

        builder.Append('"');
        return builder.ToString();
    }
}
