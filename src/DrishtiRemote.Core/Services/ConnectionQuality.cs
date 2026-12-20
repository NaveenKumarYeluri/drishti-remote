namespace DrishtiRemote.Core.Services;

/// <summary>Coarse connection health derived from viewer round-trip ping time.</summary>
public enum ConnectionQuality
{
    Unknown = 0,
    Excellent,
    Good,
    Fair,
    Poor,
}

/// <summary>Thresholds that map round-trip latency to a user-facing quality label.</summary>
public static class ConnectionQualityRules
{
    /// <summary>At or below this RTT the session is considered excellent (40 ms).</summary>
    public const int ExcellentMaxRttMs = 40;

    /// <summary>At or below this RTT the session is considered good (100 ms).</summary>
    public const int GoodMaxRttMs = 100;

    /// <summary>At or below this RTT the session is considered fair; anything slower is poor (200 ms).</summary>
    public const int FairMaxRttMs = 200;

    /// <summary>Classifies a measured round-trip time. Non-positive values mean no ping response yet.</summary>
    public static ConnectionQuality Classify(int roundTripMs)
    {
        if (roundTripMs <= 0)
        {
            return ConnectionQuality.Unknown;
        }

        if (roundTripMs <= ExcellentMaxRttMs)
        {
            return ConnectionQuality.Excellent;
        }

        if (roundTripMs <= GoodMaxRttMs)
        {
            return ConnectionQuality.Good;
        }

        if (roundTripMs <= FairMaxRttMs)
        {
            return ConnectionQuality.Fair;
        }

        return ConnectionQuality.Poor;
    }

    public static string Label(ConnectionQuality quality) => quality switch
    {
        ConnectionQuality.Excellent => "Excellent",
        ConnectionQuality.Good => "Good",
        ConnectionQuality.Fair => "Fair",
        ConnectionQuality.Poor => "Poor",
        _ => "Unknown",
    };
}
