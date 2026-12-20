using System.Globalization;
using System.Text;
using DrishtiRemote.Core.Services;

namespace DrishtiRemote.App.Services;

/// <summary>Snapshot of a viewer session's connection and stream health, printable for clipboard reports.</summary>
public sealed record SessionDiagnostics
{
    public string AppVersion { get; init; } = "unknown";
    public string HostName { get; init; } = "unknown";
    public string Transport { get; init; } = "unknown";
    public string Authentication { get; init; } = "unknown";
    public bool Connected { get; init; }
    public int RoundTripMs { get; init; }
    public int FrameWidth { get; init; }
    public int FrameHeight { get; init; }
    public int Fps { get; init; }
    public long FramesReceived { get; init; }
    public long BytesReceived { get; init; }
    public TimeSpan Duration { get; init; }
    public DateTimeOffset GeneratedAtUtc { get; init; }

    public ConnectionQuality Quality => ConnectionQualityRules.Classify(RoundTripMs);

    /// <summary>Plain-text report suitable for pasting into a bug report or chat.</summary>
    public string ToText()
    {
        var qualityLabel = ConnectionQualityRules.Label(Quality);
        var rtt = RoundTripMs.ToString(CultureInfo.InvariantCulture);
        var fps = Fps.ToString(CultureInfo.InvariantCulture);
        var frames = FramesReceived.ToString(CultureInfo.InvariantCulture);

        var builder = new StringBuilder();
        builder.AppendLine("Drishti Remote session diagnostics");
        builder.AppendLine("Generated: " + GeneratedAtUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        builder.AppendLine("App version: " + (string.IsNullOrWhiteSpace(AppVersion) ? "unknown" : AppVersion));
        builder.AppendLine("Status: " + (Connected ? "Connected" : "Disconnected"));
        builder.AppendLine("Host: " + (string.IsNullOrWhiteSpace(HostName) ? "unknown" : HostName));
        builder.AppendLine("Transport: " + (string.IsNullOrWhiteSpace(Transport) ? "unknown" : Transport));
        builder.AppendLine("Authentication: " + (string.IsNullOrWhiteSpace(Authentication) ? "unknown" : Authentication));
        builder.AppendLine(RoundTripMs > 0
            ? $"Quality: {qualityLabel} (RTT {rtt} ms)"
            : "Quality: Unknown (no ping response yet)");
        builder.AppendLine(FrameWidth > 0 && FrameHeight > 0
            ? $"Stream: {FrameWidth.ToString(CultureInfo.InvariantCulture)}x{FrameHeight.ToString(CultureInfo.InvariantCulture)} at {fps} fps"
            : "Stream: waiting for video");
        builder.AppendLine($"Received: {frames} frames, {FormatBytes(BytesReceived)}");
        builder.AppendLine("Duration: " + FormatDuration(Duration));
        return builder.ToString().TrimEnd();
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        if (bytes < 1024)
        {
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }

        string[] units = ["KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        value /= 1024;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value:0.0} {units[unit]}");
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        var hours = (int)duration.TotalHours;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{duration.Minutes:00}:{duration.Seconds:00}");
    }
}
