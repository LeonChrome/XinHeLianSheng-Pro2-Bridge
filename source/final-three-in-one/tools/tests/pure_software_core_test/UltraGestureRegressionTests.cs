using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Y700Switch2V60Viiper;

internal static class UltraGestureRegressionTests
{
    private const ViiperVirtualMode Ps = ViiperVirtualMode.DualSenseLike;
    private static long T(int ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000d);
    private static GamepadState Raw(GamepadButtons down, int ms) => new()
    {
        Buttons = down, L2 = (down & GamepadButtons.L2) == 0 ? (ushort)0 : GamepadState.TriggerMax,
        R2 = (down & GamepadButtons.R2) == 0 ? (ushort)0 : GamepadState.TriggerMax,
        SourceTimestampTicks = T(ms), RawNotificationSequence = 457, MotionTimestampUs = 102,
        GyroX = 144, GyroValid = true, Lx = 2103
    };

    public static void Run(Action<bool, string> check)
    {
        Persistence(check);
        foreach (var key in FaceButtonProfile.Sources)
        {
            foreach (var kind in Enum.GetValues<Ps5TouchGesture>().Where(g => g != Ps5TouchGesture.None))
                Stroke(check, key, kind);
            foreach (var native in new[] { GamepadButtons.PaddleLeft, GamepadButtons.PaddleRight, GamepadButtons.Aux })
                NativeExtra(check, key, native);
        }
        Safety(check);
        RadioEdges(check);
    }

    private static void Persistence(Action<bool, string> check)
    {
        var plain = new FaceButtonProfile();
        var stroke = plain.WithGesture(GamepadButtons.L2, Ps5TouchGesture.CircleCounterClockwise)
            .WithGesture(GamepadButtons.Start, Ps5TouchGesture.Touch);
        var serialized = JsonSerializer.Serialize(new FaceButtonConfiguration { Ps5 = stroke });
        var roundTrip = JsonSerializer.Deserialize<FaceButtonConfiguration>(serialized)!.Normalize();
        check(roundTrip.Ps5.SameMapping(stroke) && roundTrip.Ps5.L2 == 0 && roundTrip.Ps5.Start == 0 &&
              roundTrip.Ps5.GestureOf(GamepadButtons.Start) == Ps5TouchGesture.Touch &&
              roundTrip.Pro2.GestureOf(GamepadButtons.Start) == Ps5TouchGesture.None,
            "PS5 ordinary gestures persist independently from button targets and other modes");
        check(!stroke.SameMapping(stroke.WithGesture(GamepadButtons.Start, Ps5TouchGesture.SwipeLeft)) &&
              !stroke.SameMapping(stroke.WithTarget(GamepadButtons.Start, GamepadButtons.None)),
            "Gesture edits and disabling a gesture are both detected");
        var click = stroke.WithTarget(GamepadButtons.L2, GamepadButtons.Capture);
        check(click.GestureOf(GamepadButtons.L2) == Ps5TouchGesture.None && click.L2 == GamepadButtons.Capture &&
              click.GestureOf(GamepadButtons.Start) == Ps5TouchGesture.Touch,
            "Touchpad mechanical click supersedes only this key's old gesture");
        var malformed = new FaceButtonProfile { Gestures = ImmutableDictionary<GamepadButtons, Ps5TouchGesture>.Empty
            .Add(GamepadButtons.L1, (Ps5TouchGesture)999)
            .Add(GamepadButtons.Aux, Ps5TouchGesture.Touch)
            .Add(GamepadButtons.R1, Ps5TouchGesture.SwipeDown) }.Normalize(Ps);
        check(malformed.Gestures?.Count == 1 && malformed.R1 == 0 && malformed.L1 == GamepadButtons.L1,
            "Invalid sources and gestures dropped, valid gesture consumes colliding digital target");
        foreach (var mode in new[] { ViiperVirtualMode.Pro1, ViiperVirtualMode.Pro2, ViiperVirtualMode.Xbox })
            check(stroke.Normalize(mode).Gestures == null, "No synthetic touches in " + mode);
    }

