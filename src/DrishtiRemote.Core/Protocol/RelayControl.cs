namespace DrishtiRemote.Core.Protocol;

/// <summary>
/// Loopback-only lifecycle control for a relay server launched by the Windows app.
/// The server maps the endpoint only when a per-launch token is configured.
/// </summary>
public static class RelayControl
{
    public const string TokenHeader = "X-Drishti-Control-Token";
    public const string TokenEnvironmentVariable = "DRISHTI_CONTROL_TOKEN";
    public const string Path = "/internal/control";
    public const string ActionPause = "pause";
    public const string ActionResume = "resume";
    public const string ActionShutdown = "shutdown";
    public const string ServiceName = "drishti-relay";
}
