using DrishtiRemote.App.Services;
using DrishtiRemote.Core.Services;

namespace DrishtiRemote.Tests.App;

public class ConnectionQualityTests
{
    [Theory]
    [InlineData(0, ConnectionQuality.Unknown)]
    [InlineData(-25, ConnectionQuality.Unknown)]
    [InlineData(1, ConnectionQuality.Excellent)]
    [InlineData(40, ConnectionQuality.Excellent)]
    [InlineData(41, ConnectionQuality.Good)]
    [InlineData(100, ConnectionQuality.Good)]
    [InlineData(101, ConnectionQuality.Fair)]
    [InlineData(200, ConnectionQuality.Fair)]
    [InlineData(201, ConnectionQuality.Poor)]
    [InlineData(9999, ConnectionQuality.Poor)]
    public void Classify_UsesRoundTripThresholds(int rttMs, ConnectionQuality expected)
    {
        Assert.Equal(expected, ConnectionQualityRules.Classify(rttMs));
    }

    [Fact]
    public void Classify_ThresholdsAreOrdered()
    {
        Assert.True(ConnectionQualityRules.ExcellentMaxRttMs < ConnectionQualityRules.GoodMaxRttMs);
        Assert.True(ConnectionQualityRules.GoodMaxRttMs < ConnectionQualityRules.FairMaxRttMs);
    }

    [Theory]
    [InlineData(ConnectionQuality.Unknown, "Unknown")]
    [InlineData(ConnectionQuality.Excellent, "Excellent")]
    [InlineData(ConnectionQuality.Good, "Good")]
    [InlineData(ConnectionQuality.Fair, "Fair")]
    [InlineData(ConnectionQuality.Poor, "Poor")]
    public void Label_ReturnsDisplayName(ConnectionQuality quality, string expected)
    {
        Assert.Equal(expected, ConnectionQualityRules.Label(quality));
    }
}

public class SessionDiagnosticsTests
{
    [Theory]
    [InlineData(-1, "0 B")]
    [InlineData(0, "0 B")]
    [InlineData(1, "1 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1024L * 1024, "1.0 MB")]
    [InlineData(1024L * 1024 + 512L * 1024, "1.5 MB")]
    [InlineData(5L * 1024 * 1024 * 1024, "5.0 GB")]
    [InlineData(2L * 1024 * 1024 * 1024 * 1024, "2.0 TB")]
    public void FormatBytes_UsesBinaryUnits(long bytes, string expected)
    {
        Assert.Equal(expected, SessionDiagnostics.FormatBytes(bytes));
    }

    [Theory]
    [InlineData(0, "00:00:00")]
    [InlineData(-5, "00:00:00")]
    [InlineData(5, "00:00:05")]
    [InlineData(62, "00:01:02")]
    [InlineData(3663, "01:01:03")]
    [InlineData(3663.9, "01:01:03")]
    [InlineData(26 * 3600, "26:00:00")]
    public void FormatDuration_UsesHoursMinutesSeconds(double seconds, string expected)
    {
        Assert.Equal(expected, SessionDiagnostics.FormatDuration(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void ToText_IncludesAllSessionFields()
    {
        var diagnostics = new SessionDiagnostics
        {
            AppVersion = "0.1.0",
            HostName = "Office PC",
            Transport = "Relay connection",
            Authentication = "One-time code",
            Connected = true,
            RoundTripMs = 48,
            FrameWidth = 1920,
            FrameHeight = 1080,
            Fps = 18,
            FramesReceived = 1234,
            BytesReceived = 1536L * 1024,
            Duration = new TimeSpan(1, 2, 3),
            GeneratedAtUtc = new DateTimeOffset(2026, 12, 20, 0, 15, 30, TimeSpan.Zero),
        };

        Assert.Equal(ConnectionQuality.Good, diagnostics.Quality);
        Assert.Equal(
            new[]
            {
                "Drishti Remote session diagnostics",
                "Generated: 2026-12-20 00:15:30 UTC",
                "App version: 0.1.0",
                "Status: Connected",
                "Host: Office PC",
                "Transport: Relay connection",
                "Authentication: One-time code",
                "Quality: Good (RTT 48 ms)",
                "Stream: 1920x1080 at 18 fps",
                "Received: 1234 frames, 1.5 MB",
                "Duration: 01:02:03",
            },
            diagnostics.ToText().Split(Environment.NewLine));
    }

    [Fact]
    public void ToText_ShowsWaitingStateWhenNoVideoOrPingYet()
    {
        var diagnostics = new SessionDiagnostics
        {
            AppVersion = "",
            HostName = " ",
            Transport = null!,
            Authentication = "",
            Connected = false,
            RoundTripMs = 0,
            GeneratedAtUtc = new DateTimeOffset(2026, 12, 20, 5, 45, 5, TimeSpan.FromHours(5.5)),
        };

        Assert.Equal(ConnectionQuality.Unknown, diagnostics.Quality);
        Assert.Equal(
            new[]
            {
                "Drishti Remote session diagnostics",
                "Generated: 2026-12-20 00:15:05 UTC",
                "App version: unknown",
                "Status: Disconnected",
                "Host: unknown",
                "Transport: unknown",
                "Authentication: unknown",
                "Quality: Unknown (no ping response yet)",
                "Stream: waiting for video",
                "Received: 0 frames, 0 B",
                "Duration: 00:00:00",
            },
            diagnostics.ToText().Split(Environment.NewLine));
    }

    [Theory]
    [InlineData(25, "Excellent")]
    [InlineData(75, "Good")]
    [InlineData(150, "Fair")]
    [InlineData(400, "Poor")]
    public void ToText_ReportsQualityLabelForRoundTrip(int rttMs, string expectedLabel)
    {
        var diagnostics = new SessionDiagnostics
        {
            Connected = true,
            RoundTripMs = rttMs,
            FrameWidth = 1280,
            FrameHeight = 720,
            GeneratedAtUtc = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero),
        };

        var text = diagnostics.ToText();
        Assert.Contains($"Quality: {expectedLabel} (RTT {rttMs} ms)", text);
        Assert.Contains("Stream: 1280x720 at 0 fps", text);
        Assert.DoesNotContain("\r\r", text);
    }
}
