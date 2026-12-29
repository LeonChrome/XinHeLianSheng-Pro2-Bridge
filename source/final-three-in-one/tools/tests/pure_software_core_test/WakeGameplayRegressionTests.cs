using System.Diagnostics;
using System.Reflection;
using Y700Switch2V60Viiper;

internal static class WakeGameplayRegressionTests
{
    public static void Run(Action<bool,string> check)
    {
        static BleTrialMeasurement Capture(int count, double median, double tail, ushort interval = 6)
        {
            double duration = BleFastConnectionPolicy.WakeWindowMilliseconds / 1000d;
            return new("WAKE_GAMEPLAY", duration, count / duration, count / duration, count, count, interval,
                "test", new(count - 1, median, median, tail, tail, 1, Math.Max(15, tail),
                    new Dictionary<string,int>()), 6, true);
        }
        var fast = Capture(60, 7.5, 8);
        var compatible = Capture(30, 15, 16, 12);
        bool Admit(BleTrialMeasurement sample) => BleFastConnectionPolicy.CanResumeGameplay(sample, true, true);
        var gapBuilder = typeof(Pro2BleInputSource).Assembly.GetType("Y700Switch2V60Viiper.Win10BleDiagnostic")!
            .GetMethod("BuildGapStatistics", BindingFlags.NonPublic | BindingFlags.Static)!;
        foreach (double period in new[] { 7.5, 15.0, 30.0, 60.0 })
        {
            long[] ticks = Enumerable.Range(0, 100).Select(i => i * period + 1)
                .Where(ms => ms < BleFastConnectionPolicy.WakeWindowMilliseconds)
                .Select(ms => (long)Math.Round(Stopwatch.Frequency * ms / 1000)).ToArray();
            var gaps = (BleGapStatistics)gapBuilder.Invoke(null, [ticks])!;
            check(Admit(Capture(ticks.Length, period, period) with { Gaps = gaps }) == (period <= 15),
                "replayed FD2 timestamp window at " + period + " ms uses real gap builder");
        }
        check(Admit(fast) && Admit(Capture(57, 7.5, 14.96)), "wake admits 133 and near-target jitter without declaring either stable");
        check(Admit(compatible) && Admit(compatible with { ConnectionIntervalUnits = 0 }), "wake uses real 66Hz even without Win11 interval API");
        check(Admit(Capture(27, 15, 22)) && !Admit(Capture(26, 15, 22)), "wake boundary is real 60Hz");
        check(!Admit(Capture(9, 50, 51)) && !Admit(Capture(112, 4, 5)), "20Hz and implausible 250Hz BLE use normal checks");
        check(!Admit(fast with { LastInputAgeMs = 60 }) && !Admit(fast with { LastInputAgeMs = double.NaN }),
            "wake rejects stale and unknown age");
        check(!Admit(fast with { ParsedCount = 59 }) && !Admit(fast with { ParsedHz = 20 }) &&
            !Admit(fast with { DurationSeconds = .4 }), "wake rejects partial or inconsistent captures");
        check(!Admit(fast with { Gaps = fast.Gaps with { SampleCount = 0 } }) &&
            !Admit(fast with { Gaps = fast.Gaps with { MaxMs = 90 } }) && !Admit(Capture(60, 15, 15)) &&
            !Admit(Capture(60, 7.5, 31)), "wake rejects missing gaps, stalls, bursts and jitter");
        check(!Admit(fast with { ConnectedAtEnd = false }) &&
            !BleFastConnectionPolicy.CanResumeGameplay(fast, false, true) &&
            !BleFastConnectionPolicy.CanResumeGameplay(fast, true, false), "wake rejects disconnects, replaced owner or degraded peer");
        string report = BleAdaptiveDiagnostics.Format(BleAdaptiveDiagnosticSnapshot.None() with
        {
            State = "completed", FinalCode = "wake_gameplay_only", Windows = [fast]
        });
        check(report.Contains("唤醒短窗已通过") && !report.Contains("最终复核：未通过") &&
            report.Split("WAKE_GAMEPLAY").Length == 2, "one wake capture cannot be presented as a failed two-window trial");
        check(ControllerEnumerationDiagnostics.SettleDelayMilliseconds("before_slot_resume", 0) == 0 &&
            ControllerEnumerationDiagnostics.SettleDelayMilliseconds("before_slot_resume", null) == 900 &&
            ControllerEnumerationDiagnostics.SettleDelayMilliseconds("before_slot_resume", 1) == 900 &&
            ControllerEnumerationDiagnostics.SettleDelayMilliseconds("repair", 0) == 900,
            "only verified empty resume skips cleanup delay");

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (var (start, reports) in new[] { (fast,798u), (fast,396u), (fast,98u), (compatible,798u), (compatible,396u) })
        {
            var source = new Pro2BleInputSource();
            void Field(string name, object value) => typeof(Pro2BleInputSource).GetField(name, flags)!.SetValue(source, value);
            void Counts(uint n)
            {
                Field("fd2InputNotifyCount", n);
                Field("fd2InputParsedCount", n);
                Field("lastParsedNotifyTicks", Stopwatch.GetTimestamp());
            }
            Field("transportConnected", true);
            Counts((uint)start.Fd2Count);
            typeof(Pro2BleInputSource).GetMethod("AdoptAdaptiveMeasurement", flags)!.Invoke(source, [start, true]);
            check(!source.IsGameplayReady, "no output before input queue commit");
            typeof(Pro2BleInputSource).GetProperty(nameof(Pro2BleInputSource.IsRunning))!.SetValue(source, true);
            Field("connectionPhase", Pro2ConnectionPhase.RateLimited);
            source.RecheckLiveRate();
            check(source.IsVerifyingWakeRate && source.IsGameplayReady && !source.IsHighRateReady &&
                !source.CanAutomaticallyOptimizeConnectionCompatibility, "wake is playable before passive verification, no concurrent preset trial");
            Field("liveRateProbeTicks", Stopwatch.GetTimestamp() - 6 * Stopwatch.Frequency);
            Counts((uint)start.Fd2Count + reports);
            source.RecheckLiveRate();
            check(!source.IsVerifyingWakeRate && source.IsHighRateReady == (reports == 798u) &&
                source.IsGameplayReady == (reports >= 396u), "next window independently confirms high, compatible or low input");
            check(Math.Abs(source.GetRateEvidence().ParsedHz - reports / 6d) < .5, "passive verification excludes quick window counts");
            typeof(Pro2BleInputSource).GetMethod("AdoptAdaptiveMeasurement", flags)!.Invoke(source, [start, true]);
            source.StopAsync().GetAwaiter().GetResult();
            check(!source.IsVerifyingWakeRate && !source.IsGameplayReady &&
                !(bool)typeof(Pro2BleInputSource).GetField("wakeVerificationPending", flags)!.GetValue(source)!,
                "stopping clears provisional state for next session");
            source.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
