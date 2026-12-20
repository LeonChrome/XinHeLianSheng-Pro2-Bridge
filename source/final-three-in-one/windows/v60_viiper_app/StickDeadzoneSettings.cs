using System;

namespace Y700Switch2V60Viiper;

public enum StickResponse { Linear, Precision, Responsive }

/// <summary>Inner deadzones belong to calibration. Shape the resulting vector only on
/// its way to a consumer, after motion and idle detection have seen the physical state.</summary>
public sealed record StickDeadzoneSettings(double LeftPercent = 4, double RightPercent = 4)
{
    public double LeftAntiPercent { get; init; }
    public double RightAntiPercent { get; init; }
    public StickResponse LeftResponse { get; init; }
    public StickResponse RightResponse { get; init; }

    public static double Normalize(double value) => double.IsFinite(value) ? Math.Clamp(Math.Round(value, 1), 0, 20) : 4;
    public static double NormalizeAnti(double value) => double.IsFinite(value) ? Math.Clamp(Math.Round(value, 1), 0, 50) : 0;
    public static StickResponse NormalizeResponse(StickResponse value) => Enum.IsDefined(value) ? value : StickResponse.Linear;
    public StickDeadzoneSettings Normalize() => this with
    {
        LeftPercent = Normalize(LeftPercent), RightPercent = Normalize(RightPercent),
        LeftAntiPercent = NormalizeAnti(LeftAntiPercent), RightAntiPercent = NormalizeAnti(RightAntiPercent),
        LeftResponse = NormalizeResponse(LeftResponse), RightResponse = NormalizeResponse(RightResponse)
    };

    public string Telemetry => FormattableString.Invariant($"left_percent={LeftPercent:F1} right_percent={RightPercent:F1} left_anti={LeftAntiPercent:F1} right_anti={RightAntiPercent:F1} left_response={LeftResponse} right_response={RightResponse} scope=all_output_modes raw_reports_unchanged=true");

    // Both axes share the same scale factor. A 10% anti-deadzone remains
    // a 10% starting radius even when the curve is non-linear. Leave the
    // square corners above unit radius untouched to retain diagonal travel.
    private static (ushort X, ushort Y) Shape(ushort x, ushort y, double antiPercent, StickResponse response)
    {
        if (antiPercent == 0 && response == StickResponse.Linear) return (x, y);
        const int center = GamepadState.AxisCenter;
        int dx = x - center, dy = y - center;
        double nx = dx / (double)(dx < 0 ? center : GamepadState.AxisMax - center);
        double ny = dy / (double)(dy < 0 ? center : GamepadState.AxisMax - center);
        double radius2 = nx * nx + ny * ny;
        if (radius2 == 0 || radius2 >= 1) return (x, y);
        double radius = Math.Sqrt(radius2);
        double scale = OutputRadius(radius, antiPercent, response) / radius;
        static ushort Axis(int delta, double factor) => (ushort)Math.Clamp(
            GamepadState.AxisCenter + (int)Math.Round(delta * factor, MidpointRounding.AwayFromZero), 0, GamepadState.AxisMax);
        return (Axis(dx, scale), Axis(dy, scale));
    }

    internal static double OutputRadius(double radius, double antiPercent, StickResponse response)
    {
        if (radius <= 0 || radius >= 1) return radius;
        double curved = response switch
        {
            StickResponse.Precision => radius * radius,
            StickResponse.Responsive => Math.Sqrt(radius),
            _ => radius
        };
        double floor = antiPercent / 100;
        return floor + (1 - floor) * curved;
    }

    internal void ApplyOutput(GamepadState output)
    {
        (output.Lx, output.Ly) = Shape(output.Lx, output.Ly, LeftAntiPercent, LeftResponse);
        (output.Rx, output.Ry) = Shape(output.Rx, output.Ry, RightAntiPercent, RightResponse);
    }
}
