using DrishtiRemote.Core.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Storage;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Core.Services;

public enum RelayConnectionState
{
    Disabled,
    Connecting,
    Online,
    Error,
}

/// <summary>Snapshot of the host configuration, built from <see cref="AppSettings"/>.</summary>
public sealed record HostOptions
{
    public string DeviceId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = "Windows PC";
    public string RelayUrl { get; init; } = AppSettings.DefaultRelayUrl;

    /// <summary>Optional HTTP proxy URL for relay WebSocket connections; empty means direct.</summary>
    public string ProxyUrl { get; init; } = string.Empty;
    public bool AllowIncoming { get; init; } = true;
    public bool AllowAttended { get; init; } = true;
    public bool EnableRelay { get; init; } = true;
    public bool EnableDirectListener { get; init; } = true;
    public bool EnableLanDiscovery { get; init; } = true;

    /// <summary>Try direct UDP hole punching when the relay server advertises P2P support; falls back to relay.</summary>
    public bool EnableP2P { get; init; } = true;
    public TimeSpan P2PTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Whether the host shares its system audio output (opt-in; off by default).</summary>
    public bool ShareAudio { get; init; }

    /// <summary>When true, regular controller-sent files are accepted without asking each time.</summary>
    public bool AutoAcceptFiles { get; init; }
    public int DirectPort { get; init; } = AppSettings.DefaultDirectPort;

    /// <summary>Interface the direct TCP listener binds to. Defaults to all interfaces; tests use loopback.</summary>
    public System.Net.IPAddress ListenAddress { get; init; } = System.Net.IPAddress.Any;
    public SrpVerifier? UnattendedVerifier { get; init; }
    public int DefaultJpegQuality { get; init; } = 72;
    public int DefaultMaxFps { get; init; } = 18;
    public double DefaultScale { get; init; } = 1.0;
    public int LanDiscoveryPort { get; init; } = LanDiscoveryProtocol.DefaultUdpPort;
    public TimeSpan CodeRotationInterval { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan ApprovalTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public string Platform { get; init; } = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "unknown";
    public string Version { get; init; } = "0.1.0";

    /// <summary>Folder where controller-sent files are saved. Defaults to Downloads\DrishtiRemote; tests override it.</summary>
    public string? ReceivedFilesDirectory { get; init; }

    public static HostOptions FromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new HostOptions
        {
            DeviceId = settings.DeviceId,
            DisplayName = settings.EffectiveDisplayName,
            RelayUrl = settings.RelayUrl,
            ProxyUrl = settings.ProxyUrl,
            AllowIncoming = settings.AllowIncoming,
            AllowAttended = settings.AllowAttended,
            EnableRelay = settings.EnableRelay,
            EnableDirectListener = settings.EnableDirectListener,
            EnableLanDiscovery = settings.EnableLanDiscovery,
            EnableP2P = settings.EnableP2P,
            ShareAudio = settings.ShareAudio,
            AutoAcceptFiles = settings.AutoAcceptFiles,
            DirectPort = settings.DirectPort,
            UnattendedVerifier = settings.UnattendedEnabled ? settings.GetUnattendedVerifier() : null,
            DefaultJpegQuality = settings.DefaultJpegQuality,
            DefaultMaxFps = settings.DefaultMaxFps,
            DefaultScale = settings.DefaultScale,
        };
    }
}

public sealed record ActiveHostSession(
    Guid Id,
    string ControllerName,
    string AuthMode,
    TransportKind TransportKind,
    DateTimeOffset ConnectedAtUtc,
    bool ViewOnly = false,
    int UnreadChatCount = 0)
{
    public bool IsUnattended => AuthMode == ControlTypes.AuthPassword;

    public string TransportLabel => TransportKind switch
    {
        TransportKind.Relay => "Relay",
        TransportKind.DirectUdp => "Direct P2P",
        _ => "Direct",
    };

    public string AuthLabel => IsUnattended ? "Unattended password" : "One-time code";

    public bool CanOfferFiles => !ViewOnly;

    public bool HasUnreadChat => UnreadChatCount > 0;

    public string ChatButtonText => UnreadChatCount > 0 ? $"Chat ({UnreadChatCount})" : "Chat";

    public string Subtitle => $"{TransportLabel} · {AuthLabel}{(ViewOnly ? " · View only" : string.Empty)}";
}

