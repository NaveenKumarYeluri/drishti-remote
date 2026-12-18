namespace DrishtiRemote.App.Services;

public static class AppInfo
{
    public const string Name = "Drishti Remote";

    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}"
            : "0.1.0";
}
