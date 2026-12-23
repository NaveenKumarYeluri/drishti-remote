using System.Diagnostics;
using System.Globalization;

namespace DrishtiRemote.App.Services;

/// <summary>A discovered dotnet host that has both desktop-app and relay server runtimes for .NET 11.</summary>
public sealed record DotnetRuntimeHost(string HostPath, string NetCoreVersion, string AspNetCoreVersion)
{
    public string Detail => $".NET {NetCoreVersion} + ASP.NET Core {AspNetCoreVersion}";
}

/// <summary>
/// Finds an installed .NET 11 runtime that can run both DrishtiRemote.dll and DrishtiRemote.Server.dll.
/// The relay server needs Microsoft.NETCore.App and Microsoft.AspNetCore.App with the same major version.
/// </summary>
public static class DotnetRuntimeProbe
{
    public const int RequiredMajorVersion = 11;
    public const string MissingRuntimeDetail =
        "No .NET 11 runtime with ASP.NET Core 11 was found. Install the ASP.NET Core Runtime 11 (x64) to enable the local relay controls.";

    private const string NetCoreFramework = "Microsoft.NETCore.App";
    private const string AspNetCoreFramework = "Microsoft.AspNetCore.App";

    /// <summary>Probes candidate dotnet hosts in order and returns the first one with the required runtimes.</summary>
    public static DotnetRuntimeHost? Probe()
    {
        foreach (var hostPath in GetCandidateHostPaths())
        {
            var host = ProbeHost(hostPath);
            if (host is not null)
            {
                return host;
            }
        }

        return null;
    }

    /// <summary>Returns existing dotnet host paths in priority order (deduplicated).</summary>
    public static IReadOnlyList<string> GetCandidateHostPaths()
    {
        var candidates = new List<string?>();

        AddIfFile(candidates, Environment.GetEnvironmentVariable("DRISHTI_DOTNET_HOST"));
        AddIfFile(candidates, Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"));
        AddIfDotnetProcess(candidates, Environment.ProcessPath);
        AddIfFile(candidates, CombineIfDirectory(Environment.GetEnvironmentVariable("DOTNET_ROOT"), "dotnet.exe"));

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var segment in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                AddIfFile(candidates, Path.Combine(segment, "dotnet.exe"));
                AddIfFile(candidates, Path.Combine(segment, "dotnet"));
            }
        }

        AddIfFile(candidates, CombineIfDirectory(Environment.GetEnvironmentVariable("ProgramFiles"), Path.Combine("dotnet", "dotnet.exe")));
        AddIfFile(candidates, CombineIfDirectory(Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Path.Combine("dotnet", "dotnet.exe")));
        AddIfFile(candidates, CombineIfDirectory(Environment.GetEnvironmentVariable("USERPROFILE"), Path.Combine(".dotnet", "dotnet.exe")));
        AddIfFile(candidates, CombineIfDirectory(Environment.GetEnvironmentVariable("LOCALAPPDATA"), Path.Combine("Microsoft", "dotnet", "dotnet.exe")));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();
        foreach (var candidate in candidates)
        {
            if (candidate is null)
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(candidate);
            }
            catch
            {
                continue;
            }

            if (seen.Add(fullPath))
            {
                results.Add(fullPath);
            }
        }

        return results;
    }

    /// <summary>Runs "dotnet --list-runtimes" against one host and checks for the required frameworks.</summary>
    public static DotnetRuntimeHost? ProbeHost(string hostPath)
    {
        if (string.IsNullOrWhiteSpace(hostPath) || !File.Exists(hostPath))
        {
            return null;
        }

        try
        {
            var startInfo = new ProcessStartInfo(hostPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("--list-runtimes");

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // The process may have exited between the timeout and the kill.
                }

                return null;
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            _ = stderrTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
            {
                return null;
            }

            return TryParseListRuntimes(stdout, hostPath, out var host) ? host : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Parses "dotnet --list-runtimes" output for both required frameworks at the requested major version.</summary>
    public static bool TryParseListRuntimes(string? output, string hostPath, out DotnetRuntimeHost? host, int requiredMajor = RequiredMajorVersion)
    {
        host = null;
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        string? netCore = null;
        string? aspNetCore = null;

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            var framework = parts[0];
            var version = parts[1];
            if (!VersionMatchesMajor(version, requiredMajor))
            {
                continue;
            }

            if (string.Equals(framework, NetCoreFramework, StringComparison.Ordinal))
            {
                if (netCore is null || CompareRuntimeVersions(version, netCore) > 0)
                {
                    netCore = version;
                }
            }
            else if (string.Equals(framework, AspNetCoreFramework, StringComparison.Ordinal))
            {
                if (aspNetCore is null || CompareRuntimeVersions(version, aspNetCore) > 0)
                {
                    aspNetCore = version;
                }
            }
        }

        if (netCore is null || aspNetCore is null)
        {
            return false;
        }

        host = new DotnetRuntimeHost(hostPath, netCore, aspNetCore);
        return true;
    }

    private static bool VersionMatchesMajor(string version, int requiredMajor)
    {
        var prefix = requiredMajor.ToString(CultureInfo.InvariantCulture) + ".";
        return version.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static int CompareRuntimeVersions(string left, string right)
    {
        var leftCore = left.Split('-', 2)[0];
        var rightCore = right.Split('-', 2)[0];
        if (Version.TryParse(leftCore, out var leftVersion) && Version.TryParse(rightCore, out var rightVersion))
        {
            return leftVersion.CompareTo(rightVersion);
        }

        return string.CompareOrdinal(left, right);
    }

    private static void AddIfDotnetProcess(List<string?> candidates, string? processPath)
    {
        if (!string.IsNullOrWhiteSpace(processPath) &&
            string.Equals(Path.GetFileName(processPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            AddIfFile(candidates, processPath);
        }
    }

    private static string? CombineIfDirectory(string? directory, string relative)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        try
        {
            return Path.Combine(directory, relative);
        }
        catch
        {
            return null;
        }
    }

    private static void AddIfFile(List<string?> candidates, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                candidates.Add(path);
            }
        }
        catch
        {
            // Ignore malformed PATH entries.
        }
    }
}
