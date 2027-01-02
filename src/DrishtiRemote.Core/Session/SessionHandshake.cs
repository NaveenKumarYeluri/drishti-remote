using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Core.Session;

public sealed class HostAuthOptions
{
    public string Identity { get; init; } = Srp.DefaultIdentity;
    public bool AllowAttended { get; init; } = true;
    public bool AllowUnattended { get; init; }
    public SrpVerifier? UnattendedVerifier { get; init; }

    /// <summary>Returns the current one-time code (raw or formatted). Called once when an attended challenge is built.</summary>
    public Func<string>? OneTimeCodeProvider { get; init; }
}

public sealed record AuthContext(string ControllerName, string AuthMode, TransportKind TransportKind, bool IsUnattended, bool ViewOnly = false, bool SupportsAdpcmAudio = false);

public sealed record HostHandshakeResult
{
    public bool Success { get; init; }
    public SecureSession? Session { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string AuthMode { get; init; } = ControlTypes.AuthCode;
    public string ControllerName { get; init; } = "Controller";
    public bool IsUnattended { get; init; }
    public bool ViewOnly { get; init; }
    public bool ControllerSupportsAdpcmAudio { get; init; }

    public static HostHandshakeResult Fail(string code, string? message = null, string authMode = ControlTypes.AuthCode, string controllerName = "Controller") =>
        new() { Success = false, ErrorCode = code, ErrorMessage = message ?? HandshakeErrors.ToUserMessage(code), AuthMode = authMode, ControllerName = controllerName };
}

public sealed record ControllerHandshakeResult
{
    public bool Success { get; init; }
    public SecureSession? Session { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public bool ViewOnly { get; init; }

    public static ControllerHandshakeResult Fail(string code, string? message = null) =>
        new() { Success = false, ErrorCode = code, ErrorMessage = message ?? HandshakeErrors.ToUserMessage(code) };
}

public static class HandshakeErrors
{
    public const string InvalidRequest = "invalid_request";
    public const string VersionUnsupported = "version_unsupported";
    public const string ConnectionsDisabled = "connections_disabled";
    public const string UnattendedDisabled = "unattended_disabled";
    public const string AuthFailed = "auth_failed";
    public const string Rejected = "rejected";
    public const string ApprovalTimeout = "approval_timeout";
    public const string Timeout = "timeout";
    public const string ProtocolError = "protocol_error";
    public const string ConnectionClosed = "connection_closed";
    public const string MissingCredentials = "missing_credentials";

    public static string ToUserMessage(string? code) => code switch
    {
        AuthFailed => "The security code or password is incorrect.",
        Rejected => "The remote user denied the connection request.",
        ApprovalTimeout => "The remote user did not respond to the connection request in time.",
        ConnectionsDisabled => "The remote device is not accepting connections right now.",
        UnattendedDisabled => "Unattended access is not enabled on the remote device. Use its one-time code instead.",
        Timeout => "The connection timed out. Check the address and network, then try again.",
        ConnectionClosed => "The connection was closed before the session could start.",
        MissingCredentials => "Enter the security code or password.",
        VersionUnsupported => "The remote device is running an incompatible protocol version.",
        ProtocolError => "The remote device sent an unexpected response.",
        _ => "The connection could not be established.",
    };
}

/// <summary>
/// SRP-6a handshake carried over the pre-session text channel, independent of transport.
/// Both direct TCP and relayed sessions use the exact same sequence.
/// </summary>
public static class SessionHandshake
{
    public const int ProtocolVersion = 1;
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan DefaultApprovalTimeout = TimeSpan.FromSeconds(90);

    private sealed record WireError(string Code, string? Message);

