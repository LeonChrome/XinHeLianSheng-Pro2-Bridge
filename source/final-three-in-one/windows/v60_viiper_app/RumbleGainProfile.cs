namespace Y700Switch2V60Viiper;

/// <summary>Published atomically so a pair of motor blocks always uses the same settings.</summary>
public sealed record RumbleGainProfile
{
    public static RumbleGainProfile Unity { get; } = new();
    public double Master { get; }
    public double Left { get; }
    public double Right { get; }
    public double EffectiveLeft { get; }
    public double EffectiveRight { get; }
    public HdRumbleSide LeftDetail { get; }
    public HdRumbleSide RightDetail { get; }
    public bool IsUnity => EffectiveLeft == 1 && EffectiveRight == 1 && LeftDetail.IsUnity && RightDetail.IsUnity;
    public bool SameOutput(RumbleGainProfile other) =>
        EffectiveLeft == other.EffectiveLeft && EffectiveRight == other.EffectiveRight &&
        LeftDetail == other.LeftDetail && RightDetail == other.RightDetail;
    public string Telemetry => FormattableString.Invariant(
        $"rumble_gain={Master:F2} rumble_left={Left:F2} rumble_right={Right:F2} rumble_effective_left={EffectiveLeft:F4} rumble_effective_right={EffectiveRight:F4} rumble_hd_low_high_boost_soften_left={LeftDetail.Low:F2},{LeftDetail.High:F2},{LeftDetail.Boost:F2},{LeftDetail.Soften:F2} rumble_hd_low_high_boost_soften_right={RightDetail.Low:F2},{RightDetail.High:F2},{RightDetail.Boost:F2},{RightDetail.Soften:F2}");

    public RumbleGainProfile(double master = 1, double left = 1, double right = 1,
        HdRumbleSide? leftDetail = null, HdRumbleSide? rightDetail = null)
    {
        Master = Normalize(master);
        Left = Normalize(left);
        Right = Normalize(right);
        EffectiveLeft = Normalize(Master * Left);
        EffectiveRight = Normalize(Master * Right);
        LeftDetail = leftDetail?.Normalize() ?? HdRumbleSide.Unity;
        RightDetail = rightDetail?.Normalize() ?? HdRumbleSide.Unity;
    }

    private static double Normalize(double value) => double.IsFinite(value) ? Math.Clamp(value,0,3) : 1;
}
