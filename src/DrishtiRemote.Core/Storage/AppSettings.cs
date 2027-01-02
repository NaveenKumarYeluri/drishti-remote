using System.Globalization;
using System.Security.Cryptography;
using DrishtiRemote.Core.Security;

namespace DrishtiRemote.Core.Storage;

public sealed class SessionHistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Direction { get; set; } = "incoming";
    public string PeerName { get; set; } = "Unknown device";
    public string Mode { get; set; } = "relay";
    public string AuthMode { get; set; } = "code";
    public string Outcome { get; set; } = "completed";
    public int DurationSeconds { get; set; }
}

public sealed class SavedDevice
{
    public string DeviceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Mode { get; set; } = "relay";
    public string? DirectAddress { get; set; }
    /// <summary>Optional per-device relay server override; null/empty means use the app's default relay URL.</summary>
    public string? RelayUrl { get; set; }
    /// <summary>Optional address-book group name; empty means ungrouped.</summary>
    public string Group { get; set; } = string.Empty;
    public bool IsFavorite { get; set; }
    public DateTime LastConnectedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Persistent application settings stored as JSON in %APPDATA%\DrishtiRemote\settings.json.</summary>
public sealed class AppSettings
{
    public const string DefaultRelayUrl = "ws://127.0.0.1:47800";
    public const int DefaultDirectPort = 47821;
    public const int MaxSavedDevices = 50;
    public const int MaxSavedDeviceNameLength = 64;
    public const int MaxSavedDeviceGroupLength = 32;
    public const string UpdateFrequencyDaily = "Daily";
    public const string UpdateFrequencyWeekly = "Weekly";
    public const string UpdateFrequencyMonthly = "Monthly";
    public const string UpdateFrequencyCustomDays = "Custom days";
    public const int MinUpdateCustomDays = 1;
    public const int MaxUpdateCustomDays = 365;
    public const int DefaultUpdateCustomDays = 14;
    public const int MaxSkippedUpdateVersionLength = 64;
    public const int DefaultRecordingListLimit = 10;
    public const int MinRecordingListLimit = 1;
    public const int MaxRecordingListLimit = 500;
    public const int MaxLogKeepFiles = 5;

