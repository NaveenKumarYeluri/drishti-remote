using System.Reflection;

namespace DrishtiRemote.App.Services;

public static class AppInfo
{
    public const string Name = "Drishti Remote";

    public static string Version { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        // Release builds stamp the git tag version (for example 0.1.0-preview.2) into the
        // informational version; strip the source revision metadata appended by the SDK.
        var informational = typeof(AppInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            var clean = (plus >= 0 ? informational[..plus] : informational).Trim();
            if (clean.Length > 0)
            {
                return clean;
            }
        }

        return typeof(AppInfo).Assembly.GetName().Version is { } version
            ? $"{version.Major}.{version.Minor}.{version.Build}"
            : "0.1.0";
    }
}