    private static void Stroke(Action<bool, string> check, GamepadButtons key, Ps5TouchGesture kind)
    {
        var profile = new FaceButtonProfile().WithGesture(key, kind);
        var keys = new FaceButtonMapper();
        var rear = new RearButtonMapper();
        var extra = new RearButtonConfiguration();
        var radio = new WirelessControllerProtocol(WirelessPadMode.Ps5);
        GamepadState Frame(int ms, GamepadButtons down = 0) =>
            keys.ApplyWithRear(Raw(down, ms), Ps, profile, rear, extra, T(ms));
        Frame(0);
        int duration = kind == Ps5TouchGesture.Touch ? Ps5TouchGestures.MinDurationMs : Ps5TouchGestures.DefaultDurationMs;
        bool exact = true;
        for (int ms = 0; ms <= duration; ms += 10)
        {
            var state = Frame(ms + 10, ms == 0 ? key : 0);
            var point = Ps5TouchGestures.PointAt(kind, ms / (double)duration);
            var usb = VirtualPadPackets.FromGamepad(ViiperDeviceProfile.DualSenseLike, state);
            var bt = radio.BuildInput(state, state.SourceTimestampTicks);
            exact &= state.Ps5Touch == point && state.Buttons == 0 && state.L2 == 0 && state.R2 == 0 &&
                state.SourceTimestampTicks == T(ms + 10) && state.RawNotificationSequence == 457 &&
                state.GyroX == 144 && state.Lx == 2103 && state.MotionTimestampUs == 102 &&
                usb[15] == 1 && BinaryPrimitives.ReadUInt16LittleEndian(usb.AsSpan(11)) == point.X &&
                BinaryPrimitives.ReadUInt16LittleEndian(usb.AsSpan(13)) == point.Y &&
                (bt[34] & 0x80) == 0 && (bt[35] | (bt[36] & 15) << 8) == point.X &&
                ((bt[36] >> 4) | bt[37] << 4) == point.Y && (bt[11] & 2) == 0;
        }
        var end = Frame(duration + 10); // repeated host request, not another input
        var lift = Frame(duration + 20);
        check(exact && end.Ps5Touch.Active && !lift.Ps5Touch.Active && !rear.HasPendingAction &&
              VirtualPadPackets.FromGamepad(ViiperDeviceProfile.DualSenseLike, lift)[15] == 0 &&
              (radio.BuildInput(lift, lift.SourceTimestampTicks)[34] & 0x80) != 0,
            $"{key} short tap emits exactly one {kind} on fresh USB and radio input through endpoint and lift");
        bool held = true;
        for (int ms = 0; ms <= duration + 100; ms += 10)
            held &= Frame(duration + 30 + ms, key).Ps5Touch.Active == (ms <= duration);
        check(held, $"{key} held does not repeat {kind}");
    }

    private static void NativeExtra(Action<bool, string> check, GamepadButtons key, GamepadButtons native)
    {
        var mode = ViiperVirtualMode.Pro2;
        var profile = new FaceButtonProfile().WithTarget(key, native).Normalize(mode);
        var keys = new FaceButtonMapper();
        var rear = new RearButtonMapper();
        var binding = new RearButtonBinding { Enabled = true, Buttons = GamepadButtons.Home };
        var extra = new RearButtonConfiguration { Pro2 = new() { Left = binding, Right = binding, C = binding } };
        GamepadState Frame(int ms, GamepadButtons down = 0) =>
            keys.ApplyWithRear(Raw(down, ms), mode, profile, rear, extra, T(ms));
        Frame(0);
        var generated = Frame(10, key);
        var usb = VirtualPadPackets.FromGamepad(ViiperDeviceProfile.Pro2, generated);
        check(generated.Buttons == native && generated.L2 == 0 && generated.R2 == 0 &&
              BinaryPrimitives.ReadUInt32LittleEndian(usb) == (uint)native &&
              !FaceButtonProfile.SupportsTarget(native, Ps) && !FaceButtonProfile.SupportsTarget(native, ViiperVirtualMode.Pro1)
              && !FaceButtonProfile.SupportsTarget(native, ViiperVirtualMode.Xbox),
            $"{key} emits native {native} only for Pro2, without firing its macro");
        var concurrent = Frame(20, key | native);
        check(concurrent.Buttons == (native | GamepadButtons.Home) && rear.TryCancelOutput(out var stopped) &&
              stopped.Buttons == native && Frame(30).Buttons == 0,
            $"Physical {native} macro and ordinary {key} output stay independent through cancellation");
    }

