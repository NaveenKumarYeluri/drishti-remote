using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;

namespace DrishtiRemote.Platform.Windows;

/// <summary>Administrator elevation state and restart support for the desktop app.</summary>
public interface IElevationService
{
    bool IsElevated { get; }

    /// <summary>Starts an elevated copy waiting for this process to exit. Returns false with a user-facing error on failure.</summary>
    bool StartElevated(out string? error);
}

/// <summary>Used by tests and builds where administrator restart is unavailable.</summary>
public sealed class UnavailableElevationService : IElevationService
{
    public static readonly UnavailableElevationService Instance = new();

    private UnavailableElevationService()
    {
    }

    public bool IsElevated => false;

    public bool StartElevated(out string? error)
    {
        error = "Administrator restart is unavailable in this build.";
        return false;
    }
}

/// <summary>Windows administrator elevation helpers using the UAC runas shell verb.</summary>
public sealed class WindowsElevationService : IElevationService
{
    public bool IsElevated => WindowsElevation.IsCurrentProcessElevated();

    public bool StartElevated(out string? error) =>
        WindowsElevation.TryStartElevated(Environment.ProcessId, out error);
}

public static class WindowsElevation
{
    public const int ErrorCancelled = 1223;

    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Starts a new elevated copy of the current executable (with <c>--wait-for-pid</c> so it
    /// waits for this process to exit before initializing Avalonia/hosting). Returns false when
    /// the user cancels UAC or Windows cannot start the process.
    /// </summary>
    public static bool TryStartElevated(
        int currentProcessId,
        out string? error,
        string? processPath = null,
        string? entryAssemblyPath = null)
    {
        error = null;
        processPath ??= Environment.ProcessPath;
        entryAssemblyPath ??= Assembly.GetEntryAssembly()?.Location;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            error = "Could not determine the Drishti Remote executable path.";
            return false;
        }

        var arguments = BuildElevatedArguments(processPath, entryAssemblyPath, currentProcessId);
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = processPath,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
            };
            var process = Process.Start(startInfo);
            if (process is null)
            {
                error = "Windows did not start the elevated process.";
                return false;
            }

            process.Dispose();
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            error = "Administrator elevation was cancelled.";
            return false;
        }
        catch (Win32Exception ex)
        {
            error = $"Could not restart as administrator: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"Could not restart as administrator: {ex.Message}";
            return false;
        }
    }

    public static string BuildElevatedArguments(string processPath, string? entryAssemblyPath, int waitForProcessId)
    {
        if (string.IsNullOrWhiteSpace(processPath))
        {
            throw new ArgumentException("A process path is required.", nameof(processPath));
        }

        if (waitForProcessId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(waitForProcessId), "Process ID must be positive.");
        }

        var parts = new List<string>();
        var fileName = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(entryAssemblyPath))
        {
            // FileName is dotnet.exe, so the managed DLL must be the first argument.
            parts.Add(WindowsCommandLine.Quote(entryAssemblyPath!));
        }

        parts.Add("--wait-for-pid");
        parts.Add(waitForProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return string.Join(" ", parts);
    }
}
