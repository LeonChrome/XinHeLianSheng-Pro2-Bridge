using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using Y700Switch2V60Viiper;

internal static class SlimReleaseTests
{
    public static void Run(Action<bool,string> check, string output)
    {
        string root = Path.Combine(output, "slim-" + Guid.NewGuid().ToString("N"));
        TestLogs(check, root);
        TestEmbedded(check, root);
        TestInput(check);
        TestIdle(check);
        TestSharedAsync(check).GetAwaiter().GetResult();
    }

    private static void TestLogs(Action<bool,string> check, string root)
    {
        var data = Path.Combine(root, "PRO2WirelessReceiverControlBoard");
        string logPath = Path.Combine(data, "v6_logs");
        Directory.CreateDirectory(logPath);
        string Add(string name, int days = 60)
        {
            string file = Path.Combine(logPath, name);
            File.WriteAllText(file, "offline");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-days));
            return file;
        }

        string active = Add("manager_20260415_232323_00000000.log");
        string recent = Add("manager_20260415_232323_00000000.recent.log");
        string old = Add("startup_20260415_010100_123_5555.log");
        string fresh = Add("manager_20260415_232323_10000000.log", 0);
        string export = Add("diagnostics_v4_0_0_20260415_232323.log");
        string unrelated = Add("manager_keep.log");
        string locked = Add("viiper_server_20260415_010101_api3242_usb3241.log");
        string changed = Add("manager_20260415_232323_00000002.log");
        string fake = Path.Combine(data, "app", "3.0.0-1234567890abcdef");
        Directory.CreateDirectory(fake);
        File.WriteAllText(Path.Combine(fake,"PRO2ControllerAssistant.exe"), "unknown");
        File.WriteAllText(Path.Combine(fake,"mine.txt"),"keep");
        var history = new HistoryStorage(active);
        check(history.Preview(false).Items.Length == 0, "unknown legacy content excluded");
        var preview = history.Preview();
        check(preview.Items.Length == 3 && preview.Items.All(i => i.IsLog), "exact expired log formats only");
        File.AppendAllText(changed, " changed");
        using (File.OpenRead(locked))
        {
            var result = history.Clean(preview);
            check(result is {Deleted:1, Skipped:2} && !File.Exists(old), "locked and changed entries skipped");
        }
        check(history.RotateLogs().Deleted == 1 && !File.Exists(locked), "automatic retention only after lock released");
        check(new[]{active,recent,fresh,export,unrelated,changed,Path.Combine(fake,"mine.txt")}.All(File.Exists),
            "active, latest snapshot, recent files, diagnostics and user content retained");
        check(history.Clean(new([new(unrelated,7,File.GetLastWriteTimeUtc(unrelated).Ticks)])).Deleted==0 &&
            File.Exists(unrelated), "no deletion via forged preview");
        check(history.RotateLogs().Deleted == 0, "rotation is idempotent");
        try { _ = new HistoryStorage(Path.Combine(root,"unexpected","v6_logs","old.log")); check(false,"unexpected root"); }
        catch (ArgumentException) { check(true,"unexpected root rejected"); }
    }

    private static void TestEmbedded(Action<bool,string> check, string root)
    {
        string path = Path.Combine(root,"viiper");
        string exe = EmbeddedViiper.EnsureAvailable(path);
        string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exe))).ToLowerInvariant();
        check(Path.GetFileName(Path.GetDirectoryName(exe))==sha && File.Exists(Path.Combine(Path.GetDirectoryName(exe)!,"LICENSE.txt")),
            "verified contents name shared backend cache and license is present");
        var before = File.GetLastWriteTimeUtc(exe);
        check(EmbeddedViiper.EnsureAvailable(path)==exe && File.GetLastWriteTimeUtc(exe)==before, "unchanged server is not rewritten");
        File.WriteAllText(exe, "bad cache");
        Parallel.For(0,4,_ => EmbeddedViiper.EnsureAvailable(path));
        check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exe))).ToLowerInvariant()==sha &&
            !Directory.EnumerateFiles(path,"*.tmp",SearchOption.AllDirectories).Any(), "concurrent cache repair preserves correct binary");
    }

    private static void TestInput(Action<bool,string> check)
    {
        byte[] raw = new byte[63];
        raw[11]=raw[14]=8;
        raw[12]=raw[15]=128;
        for (int i=0;i<12;i++) raw[48+i]=(byte)(0xAB+i);
        var parser = new Pro2HidReportParser();
        check(parser.TryParseFd2Payload(raw, out var state, out _), "valid FD2 input");
        state.StampBleNotification(10000000, 75);
        var copy=state.Clone();
        var destination=GamepadState.Neutral();
        destination.CopyRawImuFrom(copy);
        string expected=Convert.ToHexString(raw.AsSpan(48,12)).ToLowerInvariant();
        var deferred=typeof(GamepadState).GetField("rawImu",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(state)!;
        var block=(SwitchImuRawBlock)deferred.GetType().GetField("decoded",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(deferred)!;
        check(block.Samples == null && state.AccelValid && state.GyroValid, "motion ready before diagnostic materialization");
        Array.Clear(raw,48,12);
        var frames = new SwitchImuRawSample[8][];
        Parallel.For(0,8,i=>frames[i]=(i%2==0?copy:destination).SwitchRawImuSamples);
        check(frames.All(f=>ReferenceEquals(f,frames[0])) && copy.SwitchRawImuBytesHex==expected &&
            frames[0].Single() is { Offset:48, SourceTimestampTicks:10000000, SourceSequence:75 },
            "copies share one timestamped diagnostic decode after original buffer reuse");
        var triple = new GamepadState();
        triple.CaptureRawImu(new byte[49],13,3);
        triple.StampBleNotification(Stopwatch.Frequency, 111);
        check(triple.SwitchRawImuSamples.Length==3 && triple.SwitchRawImuSamples[2].Offset==37 &&
            triple.SwitchRawImuSamples[0].SourceTimestampTicks == Stopwatch.Frequency - 2 * (Stopwatch.Frequency/200),
            "3-sample IMU offsets and timestamps preserved");
        var recorder = new Pro2Fd2SpikeRecorder(new Pro2InputStabilityOptions { RawIntegrityModeEnabled = false });
        if (!recorder.CaptureEnabled)
            check(typeof(Pro2Fd2SpikeRecorder).GetField("writerTask",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(recorder)==null,
                "no background writer when disabled");
        recorder.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // Replay all four inputs for ten virtual minutes, without timers or synthetic repeats in production.
        var parsers = Enumerable.Range(0,4).Select(_=>new Pro2HidReportParser()).ToArray();
        var counts = new int[4];
        long start = Stopwatch.GetTimestamp();
        int reports = 80000;
        for(int seq=0;seq<reports;seq++)
        {
            raw[4]=(byte)((seq & 1)==0 ? 4 : 0);
            BitConverter.TryWriteBytes(raw.AsSpan(42), (uint)(seq*7500));
            for(int j=0;j<4;j++)
            {
                if(!parsers[j].TryParseFd2Payload(raw, out var sample,out _) ||
                   sample.MotionTimestampUs!=seq*7500 || sample.IsPressed(GamepadButtons.South)!=((seq&1)==0) ||
                   !sample.AccelValid || !sample.GyroValid) throw new InvalidOperationException($"Replay gap {j}/{seq}");
                counts[j]++;
            }
        }
        check(counts.All(n=>n==reports), "4 slots x 80000 FD2 frames at simulated 7.5 ms intervals");
        Console.WriteLine($"FD2 replay: 4 x {reports} parsed and checked in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1}ms offline");
    }

    private static void TestIdle(Action<bool,string> check)
    {
        var window = new ViiperTimingWindow();
        long ticks=0;
        for (int i=0; i<5000; i++)
        {
            window.BeginLoop(ticks+=Stopwatch.Frequency/1000);
            window.RecordSourceAge(3); window.RecordWrite(i<4?12:1);
        }
        var busy=window.Drain();
        check(busy.Writes.Total==5000 && busy.Writes.Retained==ViiperTimingWindow.SampleCapacity &&
            busy.Writes.Max==12 && busy.Writes.OverUpper==4 && busy.Writes.P95==1 &&
            busy.Ages.P99==3 && busy.Gaps.Total==4999, "bounded percentiles and complete counters");
        for (int i=0;i<24*3600*20;i++) window.BeginLoop(ticks+=Stopwatch.Frequency/20);
        check(window.Drain().Gaps.Total==0,"simulated 24h idle has no pending sample backlog");
        window.BeginLoop(ticks+=Stopwatch.Frequency/20);
        window.RecordWrite(1);
        window.BeginLoop(ticks+=Stopwatch.Frequency*75/10000);
        window.RecordWrite(2);
        var awake=window.Drain();
        check(awake.Gaps.Total==1 && Math.Abs(awake.Gaps.P99-7.5)<0.01 && awake.Writes.Total==2,"first two active writes after wake");
    }

    private static async Task TestSharedAsync(Action<bool,string> check)
    {
        int calls=0;
        var done=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var health = new SharedHealthRead<int>(async () => {Interlocked.Increment(ref calls);return await done.Task;});
        using var lifetime=new CancellationTokenSource();
        var stopped=health.GetAsync(lifetime.Token);
        var peers=Enumerable.Range(0,3).Select(_=>health.GetAsync(default)).ToArray();
        lifetime.Cancel();
        try { await stopped; check(false,"cancelled wait"); } catch(OperationCanceledException) {}
        done.SetResult(17);
        var results=await Task.WhenAll(peers);
        check(results.All(x=>x==17)&&calls==1,"four callers share a probe without sharing cancellation");
        health.Invalidate();
        check(await health.GetAsync(default)==17 && calls==2,"fresh query after repair");
    }
}