    public int SchemaVersion { get; set; } = 1;
    public string DeviceId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ControllerName { get; set; } = string.Empty;
    public string RelayUrl { get; set; } = DefaultRelayUrl;
    /// <summary>Optional HTTP proxy URL (http:// or https://) for relay WebSocket connections; empty uses a direct connection.</summary>
    public string ProxyUrl { get; set; } = string.Empty;
    public bool AllowIncoming { get; set; } = true;
    public bool AllowAttended { get; set; } = true;
    public bool EnableRelay { get; set; } = true;
    public bool EnableDirectListener { get; set; } = true;
    public bool EnableLanDiscovery { get; set; } = true;
    /// <summary>Try direct UDP hole punching through the relay server before falling back to relayed transport.</summary>
    public bool EnableP2P { get; set; } = true;
    /// <summary>Off by default: the host user opts in to sharing system audio output with controllers.</summary>
    public bool ShareAudio { get; set; }
    /// <summary>
    /// Off by default: regular files sent by controllers ask the host user before saving.
    /// Clipboard copied-file batches always sync automatically.
    /// </summary>
    public bool AutoAcceptFiles { get; set; }
    public int DirectPort { get; set; } = DefaultDirectPort;
    public bool UnattendedEnabled { get; set; }
    public string? UnattendedSalt { get; set; }
    public string? UnattendedVerifier { get; set; }
    public string Theme { get; set; } = "Dark";
    public int DefaultJpegQuality { get; set; } = 72;
    public int DefaultMaxFps { get; set; } = 18;
    public double DefaultScale { get; set; } = 1.0;
    public bool StartWithWindows { get; set; }
    /// <summary>Maximum number of recent recordings listed in the app; older files stay in the folder.</summary>
    public int RecordingListLimit { get; set; } = DefaultRecordingListLimit;
    /// <summary>Default age in days for the Logs page "delete older than" action.</summary>
    public int LogDeleteDays { get; set; } = 7;
    /// <summary>Default file count for the Logs page "keep latest" action.</summary>
    public int LogKeepFiles { get; set; } = 5;
    /// <summary>Off by default: the user opts in to automatic update checks from Settings.</summary>
    public bool AutoCheckUpdates { get; set; }
    public string UpdateFrequency { get; set; } = UpdateFrequencyWeekly;
    public int UpdateCustomDays { get; set; } = DefaultUpdateCustomDays;
    public bool UpdateIncludePrereleases { get; set; }
    public bool AutoDownloadUpdates { get; set; }
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public string? SkippedUpdateVersion { get; set; }
    public List<SessionHistoryEntry> History { get; set; } = [];
    public List<SavedDevice> SavedDevices { get; set; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveDisplayName => string.IsNullOrWhiteSpace(DisplayName) ? Environment.MachineName : DisplayName.Trim();

    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveControllerName => string.IsNullOrWhiteSpace(ControllerName) ? Environment.UserName : ControllerName.Trim();

    public static AppSettings CreateDefault()
    {
        return new AppSettings
        {
            DeviceId = GenerateDeviceId(),
            DisplayName = Environment.MachineName,
            ControllerName = string.Empty,
            RelayUrl = DefaultRelayUrl,
        };
    }

    /// <summary>Generates a random 9-digit device ID (first digit non-zero).</summary>
    public static string GenerateDeviceId()
    {
        return RandomNumberGenerator.GetInt32(100_000_000, 1_000_000_000).ToString(CultureInfo.InvariantCulture);
    }

    public static bool IsValidDeviceId(string? deviceId)
    {
        if (deviceId is null || deviceId.Length != 9)
        {
            return false;
        }

        foreach (var ch in deviceId)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    public SrpVerifier? GetUnattendedVerifier()
    {
        if (string.IsNullOrWhiteSpace(UnattendedSalt) || string.IsNullOrWhiteSpace(UnattendedVerifier))
        {
            return null;
        }

        try
        {
            var salt = Convert.FromBase64String(UnattendedSalt);
            if (salt.Length < 8)
            {
                return null;
            }

            var kdf = Srp.KdfSha256V1;
            var iterations = 0;
            var base64Part = UnattendedVerifier.Trim();
            if (base64Part.StartsWith($"{Srp.KdfPbkdf2Sha256V1}:", StringComparison.Ordinal))
            {
                var parts = base64Part.Split(':', 3);
                if (parts.Length != 3 ||
                    !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out iterations) ||
                    iterations is < Srp.MinPbkdf2Iterations or > Srp.MaxPbkdf2Iterations)
                {
                    return null;
                }

                kdf = parts[0];
                base64Part = parts[2];
            }

            var verifier = Convert.FromBase64String(base64Part);
            if (verifier.Length != Srp.PublicKeySize)
            {
                return null;
            }

            return new SrpVerifier(salt, verifier, kdf, iterations);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Hashes a new unattended password into a stored SRP verifier (PBKDF2-HMAC-SHA256). The plaintext password is not retained.</summary>
    public void SetUnattendedPassword(string password)
    {
        var verifier = Srp.CreateVerifier(Srp.DefaultIdentity, password, kdf: Srp.KdfPbkdf2Sha256V1, kdfIterations: Srp.DefaultPbkdf2Iterations);
        UnattendedSalt = Convert.ToBase64String(verifier.Salt);
        UnattendedVerifier = $"{verifier.Kdf}:{verifier.KdfIterations}:{Convert.ToBase64String(verifier.Verifier)}";
        UnattendedEnabled = true;
    }

    public void ClearUnattendedPassword()
    {
        UnattendedEnabled = false;
        UnattendedSalt = null;
        UnattendedVerifier = null;
    }

    public void AddHistory(SessionHistoryEntry entry, int maxEntries = 100)
    {
        History.Insert(0, entry);
        if (History.Count > maxEntries)
        {
            History.RemoveRange(maxEntries, History.Count - maxEntries);
        }
    }

    /// <summary>Repairs missing or out-of-range values after loading an older or hand-edited file.</summary>
    public void Normalize()
    {
        if (!IsValidDeviceId(DeviceId))
        {
            DeviceId = GenerateDeviceId();
        }

        DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? Environment.MachineName : Truncate(DisplayName.Trim(), 64);
        ControllerName = ControllerName is null ? string.Empty : Truncate(ControllerName.Trim(), 64);
        RelayUrl = RelayUrl is null ? DefaultRelayUrl : Truncate(RelayUrl.Trim(), 512);
        var proxyInput = (ProxyUrl ?? string.Empty).Trim();
        ProxyUrl = DrishtiRemote.Core.Transport.ProxyRules.TryNormalizeProxyUrl(proxyInput, out var normalizedProxy) && normalizedProxy is not null
            ? normalizedProxy
            : string.Empty;
        DirectPort = DirectPort is >= 1024 and <= 65535 ? DirectPort : DefaultDirectPort;
        DefaultJpegQuality = Math.Clamp(DefaultJpegQuality, 30, 95);
        DefaultMaxFps = Math.Clamp(DefaultMaxFps, 5, 30);
        DefaultScale = double.IsFinite(DefaultScale) ? Math.Clamp(DefaultScale, 0.25, 1.0) : 1.0;
        Theme = Theme is "Dark" or "Light" or "System" ? Theme : "Dark";
        UpdateFrequency = UpdateFrequency is UpdateFrequencyDaily or UpdateFrequencyWeekly or UpdateFrequencyMonthly or UpdateFrequencyCustomDays
            ? UpdateFrequency
            : UpdateFrequencyWeekly;
        UpdateCustomDays = UpdateCustomDays is >= MinUpdateCustomDays and <= MaxUpdateCustomDays
            ? UpdateCustomDays
            : DefaultUpdateCustomDays;
        RecordingListLimit = Math.Clamp(RecordingListLimit, MinRecordingListLimit, MaxRecordingListLimit);
        LogDeleteDays = Math.Clamp(LogDeleteDays, 1, 365);
        LogKeepFiles = Math.Clamp(LogKeepFiles, 1, MaxLogKeepFiles);
        LastUpdateCheckUtc = LastUpdateCheckUtc?.ToUniversalTime();
        var skippedUpdateVersion = (SkippedUpdateVersion ?? string.Empty).Trim();
        SkippedUpdateVersion = skippedUpdateVersion.Length == 0 || skippedUpdateVersion.Length > MaxSkippedUpdateVersionLength
            ? null
            : skippedUpdateVersion;
        History ??= [];
        SavedDevices ??= [];
        NormalizeSavedDevices(SavedDevices);

        if (History.Count > 100)
        {
            History.RemoveRange(100, History.Count - 100);
        }

        if (UnattendedEnabled && GetUnattendedVerifier() is null)
        {
            ClearUnattendedPassword();
        }
    }

    /// <summary>
    /// Sanitizes saved devices (trims fields, enforces lengths, drops entries without a usable target or with
    /// duplicate mode+target pairs, and caps the list at <see cref="MaxSavedDevices"/>).
    /// </summary>
    public static void NormalizeSavedDevices(List<SavedDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<SavedDevice>(Math.Min(devices.Count, MaxSavedDevices));
        foreach (var device in devices)
        {
            if (device is null || normalized.Count >= MaxSavedDevices)
            {
                continue;
            }

            var isDirect = string.Equals(device.Mode, "direct", StringComparison.OrdinalIgnoreCase);
            var target = (isDirect ? device.DirectAddress : device.DeviceId)?.Trim() ?? string.Empty;
            if (target.Length == 0 || (!isDirect && !IsValidDeviceId(target)))
            {
                continue;
            }

            var key = (isDirect ? "direct" : "relay") + "\n" + target;
            if (!seen.Add(key))
            {
                continue;
            }

            device.Mode = isDirect ? "direct" : "relay";
            if (isDirect)
            {
                device.DirectAddress = target;
                device.RelayUrl = null;
            }
            else
            {
                device.DeviceId = target;
            }

            device.Name = Truncate((device.Name ?? string.Empty).Trim(), MaxSavedDeviceNameLength);
            device.Group = Truncate((device.Group ?? string.Empty).Trim(), MaxSavedDeviceGroupLength);
            var relayUrl = (device.RelayUrl ?? string.Empty).Trim();
            device.RelayUrl = relayUrl.Length == 0 || relayUrl.Length > 512 ? null : relayUrl;
            normalized.Add(device);
        }

        if (normalized.Count != devices.Count)
        {
            devices.Clear();
            devices.AddRange(normalized);
            return;
        }

        for (var i = 0; i < devices.Count; i++)
        {
            if (!ReferenceEquals(devices[i], normalized[i]))
            {
                devices.Clear();
                devices.AddRange(normalized);
                return;
            }
        }
    }

    private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
}
