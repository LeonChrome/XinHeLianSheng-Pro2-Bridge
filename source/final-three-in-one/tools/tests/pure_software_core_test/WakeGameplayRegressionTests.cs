using System.Diagnostics;
using System.Reflection;
using Y700Switch2V60Viiper;

internal static class WakeGameplayRegressionTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Type Source = typeof(Pro2BleInputSource);

    public static void Run(Action<bool,string> check)
    {
        check(ControllerEnumerationDiagnostics.SettleDelayMilliseconds("before_slot_resume", 0) == 0 &&
            ControllerEnumerationDiagnostics.SettleDelayMilliseconds("before_slot_resume", null) == 900 &&
            ControllerEnumerationDiagnostics.SettleDelayMilliseconds("before_slot_resume", 1) == 900 &&
            ControllerEnumerationDiagnostics.SettleDelayMilliseconds("repair", 0) == 900,
            "only verified empty resume skips cleanup delay");

        var commit = Source.GetMethod("CommitFirstLiveFrame", Private)!;
        var starter = Source.GetProperty("StartOnFirstInput", Private)!;
        var standalone = new Pro2BleInputSource();
        check(!(bool)starter.GetValue(standalone)!, "CLI keeps the isolated measurement path");
        standalone.DisposeAsync().AsTask().GetAwaiter().GetResult();
        var slots = Enumerable.Range(1, 4).Select(i => new Pro2ControllerSlot(i, true)).ToArray();
        // 16, 66, 100 and 133 Hz. All four sources are live at the same time.
        uint[] reports = [96, 396, 600, 798];
        for (int index = 0; index < slots.Length; ++index)
        {
            var source = slots[index].InputSource;
            void Field(string name, object value) => Source.GetField(name, Private)!.SetValue(source, value);
            bool Commit(TaskCompletionSource<bool> signal) => (bool)commit.Invoke(source, [signal, true])!;
            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var previous = new TaskCompletionSource<bool>();
            previous.SetResult(true);
            check((bool)starter.GetValue(source)!, "every interactive controller uses the first-report path");
            Field("firstCommittedFd2", signal);
            Field("transportConnected", true);
            check(!Commit(signal) && !source.IsGameplayReady, "link alone does not invent input");
            var receive = Source.GetMethod("ConsumeNotification", Private)!;
            var uuid = Guid.Parse("ab7de9be-89fe-49ad-828f-118f09df7fd2");
            void Report(TaskCompletionSource<bool> subscription, byte[] bytes) =>
                receive.Invoke(source, [subscription, uuid, (ushort)0, bytes, Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow, 0d]);
            var payload = new byte[60];
            payload[11] = payload[14] = 8;
            payload[12] = payload[15] = 128;
            payload[4] = new byte[] { 4, 8, 1, 2 }[index];
            Report(previous, payload);
            check(!Commit(previous) && source.GetRateEvidence().Fd2Count == 0, "late callback discarded before counting");
            Report(signal, payload[..17]);
            check(!signal.Task.IsCompleted && !Commit(signal) && !source.IsGameplayReady,
                "a truncated payload cannot open the slot");
            Report(signal, payload);
            check(signal.Task.IsCompletedSuccessfully && source.GetRateEvidence().ParsedCount == 1,
                "first valid button and motion packet signals without a timer");
            check(Commit(signal) && !Commit(signal), "commit the first parsed frame exactly once");
            check(source.IsRunning && source.IsGameplayReady && source.IsVerifyingInputRate &&
                !source.IsHighRateReady && !source.CanAutomaticallyOptimizeConnectionCompatibility,
                "one frame is playable before the first rate estimate, without declaring high speed");
            check(source.TryGetNextFresh(out var first, out _) && first.Buttons == (GamepadButtons)(1UL << index) && first.AccelValid && first.GyroValid &&
                !source.TryGetNextFresh(out _, out _), "game consumer receives the actual first press once");
            Report(previous, new byte[60]);
            check(!source.TryGetNextFresh(out _, out _), "prior session cannot release this button");
            payload[4] = 0;
            Report(signal, payload);
            check(source.TryGetNextFresh(out var release, out _) && release.Buttons == GamepadButtons.None,
                "release is immediately visible while measurement is running");
            Field("liveRateProbeTicks", Stopwatch.GetTimestamp() - 6 * Stopwatch.Frequency);
            Field("fd2InputNotifyCount", 2u + reports[index]);
            Field("fd2InputParsedCount", 1u + reports[index]);
            Field("lastParsedNotifyTicks", Stopwatch.GetTimestamp());
            source.RecheckLiveRate();
            check(!source.IsVerifyingInputRate && source.IsGameplayReady &&
                source.IsHighRateReady == (index == 3) &&
                source.ConnectionPhase == (index == 3 ? Pro2ConnectionPhase.Ready : Pro2ConnectionPhase.RateLimited),
                "passive window determines quality without revoking control");
            check(Math.Abs(source.GetRateEvidence().ParsedHz - reports[index] / 6d) < .1,
                "background rate excludes the already delivered first frame");
            check(!source.TryGetNextFresh(out _, out _), "passive checks do not generate additional reports");
        }
        foreach (var slot in slots)
        {
            var source = slot.InputSource;
            Source.GetMethod("BeginPassiveInputCheckNoLock", Private)!.Invoke(source, null);
            source.StopAsync().GetAwaiter().GetResult();
            check(!source.IsVerifyingInputRate && !source.IsGameplayReady &&
                Source.GetField("firstCommittedFd2", Private)!.GetValue(source) == null &&
                !(bool)Source.GetField("initialRateVerificationPending", Private)!.GetValue(source)!,
                "stop clears first-frame ownership and pending measurement");
            source.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        TestPassiveHintWindows(check);
    }

    private static void TestPassiveHintWindows(Action<bool,string> check)
    {
        var capture = Source.Assembly.GetType("Y700Switch2V60Viiper.Win10BleDiagnosticCapture")!;
        var window = Source.GetMethod("PassiveWindow", BindingFlags.Static | BindingFlags.NonPublic)!;
        long start = Stopwatch.Frequency;
        long middle = start * 4;
        long end = start * 7;
        foreach (var (hz, interrupted) in new[] { (133, false), (66, false), (133, true) })
        {
            var buffer = Activator.CreateInstance(capture, [start, DateTimeOffset.UtcNow])!;
            for (int i = 0; i < hz * 6; i++)
            {
                long tick = start + i * Stopwatch.Frequency / hz;
                capture.GetMethod("RecordRaw")!.Invoke(buffer, [tick, true]);
                capture.GetMethod("RecordParsed")!.Invoke(buffer, [tick, true]);
            }
            if (interrupted) capture.GetMethod("MarkInterrupted")!.Invoke(buffer, ["disconnect"]);
            var samples = capture.GetMethod("Snapshot")!.Invoke(buffer, [end, true, true])!;
            BleFastConnectionWindow Part(long from, long to) =>
                (BleFastConnectionWindow)window.Invoke(null, [samples, from, to, 1L, (ushort)6])!;
            var first = Part(start, middle);
            var second = Part(middle, end);
            check(first.Measurement.Sample.ParsedCount == 3 * hz && second.Measurement.Sample.ParsedCount == 3 * hz,
                "middle boundary belongs to only one half of the passive window");
            check(BleFastConnectionPolicy.IsHigh(first, second) == (hz == 133 && !interrupted),
                "only two independent high-rate windows can update a connection hint");
        }
    }
}
