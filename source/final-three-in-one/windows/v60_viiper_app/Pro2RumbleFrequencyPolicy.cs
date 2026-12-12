using System;

namespace Y700Switch2V60Viiper;

/// <summary>Pitch codes, not measured actuator response. Nintendo EP4674492A1,
/// and console comparison nxnative_patch 3c6f7e8721. One octave = 96 codes.</summary>
public static class Pro2RumbleFrequencyPolicy
{
    public const string Mapping = "pro2_log96";
    // Ordinary rumble supplies intensity only. Preserve SDL's established timbre.
    public const ushort ReferenceLowControl = 0x112;
    public const ushort ReferenceHighControl = 0x187;

    public static double ToHz(ushort pitch) => 110 * Math.Pow(2, (Math.Min((int)pitch,1023)-333)/96d);
    public static ushort FromEstimatedHz(double hz, double minimumHz=0, double maximumHz=double.MaxValue)
    {
        if (!double.IsFinite(hz) || hz<=0) return 0;
        double frequency = Math.Clamp(hz,minimumHz,maximumHz);
        return (ushort)Math.Clamp(Math.Ceiling(333 + 96*Math.Log2(frequency/110) - .5),0,1023);
    }
    public static bool WouldClamp(double hz,double minimumHz=0,double maximumHz=double.MaxValue) =>
        !double.IsFinite(hz) || hz < Math.Max(minimumHz,ToHz(0)) || hz > Math.Min(maximumHz,ToHz(1023));
}