public sealed record HostStatus
{
    public bool Running { get; init; }
    public bool AcceptingConnections { get; init; }
    public string DeviceId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool DirectListening { get; init; }
    public int DirectPort { get; init; }
    public string? DirectError { get; init; }
    public RelayConnectionState RelayState { get; init; }
    public string? RelayMessage { get; init; }

    /// <summary>True when the relay is enabled/configured and a manual "Check relay" attempt can start.</summary>
    public bool CanCheckRelay { get; init; }
    public bool LanDiscoveryActive { get; init; }
    public string SecurityCode { get; init; } = string.Empty;
    public DateTimeOffset SecurityCodeExpiresAtUtc { get; init; }
    public IReadOnlyList<ActiveHostSession> Sessions { get; init; } = [];
    public IReadOnlyList<DiscoveredDevice> LanDevices { get; init; } = [];
}

/// <summary>
/// A pending host-approval request raised through <see cref="HostService.ConsentRequested"/>.
/// The UI shows a dialog and calls <see cref="Allow"/> or <see cref="Deny"/>; the handshake
/// denies automatically if the decision is not made before the approval timeout.
/// </summary>
public sealed class ConsentPrompt
{
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal ConsentPrompt(AuthContext context, DateTimeOffset expiresAtUtc)
    {
        ControllerName = context.ControllerName;
        AuthMode = context.AuthMode;
        TransportKind = context.TransportKind;
        ViewOnly = context.ViewOnly;
        ExpiresAtUtc = expiresAtUtc;
    }

    public string ControllerName { get; }

    public string AuthMode { get; }

    public TransportKind TransportKind { get; }

    /// <summary>True when the controller requested a view-only session (no input, clipboard, or file transfer).</summary>
    public bool ViewOnly { get; }

    public DateTimeOffset ExpiresAtUtc { get; }

    public Task<bool> Decision => _decision.Task;

    public bool IsCompleted => _decision.Task.IsCompleted;

    public void Allow() => _decision.TrySetResult(true);

    public void Deny() => _decision.TrySetResult(false);

    internal async Task<bool> WaitForDecisionAsync(CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false),
            _decision);
        return await _decision.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// A regular file offered by a controller and waiting for the host user to accept or decline.
/// Clipboard copied-file batches bypass this prompt and sync automatically.
/// </summary>
public sealed class HostFileOfferPrompt
{
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal HostFileOfferPrompt(
        string controllerName,
        Guid transferId,
        string fileName,
        long fileSize,
        long resumeOffset,
        DateTimeOffset expiresAtUtc)
    {
        ControllerName = controllerName;
        TransferId = transferId;
        FileName = fileName;
        FileSize = fileSize;
        ResumeOffset = resumeOffset;
        ExpiresAtUtc = expiresAtUtc;
    }

    public string ControllerName { get; }
    public Guid TransferId { get; }
    public string FileName { get; }
    public long FileSize { get; }
    public long ResumeOffset { get; }
    public bool IsResume => ResumeOffset > 0;
    public DateTimeOffset ExpiresAtUtc { get; }

    /// <summary>Set by <see cref="Accept"/>; trusts this controller for the rest of the session.</summary>
    public bool AutoAcceptForSession { get; private set; }

    public Task<bool> Decision => _decision.Task;

    public bool IsCompleted => _decision.Task.IsCompleted;

    public void Accept(bool autoAcceptForSession = false)
    {
        AutoAcceptForSession = autoAcceptForSession;
        _decision.TrySetResult(true);
    }

    public void Decline() => _decision.TrySetResult(false);

    internal void Cancel() => _decision.TrySetResult(false);

    internal async Task<bool> WaitForDecisionAsync(CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false),
            _decision);
        return await _decision.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