    private static void Safety(Action<bool, string> check)
    {
        var keys = new FaceButtonMapper();
        var rear = new RearButtonMapper();
        var extra = new RearButtonConfiguration { Ps5 = new() { Left = new()
            { Enabled = true, TouchGesture = Ps5TouchGesture.SwipeRight, PressMs = 400 } } };
        var profile = new FaceButtonProfile().WithGesture(GamepadButtons.L1, Ps5TouchGesture.SwipeUp)
            .WithGesture(GamepadButtons.R1, Ps5TouchGesture.SwipeDown)
            .WithTarget(GamepadButtons.Home, GamepadButtons.Capture);
        GamepadState Frame(int ms, GamepadButtons down = 0) =>
            keys.ApplyWithRear(Raw(down, ms), Ps, profile, rear, extra, T(ms));
        const GamepadButtons trigger = GamepadButtons.L1;
        check(!Frame(0, trigger).Ps5Touch.Active, "Held gesture at startup is disarmed");
        Frame(10);
        check(Frame(20, trigger | GamepadButtons.Home) is { Buttons: GamepadButtons.Capture, Ps5Touch.Active: true },
            "Independent mechanical click can accompany an ordinary stroke");
        check(Frame(30, trigger | GamepadButtons.PaddleLeft | GamepadButtons.R1).Ps5Touch is { X: 960, Y: < 900 },
            "First contact survives additional rear and ordinary gesture keys");
        profile = profile.WithGesture(trigger, Ps5TouchGesture.SwipeLeft);
        check(!Frame(40, trigger).Ps5Touch.Active && !Frame(50, trigger).Ps5Touch.Active,
            "A hot edit lifts the old contact immediately and never replays a held source");
        Frame(60);
        check(Frame(70, trigger).Ps5Touch is { Active: true, X: 1660 }, "Release and press rearm the new profile");
        check(rear.TryHandleInputGap(TimeSpan.FromMilliseconds(110), out var gap) && !gap.Ps5Touch.Active &&
              !Frame(200, trigger).Ps5Touch.Active, "A real input stall cancels the finger without replay");
        Frame(210);
        check(Frame(220, trigger | GamepadButtons.PaddleLeft).Ps5Touch is { Active: true, X: 260 } &&
              !Frame(230, trigger).Ps5Touch.Active && !Frame(240, trigger).Ps5Touch.Active,
            "On simultaneous gestures GL wins and the other source is never queued");
        Frame(250);
        check(Frame(260, trigger | GamepadButtons.R2).Ps5Touch.Active &&
              rear.TryCancelOutput(out var cancelled) && !cancelled.Ps5Touch.Active &&
              cancelled.Buttons == GamepadButtons.R2 && cancelled.R2 == GamepadState.TriggerMax,
            "Stop releases synthetic contact and preserves unrelated controls");
    }

    private static void RadioEdges(Action<bool, string> check)
    {
        var cadence = new WirelessPro1Cadence(50, 1000);
        static GamepadState Sample(long tick, bool active) =>
            new() { SourceTimestampTicks = tick, Ps5Touch = new(active, 200, 300) };
        cadence.TrySelect(Sample(1, false), out _);
        cadence.TrySelect(Sample(4, true), out _);
        cadence.TrySelect(Sample(8, false), out _);
        cadence.TrySelect(Sample(12, true), out _);
        check(cadence.TrySelect(Sample(21, true), out var down) && down.Ps5Touch.Active &&
              cadence.TrySelect(Sample(41, true), out var up) && !up.Ps5Touch.Active &&
              cadence.TrySelect(Sample(61, true), out var second) && second.Ps5Touch.Active,
            "Bluetooth downsampling preserves a one-frame lift between gestures");
    }
}
