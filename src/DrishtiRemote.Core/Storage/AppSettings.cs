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
    public DateTime LastConnectedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Persistent application settings stored as JSON in %APPDATA%\DrishtiRemote\settings.json.</summary>
public sealed class AppSettings
{
    public const string DefaultRelayUrl = "ws://127.0.0.1:47800";
    public const int DefaultDirectPort = 47821;

    public int SchemaVersion { get; set; } = 1;
    public string DeviceId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ControllerName { get; set; } = string.Empty;
    public string RelayUrl { get; set; } = DefaultRelayUrl;
    public bool AllowIncoming { get; set; } = true;
    public bool AllowAttended { get; set; } = true;
    public bool EnableRelay { get; set; } = true;
    public bool EnableDirectListener { get; set; } = true;
    public bool EnableLanDiscovery { get; set; } = true;
    public int DirectPort { get; set; } = DefaultDirectPort;
    public bool UnattendedEnabled { get; set; }
    public string? UnattendedSalt { get; set; }
    public string? UnattendedVerifier { get; set; }
    public string Theme { get; set; } = "Dark";
    public int DefaultJpegQuality { get; set; } = 72;
    public int DefaultMaxFps { get; set; } = 18;
    public double DefaultScale { get; set; } = 1.0;
    public bool StartWithWindows { get; set; }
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
            var verifier = Convert.FromBase64String(UnattendedVerifier);
            if (salt.Length < 8 || verifier.Length != Srp.PublicKeySize)
            {
                return null;
            }

            return new SrpVerifier(salt, verifier);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Hashes a new unattended password into a stored SRP verifier. The plaintext password is not retained.</summary>
    public void SetUnattendedPassword(string password)
    {
        var verifier = Srp.CreateVerifier(Srp.DefaultIdentity, password);
        UnattendedSalt = Convert.ToBase64String(verifier.Salt);
        UnattendedVerifier = Convert.ToBase64String(verifier.Verifier);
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
        DirectPort = DirectPort is >= 1024 and <= 65535 ? DirectPort : DefaultDirectPort;
        DefaultJpegQuality = Math.Clamp(DefaultJpegQuality, 30, 95);
        DefaultMaxFps = Math.Clamp(DefaultMaxFps, 5, 30);
        DefaultScale = double.IsFinite(DefaultScale) ? Math.Clamp(DefaultScale, 0.25, 1.0) : 1.0;
        Theme = Theme is "Dark" or "Light" or "System" ? Theme : "Dark";
        History ??= [];
        SavedDevices ??= [];

        if (History.Count > 100)
        {
            History.RemoveRange(100, History.Count - 100);
        }

        if (UnattendedEnabled && GetUnattendedVerifier() is null)
        {
            ClearUnattendedPassword();
        }
    }

    private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
}
