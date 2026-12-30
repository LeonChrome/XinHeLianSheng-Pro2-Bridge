using System;

namespace Y700Switch2V60Viiper;

/// <summary>Playable input, near-target retention and high-rate acceptance are distinct.</summary>
public static class Pro2GameplayRatePolicy
{
    public const double RecommendedMinimumHz = 60;
    public const double NearTargetHz = 120;
    public const double HighRateAcceptanceHz = 128;

    // Output needs one fresh real frame. A frequency is undefined at frame one.
    public static bool CanPlay(bool running, bool connected, uint fd2Count, uint parsedCount,
        double lastInputAgeMs) => running && connected && fd2Count > 0 && parsedCount > 0 &&
        double.IsFinite(lastInputAgeMs) && lastInputAgeMs >= 0 && lastInputAgeMs < 500;
}
