using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Y700Switch2V60Viiper;

internal static class Stick45Tests
{
    private const int C = GamepadState.AxisCenter;
    private static readonly StickDeadzoneSettings Tuned = new(0, 0)
    {
        LeftResponse = StickResponse.Precision, LeftAntiPercent = 10,
        RightResponse = StickResponse.Responsive, RightAntiPercent = 10
    };

    public static void Run(Action<bool,string> check)
    {
        var old = JsonSerializer.Deserialize<StickDeadzoneSettings>("{\"LeftPercent\":3.5,\"RightPercent\":7}")!;
        check(old.Normalize() == new StickDeadzoneSettings(3.5, 7), "4.4 saved deadzones retain identity response");
        check(JsonSerializer.Deserialize<StickDeadzoneSettings>(JsonSerializer.Serialize(Tuned)) == Tuned,
            "stick curves and anti-deadzones survive configuration round trip");
        var broken = new StickDeadzoneSettings { LeftAntiPercent = double.NaN, RightAntiPercent = 100, LeftResponse = (StickResponse)91 };
        check(broken.Normalize() == new StickDeadzoneSettings { RightAntiPercent = 50 }, "invalid stick tuning clamped");
        CheckCalibration(check);
        CheckPhysical(check);
        CheckBleConsumers(check);
    }

    private static void Pack(byte[] p, int at, int x, int y)
    {
        p[at] = (byte)x;
        p[at + 1] = (byte)((x >> 8) | ((y & 15) << 4));
        p[at + 2] = (byte)(y >> 4);
    }

    private static void CheckCalibration(Action<bool,string> check)
    {
        var parser = new Pro2HidReportParser(false);
        byte[] frame = new byte[63];
        GamepadState Read(int x, int rx = C)
        {
            Pack(frame, 10, x, C); Pack(frame, 13, rx, C);
            if (!parser.TryParseFd2Payload(frame, out var state, out _)) throw new InvalidOperationException("invalid FD2 fixture");
            return state;
        }

        for (int i = 0; i < 40; ++i) Read(C + 120, C + 120);
        var held = Read(C + 120, C + 120);
        check(held.Lx > C && held.Rx > C && Read(C).Lx == C,
            "sustained 7.5 percent push is never learned as center or reversed on release");
        for (int i = 0; i < 20; ++i) Read(C + 60, C + 60);
        parser.SetStickDeadzones(new(0, 4));
        var first = Read(C + 60, C + 120);
        check(first.Lx > C && first.Rx == C, "left deadzone edit preserves right learned center");
        parser.SetStickDeadzones(Tuned with { RightPercent = 4 });
        check(Read(C + 60, C + 120).Rx == C, "curve edit retains learned center");
        for (int i = 0; i < 40; ++i) Read(C + 120, C);
        var next = Read(C + 120, C + 120);
        check(next.Lx > C && next.Rx > C, "only default stick keeps auto-centering");

        parser.SetStickCalibration(new() { CenterCalibrated = true, RangeCalibrated = true, MinLx = C - 1000, MaxLx = C + 2000 });
        parser.SetStickDeadzones(new(10, 4));
        check(Read(C - 97).Lx == C && Read(C - 98).Lx < C && Read(C + 194).Lx == C && Read(C + 195).Lx > C,
            "10 percent uses actual travel in each direction after endpoint reserve");
        check(Read(C - 970).Lx == 0 && Read(C + 1940).Lx == 4095, "asymmetric calibrated endpoints remain reachable");
    }

    private static void CheckPhysical(Action<bool,string> check)
    {
        foreach (var kind in Enum.GetValues<NintendoInputKind>())
        {
            bool pro2 = kind == NintendoInputKind.Pro2Usb;
            byte[] report = new byte[pro2 ? 64 : 49];
            report[0] = (byte)(pro2 ? 5 : 0x30);
            report[1] = 1;
            BinaryPrimitives.WriteInt16LittleEndian(report.AsSpan(pro2 ? 53 : 41), 4096);
            var parser = new NintendoPhysicalParser(kind);
            parser.SetDeadzones(Tuned);
            GamepadState Read(int offset, long ticks = 1)
            {
                Pack(report, pro2 ? 11 : 6, C + offset, C);
                Pack(report, pro2 ? 14 : 9, C + offset, C);
                if (!parser.TryParse(report, out var state, ticks)) throw new InvalidOperationException("invalid fixture " + kind);
                return state;
            }
            var half = Read(800);
            check(Math.Abs(half.Lx - C - 666) <= 2 && Math.Abs(half.Rx - C - 1508) <= 2,
                "one curve and one anti-deadzone applied to factory input " + kind);
            parser.SetStickCalibration(new() { CenterCalibrated = true });
            var manual = Read(800);
            check(half.Lx == manual.Lx && half.Rx == manual.Rx, "manual calibration matches factory at equal ranges " + kind);
            var center = Read(0);
            check(center.Lx == C && center.Rx == C, "anti-deadzone never revives neutral " + kind);
            var tiny = Read(1);
            check(tiny.Lx - C is >= 204 and <= 206 && tiny.Rx - C is >= 204 and < 250,
                "anti-deadzone comes after both response curves " + kind);
            parser.StartGyroCalibration();
            for (int i = 1; i <= 320; ++i) Read(1, i * Stopwatch.Frequency / 100);
            check(parser.GyroCalibrationResult == "manual_committed_3s", "output curves do not block stationary bias calibration " + kind);

            int lastLeft = -1, lastRight = -1;
            bool monotonic = true;
            for (int i = -1600; i <= 1600; ++i)
            {
                var sample = Read(i);
                monotonic &= sample.Lx >= lastLeft && sample.Rx >= lastRight;
                if (i == -1600) monotonic &= sample.Lx == 0 && sample.Rx == 0;
                lastLeft = sample.Lx;
                lastRight = sample.Rx;
            }
            check(monotonic && lastLeft == 4095 && lastRight == 4095, "both curves monotonic with exact limits " + kind);
        }
    }

