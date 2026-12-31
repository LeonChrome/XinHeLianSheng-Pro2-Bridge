using System.Diagnostics;

namespace Y700Switch2V60Viiper;

// Owned by one input loop. No timers, callbacks or locks on the delivery path.
public sealed class ViiperTimingWindow
{
    public const int SampleCapacity = 2048;
    private readonly Samples gaps = new(8, 16);
    private readonly Samples writes = new(2, 8);
    private readonly Samples ages = new(double.PositiveInfinity, double.PositiveInfinity);
    private long? previousLoop, lastActiveLoop;
    private bool idle;

    public void BeginLoop(long ticks)
    {
        lastActiveLoop ??= ticks;
        if (!idle && previousLoop is long previous)
        {
            // A single long scheduler stall is still a gap. Expire only after
            // the loop has already run for ten seconds without a successful write.
            if (previous - lastActiveLoop.Value >= 10L * Stopwatch.Frequency)
            {
                gaps.Clear();
                writes.Clear();
                ages.Clear();
                idle = true;
            }
            else
            {
                gaps.Add((ticks - previous) * 1000.0 / Stopwatch.Frequency);
            }
        }
        previousLoop = ticks;
    }

    public void RecordSourceAge(double milliseconds) => ages.Add(milliseconds);

    public void RecordWrite(double milliseconds)
    {
        lastActiveLoop = previousLoop;
        idle = false;
        writes.Add(milliseconds);
    }

    public (Summary Gaps, Summary Writes, Summary Ages) Drain() =>
        (gaps.Drain(), writes.Drain(), ages.Drain());

    public readonly record struct Summary(int Retained, ulong Total, double Average, double Max,
        double P95, double P99, ulong OverLower, ulong OverUpper);

    // Percentiles use the most recent samples. Totals, maxima and threshold
    // counts cover the whole active interval, including overwritten samples.
    private sealed class Samples(double lower, double upper)
    {
        private readonly double[] values = new double[SampleCapacity];
        private int next, count;
        private ulong total, overLower, overUpper;
        private double sum, max;

        public void Add(double value)
        {
            values[next] = value;
            next = (next + 1) % values.Length;
            if (count < values.Length) count++;
            total++;
            sum += value;
            max = Math.Max(max, value);
            if (value >= lower) overLower++;
            if (value >= upper) overUpper++;
        }

        public Summary Drain()
        {
            if (count == 0) return default;
            // All retained entries are discarded immediately after the summary.
            Array.Sort(values, 0, count);
            var result = new Summary(count, total, sum / total, max, Percentile(95), Percentile(99),
                overLower, overUpper);
            Clear();
            return result;
        }

        private double Percentile(int percentile)
        {
            double position = (count - 1) * percentile / 100.0;
            int left = (int)position;
            double weight = position - left;
            return weight == 0 ? values[left] : values[left] * (1 - weight) + values[left + 1] * weight;
        }

        public void Clear()
        {
            next = count = 0;
            total = overLower = overUpper = 0;
            sum = max = 0;
        }
    }
}
