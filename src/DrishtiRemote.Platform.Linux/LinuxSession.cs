namespace DrishtiRemote.Platform.Linux;

public enum LinuxDesktopKind
{
    Unknown,
    X11,
    Wayland,
}

/// <summary>Snapshot of the current Linux graphical session environment.</summary>
public sealed record LinuxSessionInfo(
    LinuxDesktopKind Kind,
    string? SessionType,
    bool HasDisplay,
    bool HasWaylandDisplay,
    string? CurrentDesktop)
{
    public string PlatformName => "linux";
}

/// <summary>Detects whether Drishti Remote is running in an X11 or Wayland session.</summary>
public static class LinuxSession
{
    public static LinuxSessionInfo Detect(Func<string, string?>? getEnvironment = null)
    {
        getEnvironment ??= Environment.GetEnvironmentVariable;
        var sessionType = (getEnvironment("XDG_SESSION_TYPE") ?? string.Empty).Trim();
        var waylandDisplay = getEnvironment("WAYLAND_DISPLAY");
        var display = getEnvironment("DISPLAY");
        var currentDesktop = getEnvironment("XDG_CURRENT_DESKTOP");
        var hasWayland = !string.IsNullOrWhiteSpace(waylandDisplay);
        var hasDisplay = !string.IsNullOrWhiteSpace(display);

        LinuxDesktopKind kind;
        if (string.Equals(sessionType, "x11", StringComparison.OrdinalIgnoreCase))
        {
            kind = LinuxDesktopKind.X11;
        }
        else if (string.Equals(sessionType, "wayland", StringComparison.OrdinalIgnoreCase))
        {
            kind = LinuxDesktopKind.Wayland;
        }
        else if (hasWayland)
        {
            kind = LinuxDesktopKind.Wayland;
        }
        else if (hasDisplay)
        {
            kind = LinuxDesktopKind.X11;
        }
        else
        {
            kind = LinuxDesktopKind.Unknown;
        }

        return new LinuxSessionInfo(kind, sessionType, hasDisplay, hasWayland, currentDesktop);
    }

    public static LinuxSessionInfo Current => Detect();
}