    private static void CheckBleConsumers(Action<bool,string> check)
    {
        // Seed the same unshaped cache and queue that real BLE notifications populate.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var ble = new Pro2BleInputSource();
        var type = typeof(Pro2BleInputSource);
        var running = type.GetProperty(nameof(ble.IsRunning))!;
        var queue = (Pro2SequentialInputQueue)type.GetField("sequentialInput", flags)!.GetValue(ble)!;
        var latest = type.GetField("latest", flags)!;
        var source = new GamepadState { Lx = C + 1024, Ly = C + 512, Rx = C - 1024, Ry = C - 512, GyroX = 17, Buttons = GamepadButtons.South };
        try
        {
            running.SetValue(ble, true);
            type.GetField("latestAt", flags)!.SetValue(ble, DateTimeOffset.UtcNow);
            latest.SetValue(ble, source);
            check(ble.TryGetLatest(out var neutral, out _) && neutral.Lx == source.Lx && neutral.Rx == source.Rx, "default BLE passes through");
            ble.SetStickDeadzones(Tuned);
            bool Mapped(GamepadState s) =>
                s.Lx < source.Lx && s.Lx > C && s.Rx < source.Rx &&
                Math.Abs((s.Lx - C) - 2 * (s.Ly - C)) <= 2 && Math.Abs((s.Rx - C) - 2 * (s.Ry - C)) <= 2 &&
                s.GyroX == 17 && s.Buttons == GamepadButtons.South;
            check(ble.TryGetLatest(out var first, out _) && Mapped(first), "diagonal direction, buttons and gyro retained");
            for (int i = 0; i < 3; ++i) queue.Enqueue(source, Stopwatch.GetTimestamp());
            check(ble.TryGetNext(out var next, out _) && Mapped(next), "BLE sequential applies tuning");
            check(ble.TryGetNextFresh(out var fresh, out _) && Mapped(fresh), "BLE wireless relay applies tuning");
            check(ble.TryGetNewest(out var newest, out _, out _) && Mapped(newest), "BLE realtime applies tuning");
            check(ble.TryGetNext(out var repeat, out _) && Mapped(repeat) && repeat.Lx == first.Lx && repeat.Rx == first.Rx,
                "repeated BLE reads never reapply a curve");
            check(source.Lx == C + 1024 && source.Rx == C - 1024 && source.Ly == C + 512 && source.Ry == C - 512,
                "BLE source state unchanged for activity and diagnostics");
        }
        finally
        {
            running.SetValue(ble, false);
            ble.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    public static void CheckUi(Action<bool,string> check, FaceMappingView view, MainViewModel vm, Action pump)
    {
        static IEnumerable<T> Children<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
            {
                var node = VisualTreeHelper.GetChild(root, i);
                if (node is T child) yield return child;
                foreach (var nested in Children<T>(node)) yield return nested;
            }
        }
        var expander = Children<Expander>(view).Single(e => Equals(e.Header, "反死区与响应曲线"));
        expander.IsExpanded = true;
        pump();
        var sliders = Children<Slider>(expander).Where(s => s.IsVisible).ToArray();
        var choices = Children<ComboBox>(expander).Where(c => c.IsVisible).ToArray();
        check(sliders.Length == 2 && choices.Length == 2, "both sticks expose anti-deadzones and curves");
        sliders[0].Value = 10;
        sliders[1].Value = 5;
        choices[0].SelectedIndex = 1;
        choices[1].SelectedIndex = 2;
        pump();
        check(vm.LeftResponseEditor.Anti == 10 && vm.LeftResponseEditor.Curve == StickResponse.Precision &&
            vm.RightResponseEditor.Anti == 5 && vm.RightResponseEditor.Curve == StickResponse.Responsive,
            "advanced response bindings operate independently");
        vm.SaveStickDeadzonesCommand.Execute(null);
        pump();
        check(vm.StickDeadzoneStatus.Contains("已保存"), "offline advanced stick save");
    }
}
