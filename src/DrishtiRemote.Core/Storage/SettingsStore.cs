using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DrishtiRemote.Core.Storage;

/// <summary>Loads/saves <see cref="AppSettings"/> atomically as JSON. Corrupt files are backed up, never fatal.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private readonly object _gate = new();

    public SettingsStore(string? directoryPath = null)
    {
        var baseDir = directoryPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DrishtiRemote");
        DirectoryPath = baseDir;
        FilePath = Path.Combine(baseDir, "settings.json");
    }

    public string DirectoryPath { get; }

    public string FilePath { get; }

    public AppSettings Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    var fresh = AppSettings.CreateDefault();
                    SaveUnlocked(fresh);
                    return fresh;
                }

                var json = File.ReadAllText(FilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (settings is null)
                {
                    throw new JsonException("Settings file contained null.");
                }

                settings.Normalize();
                return settings;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                TryBackupCorruptFile();
                var fresh = AppSettings.CreateDefault();
                try
                {
                    SaveUnlocked(fresh);
                }
                catch
                {
                    // Loading defaults is still preferable to crashing on startup.
                }

                return fresh;
            }
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            settings.Normalize();
            SaveUnlocked(settings);
        }
    }

    private void SaveUnlocked(AppSettings settings)
    {
        Directory.CreateDirectory(DirectoryPath);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var tempPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                    // Best effort on filesystems without POSIX modes.
                }
            }

            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best effort cleanup.
            }

            throw;
        }
    }

    private void TryBackupCorruptFile()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var backup = Path.Combine(DirectoryPath, $"settings.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}.json");
                File.Copy(FilePath, backup, overwrite: true);
            }
        }
        catch
        {
            // Best effort.
        }
    }
}
