namespace Y700Switch2V60Viiper;

/// <summary>Per-actuator tuning. Inputs are amplitudes of simultaneous tones, not extra motors.</summary>
public sealed record HdRumbleSide(double Low = 1, double High = 1, double Boost = 0, double Soften = 0)
{
    public static HdRumbleSide Unity { get; } = new();
    public bool IsUnity => Low == 1 && High == 1 && Boost == 0 && Soften == 0;

    public HdRumbleSide Normalize() => new(Limit(Low,2,1),Limit(High,2,1),Limit(Boost,1,0),Limit(Soften,1,0));
    private static double Limit(double value,double maximum,double fallback=0) =>
        double.IsFinite(value) ? Math.Clamp(value,0,maximum) : fallback;

    // Apply one smooth, monotone envelope to both tones to preserve their ratio.
    // The 25% knee leaves room for weak effects even on sources topping out at 453/1023.
    public (double Low, double High) Shape(double low, double high, double gain)
    {
        gain = Limit(gain,3);
        double a = Limit(low,1)*gain, b = Limit(high,1)*gain;
        if (IsUnity) return (Math.Min(a,1), Math.Min(b,1));
        a *= Low;
        b *= High;
        double total = a+b;
        if (total <= 0) return (0,0);
        const double knee = .25;
        double shaped;
        if (total < knee)
        {
            double t = 1 - total / knee;
            shaped = total * (1 + Boost * t * t);
        }
        else
        {
            double excess = total - knee;
            shaped = knee + excess / (1 + Soften * 2 * excess);
        }
        double scale = Math.Min(.98,shaped) / total;
        return (a*scale, b*scale);
    }

    // Pro1 packs low then high. SDL and our synthesized effects pack high then low.
    // Keep order, pitch and subframe timing intact, including silent reference tones.
    internal (ulong First, ulong Second) Apply(ulong frame, double gain)
    {
        int f1 = (int)(frame & 1023), f2 = (int)((frame >> 20) & 1023);
        double a = ((frame >> 10) & 1023) / 1023d, b = ((frame >> 30) & 1023) / 1023d;
        bool distinct = f1 != f2 && f1 > 0 && f2 > 0;
        bool firstLow = distinct ? f1 < f2 : f1 < 433;
        bool secondLow = distinct ? !firstLow : f2 < 433;
        static ulong Quantize(double x) => (ulong)Math.Round(x * 1023, MidpointRounding.AwayFromZero);
        if (firstLow == secondLow)
        {
            // If only one pitch is meaningful or both are equal, use its band for both.
            double sum = a+b;
            if (sum == 0) return (0,0);
            var both = Shape(firstLow ? sum : 0, firstLow ? 0 : sum, gain);
            double scale = (both.Low + both.High)/sum;
            return (Quantize(a*scale),Quantize(b*scale));
        }
        var tuned = firstLow ? Shape(a,b,gain) : Shape(b,a,gain);
        return firstLow ? (Quantize(tuned.Low),Quantize(tuned.High)) : (Quantize(tuned.High),Quantize(tuned.Low));
    }
}