    public static async Task<HostHandshakeResult> AcceptAsHostAsync(
        ITransport transport,
        HostAuthOptions options,
        Func<AuthContext, CancellationToken, Task<bool>> approveAsync,
        CancellationToken cancellationToken = default,
        TimeSpan? handshakeTimeout = null,
        TimeSpan? approvalTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(approveAsync);

        var controllerName = "Controller";
        var authMode = ControlTypes.AuthCode;

        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeCts.CancelAfter(handshakeTimeout ?? DefaultHandshakeTimeout);
        var ct = handshakeCts.Token;

        try
        {
            // 1. Controller hello
            var hello = await ReceiveTextAsync(transport, ct).ConfigureAwait(false);
            if (hello is null)
            {
                return HostHandshakeResult.Fail(HandshakeErrors.ConnectionClosed, authMode: authMode);
            }

            using var helloDoc = ParseObject(hello);
            if (helloDoc is null || GetString(helloDoc.RootElement, "t") != "hello")
            {
                await TrySendErrorAsync(transport, HandshakeErrors.InvalidRequest, "Expected hello.", ct).ConfigureAwait(false);
                return HostHandshakeResult.Fail(HandshakeErrors.InvalidRequest);
            }

            var version = GetInt(helloDoc.RootElement, "v");
            if (version != ProtocolVersion)
            {
                await TrySendErrorAsync(transport, HandshakeErrors.VersionUnsupported, "Unsupported protocol version.", ct).ConfigureAwait(false);
                return HostHandshakeResult.Fail(HandshakeErrors.VersionUnsupported);
            }

            controllerName = SanitizeName(GetString(helloDoc.RootElement, "name"));
            var requestedViewOnly = GetBool(helloDoc.RootElement, "viewOnly");
            var supportsAdpcmAudio = GetBool(helloDoc.RootElement, "supportsAdpcmAudio");
            var supportsP2PRekey = GetBool(helloDoc.RootElement, "supportsP2PRekey");
            var supportedKdfs = GetStringArray(helloDoc.RootElement, "supportedKdfs");
            var requestedAuth = GetString(helloDoc.RootElement, "auth");
            if (requestedAuth != ControlTypes.AuthCode && requestedAuth != ControlTypes.AuthPassword)
            {
                await TrySendErrorAsync(transport, HandshakeErrors.InvalidRequest, "Unknown authentication mode.", ct).ConfigureAwait(false);
                return HostHandshakeResult.Fail(HandshakeErrors.InvalidRequest, controllerName: controllerName);
            }

            authMode = requestedAuth;
            var isUnattended = authMode == ControlTypes.AuthPassword;
            SrpVerifier verifier;

            // 2. Choose the verifier and send the SRP challenge
            if (isUnattended)
            {
                if (!options.AllowUnattended || options.UnattendedVerifier is null)
                {
                    await TrySendErrorAsync(transport, HandshakeErrors.UnattendedDisabled, "Unattended access is not enabled.", ct).ConfigureAwait(false);
                    return HostHandshakeResult.Fail(HandshakeErrors.UnattendedDisabled, authMode: authMode, controllerName: controllerName);
                }

                verifier = options.UnattendedVerifier;
                if (verifier.Kdf == Srp.KdfPbkdf2Sha256V1 && !supportedKdfs.Contains(Srp.KdfPbkdf2Sha256V1))
                {
                    await TrySendErrorAsync(transport, HandshakeErrors.VersionUnsupported, "Please update your client to connect with this host's unattended password.", ct).ConfigureAwait(false);
                    return HostHandshakeResult.Fail(HandshakeErrors.VersionUnsupported, "Please update your client to connect with this host's unattended password.", authMode: authMode, controllerName: controllerName);
                }
            }
            else
            {
                if (!options.AllowAttended || options.OneTimeCodeProvider is null)
                {
                    await TrySendErrorAsync(transport, HandshakeErrors.ConnectionsDisabled, "Attended connections are disabled.", ct).ConfigureAwait(false);
                    return HostHandshakeResult.Fail(HandshakeErrors.ConnectionsDisabled, authMode: authMode, controllerName: controllerName);
                }

                var code = OneTimeCode.Normalize(options.OneTimeCodeProvider());
                if (code.Length == 0)
                {
                    await TrySendErrorAsync(transport, HandshakeErrors.ConnectionsDisabled, "No one-time code is available.", ct).ConfigureAwait(false);
                    return HostHandshakeResult.Fail(HandshakeErrors.ConnectionsDisabled, authMode: authMode, controllerName: controllerName);
                }

                verifier = Srp.CreateVerifier(options.Identity, code);
            }

            SrpHostSession hostSrp;
            try
            {
                hostSrp = new SrpHostSession(verifier);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                await TrySendErrorAsync(transport, HandshakeErrors.ConnectionsDisabled, "Host credentials are invalid.", ct).ConfigureAwait(false);
                return HostHandshakeResult.Fail(HandshakeErrors.ConnectionsDisabled, authMode: authMode, controllerName: controllerName);
            }

            var challengePayload = new Dictionary<string, object?>
            {
                ["t"] = "challenge",
                ["salt"] = Convert.ToBase64String(hostSrp.Salt),
                ["b"] = Convert.ToBase64String(hostSrp.B),
            };
            if (verifier.Kdf == Srp.KdfPbkdf2Sha256V1)
            {
                challengePayload["kdf"] = verifier.Kdf;
                challengePayload["kdfIterations"] = verifier.KdfIterations;
            }

            await SendJsonAsync(transport, challengePayload, ct).ConfigureAwait(false);

            // 3. Verify the controller's proof
            var proofText = await ReceiveTextAsync(transport, ct).ConfigureAwait(false);
            if (proofText is null)
            {
                return HostHandshakeResult.Fail(HandshakeErrors.ConnectionClosed, authMode: authMode, controllerName: controllerName);
            }

            using var proofDoc = ParseObject(proofText);
            if (proofDoc is null || GetString(proofDoc.RootElement, "t") != "proof")
            {
                await TrySendErrorAsync(transport, HandshakeErrors.InvalidRequest, "Expected proof.", ct).ConfigureAwait(false);
                return HostHandshakeResult.Fail(HandshakeErrors.InvalidRequest, authMode: authMode, controllerName: controllerName);
            }

            var aBytes = TryFromBase64(GetString(proofDoc.RootElement, "a"));
            var m1 = TryFromBase64(GetString(proofDoc.RootElement, "m1"));
            var verified = aBytes is not null && m1 is not null && hostSrp.VerifyClientProof(aBytes, m1);
            if (!verified)
            {
                await TrySendErrorAsync(transport, HandshakeErrors.AuthFailed, "Authentication failed.", ct).ConfigureAwait(false);
                return HostHandshakeResult.Fail(HandshakeErrors.AuthFailed, authMode: authMode, controllerName: controllerName);
            }

            // 4. Send host proof and switch to encrypted session packets
            var shouldRekeyP2P = supportsP2PRekey && transport is IRekeyableUdpTransport;
            var okPayload = new Dictionary<string, object?>
            {
                ["t"] = "ok",
                ["m2"] = Convert.ToBase64String(hostSrp.HostEvidence),
            };
            if (shouldRekeyP2P)
            {
                okPayload["p2pRekey"] = true;
            }

            await SendJsonAsync(transport, okPayload, ct).ConfigureAwait(false);

            var srpKey = hostSrp.SessionKey;
            if (shouldRekeyP2P && transport is IRekeyableUdpTransport hostRekeyable)
            {
                hostRekeyable.RekeySessionToken(srpKey);
            }

            var (c2h, h2c) = Srp.DeriveSessionKeys(srpKey);
            var hostChannel = new SecureChannel(h2c, c2h);
            var session = new SecureSession(transport, hostChannel);

            // 5. Host approval (or automatic accept for verified unattended access)
            bool approved;
            var approvalTimedOut = false;
            if (isUnattended)
            {
                approved = true;
            }
            else
            {
                using var approvalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                approvalCts.CancelAfter(approvalTimeout ?? DefaultApprovalTimeout);
                try
                {
                    var context = new AuthContext(controllerName, authMode, transport.Kind, IsUnattended: false, ViewOnly: requestedViewOnly, SupportsAdpcmAudio: supportsAdpcmAudio);
                    approved = await approveAsync(context, approvalCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (approvalCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    approvalTimedOut = true;
                    approved = false;
                }
                catch (OperationCanceledException)
                {
                    session.Abort();
                    throw;
                }
                catch
                {
                    approved = false;
                }
            }

            if (!approved)
            {
                var code = approvalTimedOut ? HandshakeErrors.ApprovalTimeout : HandshakeErrors.Rejected;
                try
                {
                    using var rejectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    rejectCts.CancelAfter(TimeSpan.FromSeconds(2));
                    await session.SendControlAsync(new ControlMessage { Type = ControlTypes.Rejected, Reason = code }, rejectCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Best effort; controller will also notice the closed connection.
                }

                await session.DisposeAsync().ConfigureAwait(false);
                return HostHandshakeResult.Fail(code, authMode: authMode, controllerName: controllerName);
            }

            // 6. Tell the controller it is in. From here on, everything is AES-GCM encrypted.
            using (var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                acceptCts.CancelAfter(TimeSpan.FromSeconds(10));
                await session.SendControlAsync(new ControlMessage { Type = ControlTypes.Accepted, ViewOnly = requestedViewOnly }, acceptCts.Token).ConfigureAwait(false);
            }

            return new HostHandshakeResult
            {
                Success = true,
                Session = session,
                AuthMode = authMode,
                ControllerName = controllerName,
                IsUnattended = isUnattended,
                ViewOnly = requestedViewOnly,
                ControllerSupportsAdpcmAudio = supportsAdpcmAudio,
            };
        }
        catch (OperationCanceledException) when (handshakeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return HostHandshakeResult.Fail(HandshakeErrors.Timeout, authMode: authMode, controllerName: controllerName);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or JsonException or System.Net.Sockets.SocketException)
        {
            return HostHandshakeResult.Fail(HandshakeErrors.ConnectionClosed, authMode: authMode, controllerName: controllerName);
        }
    }

    public static async Task<ControllerHandshakeResult> ConnectAsControllerAsync(
        ITransport transport,
        string secret,
        string authMode,
        string controllerName,
        CancellationToken cancellationToken = default,
        TimeSpan? handshakeTimeout = null,
        TimeSpan? approvalTimeout = null,
        bool viewOnly = false,
        bool supportsAdpcmAudio = true)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (authMode != ControlTypes.AuthCode && authMode != ControlTypes.AuthPassword)
        {
            throw new ArgumentException("Auth mode must be 'code' or 'password'.", nameof(authMode));
        }

        controllerName = SanitizeName(controllerName);
        secret = authMode == ControlTypes.AuthCode ? OneTimeCode.Normalize(secret) : (secret ?? string.Empty);
        if (string.IsNullOrEmpty(secret))
        {
            return ControllerHandshakeResult.Fail(HandshakeErrors.MissingCredentials);
        }

        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeCts.CancelAfter(handshakeTimeout ?? DefaultHandshakeTimeout);
        var ct = handshakeCts.Token;

        try
        {
            // 1. Say hello, ask for a challenge
            var helloPayload = new Dictionary<string, object?>
            {
                ["t"] = "hello",
                ["v"] = ProtocolVersion,
                ["auth"] = authMode,
                ["name"] = controllerName,
                ["viewOnly"] = viewOnly,
                ["supportsP2PRekey"] = true,
                ["supportedKdfs"] = Srp.SupportedKdfs,
            };
            if (supportsAdpcmAudio)
            {
                helloPayload["supportsAdpcmAudio"] = true;
            }

            await SendJsonAsync(transport, helloPayload, ct).ConfigureAwait(false);

            var challengeText = await ReceiveTextAsync(transport, ct).ConfigureAwait(false);
            if (challengeText is null)
            {
                return ControllerHandshakeResult.Fail(HandshakeErrors.ConnectionClosed);
            }

            using var challengeDoc = ParseObject(challengeText);
            if (challengeDoc is null)
            {
                return ControllerHandshakeResult.Fail(HandshakeErrors.ProtocolError);
            }

            if (GetString(challengeDoc.RootElement, "t") == "error")
            {
                var wireError = ReadWireError(challengeDoc.RootElement);
                return ControllerHandshakeResult.Fail(wireError.Code, wireError.Message);
            }

            if (GetString(challengeDoc.RootElement, "t") != "challenge")
            {
                return ControllerHandshakeResult.Fail(HandshakeErrors.ProtocolError);
            }

            var salt = TryFromBase64(GetString(challengeDoc.RootElement, "salt"));
            var bBytes = TryFromBase64(GetString(challengeDoc.RootElement, "b"));
            if (salt is null || bBytes is null)
            {
                return ControllerHandshakeResult.Fail(HandshakeErrors.ProtocolError);
            }

            var kdf = GetString(challengeDoc.RootElement, "kdf") ?? Srp.KdfSha256V1;
            var kdfIterations = GetInt(challengeDoc.RootElement, "kdfIterations") ?? 0;
            if (kdf == Srp.KdfPbkdf2Sha256V1 && kdfIterations is < Srp.MinPbkdf2Iterations or > Srp.MaxPbkdf2Iterations)
            {
                return ControllerHandshakeResult.Fail(HandshakeErrors.ProtocolError);
            }

            // 2. Compute the proof
            SrpClientSession clientSrp;
            byte[] m1;
            try
            {
                clientSrp = new SrpClientSession(Srp.DefaultIdentity, secret);
                m1 = clientSrp.ComputeProof(salt, bBytes, kdf, kdfIterations);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return ControllerHandshakeResult.Fail(HandshakeErrors.ProtocolError);
            }

            await SendJsonAsync(transport, new Dictionary<string, object?>
            {
                ["t"] = "proof",
                ["a"] = Convert.ToBase64String(clientSrp.A),
                ["m1"] = Convert.ToBase64String(m1),
            }, ct).ConfigureAwait(false);

            // 3. Check host proof
            var okText = await ReceiveTextAsync(transport, ct).ConfigureAwait(false);
            if (okText is null)
            {
                return ControllerHandshakeResult.Fail(HandshakeErrors.ConnectionClosed);
            }

            using var okDoc = ParseObject(okText);
            if (okDoc is null)
            {
                return ControllerHandshakeResult.Fail(HandshakeErrors.ProtocolError);
            }

            if (GetString(okDoc.RootElement, "t") == "error")
            {
                var wireError = ReadWireError(okDoc.RootElement);
                return ControllerHandshakeResult.Fail(wireError.Code, wireError.Message);
            }

            var m2 = TryFromBase64(GetString(okDoc.RootElement, "m2"));
            if (GetString(okDoc.RootElement, "t") != "ok" || m2 is null || !clientSrp.VerifyHostProof(m2))
            {
                return ControllerHandshakeResult.Fail(HandshakeErrors.AuthFailed);
            }

            var srpKey = clientSrp.SessionKey;
            if (GetBool(okDoc.RootElement, "p2pRekey") && transport is IRekeyableUdpTransport controllerRekeyable)
            {
                controllerRekeyable.RekeySessionToken(srpKey);
            }

            var (c2h, h2c) = Srp.DeriveSessionKeys(srpKey);
            var controllerChannel = new SecureChannel(c2h, h2c);
            var session = new SecureSession(transport, controllerChannel);

            // 4. Wait for host approval, encrypted under the fresh session keys.
            using var approvalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            approvalCts.CancelAfter(approvalTimeout ?? DefaultApprovalTimeout);
            SessionPacket? firstPacket;
            try
            {
                firstPacket = await session.ReceiveAsync(approvalCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (approvalCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return ControllerHandshakeResult.Fail(HandshakeErrors.ApprovalTimeout);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or CryptographicException)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return ControllerHandshakeResult.Fail(HandshakeErrors.ConnectionClosed);
            }

            if (firstPacket is SessionPacket.Control { Message.Type: ControlTypes.Accepted } accepted)
            {
                return new ControllerHandshakeResult { Success = true, Session = session, ViewOnly = accepted.Message.ViewOnly ?? false };
            }

            var code = firstPacket is SessionPacket.Control { Message.Type: ControlTypes.Rejected }
                ? firstPacket is SessionPacket.Control c && !string.IsNullOrWhiteSpace(c.Message.Reason) ? c.Message.Reason! : HandshakeErrors.Rejected
                : firstPacket is null ? HandshakeErrors.ConnectionClosed : HandshakeErrors.ProtocolError;

            await session.DisposeAsync().ConfigureAwait(false);
            return ControllerHandshakeResult.Fail(code);
        }
        catch (OperationCanceledException) when (handshakeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return ControllerHandshakeResult.Fail(HandshakeErrors.Timeout);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or JsonException or System.Net.Sockets.SocketException)
        {
            return ControllerHandshakeResult.Fail(HandshakeErrors.ConnectionClosed);
        }
    }

    private static async Task<string?> ReceiveTextAsync(ITransport transport, CancellationToken ct)
    {
        var frame = await transport.ReceiveAsync(ct).ConfigureAwait(false);
        return frame is TransportFrame.Text text ? text.Value : null;
    }

    private static async Task SendJsonAsync(ITransport transport, Dictionary<string, object?> payload, CancellationToken ct)
    {
        await transport.SendTextAsync(JsonSerializer.Serialize(payload), ct).ConfigureAwait(false);
    }

    private static async Task TrySendErrorAsync(ITransport transport, string code, string message, CancellationToken ct)
    {
        try
        {
            await SendJsonAsync(transport, new Dictionary<string, object?>
            {
                ["t"] = "error",
                ["code"] = code,
                ["message"] = message,
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            // Best effort.
        }
    }

    private static JsonDocument? ParseObject(string json)
    {
        try
        {
            var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                return null;
            }

            return doc;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static WireError ReadWireError(JsonElement root)
    {
        var code = GetString(root, "code");
        var message = GetString(root, "message");
        return new WireError(string.IsNullOrWhiteSpace(code) ? HandshakeErrors.ProtocolError : code!, message);
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? GetInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result) ? result : null;

    private static bool GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static HashSet<string> GetStringArray(JsonElement root, string name)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = item.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    result.Add(text);
                }
            }
        }

        return result;
    }

    private static byte[]? TryFromBase64(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Controller";
        }

        var builder = new StringBuilder(Math.Min(name.Length, 64));
        foreach (var ch in name)
        {
            if (char.IsControl(ch) || IsBidiControl(ch))
            {
                continue;
            }

            builder.Append(ch);
        }

        var trimmed = builder.ToString().Trim();
        if (trimmed.Length == 0)
        {
            return "Controller";
        }

        if (trimmed.Length > 64)
        {
            var end = 64;
            if (char.IsHighSurrogate(trimmed[end - 1]))
            {
                end--;
            }

            trimmed = trimmed[..end].TrimEnd();
        }

        return trimmed.Length == 0 ? "Controller" : trimmed;
    }

    private static bool IsBidiControl(char ch) =>
        ch is '\u061C' or '\u200E' or '\u200F'
            or (>= '\u202A' and <= '\u202E')
            or (>= '\u2066' and <= '\u2069');
}
