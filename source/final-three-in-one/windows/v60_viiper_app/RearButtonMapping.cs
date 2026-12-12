using System;
using System.Diagnostics;
using System.Linq;

namespace Y700Switch2V60Viiper;

public enum RearButtonAction { Hold, Tap, Repeat, Sequence }

public sealed record RearButtonStep
{
    public GamepadButtons Buttons { get; init; }
    public Ps5TouchGesture TouchGesture { get; init; }
    public int DelayMs { get; init; }
    public int PressMs { get; init; } = 80;
    public RearButtonStep Normalize() => this with
    {
        Buttons = RearButtonBinding.SafeButtons(Buttons),
        TouchGesture = Enum.IsDefined(TouchGesture) ? TouchGesture : Ps5TouchGesture.None,
        DelayMs = Math.Clamp(DelayMs, 0, 30000), PressMs = Math.Clamp(PressMs,
            Enum.IsDefined(TouchGesture) && TouchGesture != Ps5TouchGesture.None ? Ps5TouchGestures.MinDurationMs : 30, 30000)
    };
}

public sealed record RearButtonBinding
{
    public const GamepadButtons AllowedButtons = (GamepadButtons)((1UL << 18) - 1);
    public bool Enabled { get; init; }
    public RearButtonAction Action { get; init; }
    public GamepadButtons Buttons { get; init; }
    public Ps5TouchGesture TouchGesture { get; init; }
    public int DelayMs { get; init; }
    public int PressMs { get; init; } = 80;
    public int GapMs { get; init; } = 80;
    public int RepeatCount { get; init; } // zero: while the physical rear key is held
    public RearButtonStep[] Steps { get; init; } = [];
    public RearButtonBinding Normalize() => this with
    {
        Action = Enum.IsDefined(Action) ? Action : RearButtonAction.Hold,
        Buttons = SafeButtons(Buttons),
        TouchGesture = Enum.IsDefined(TouchGesture) ? TouchGesture : Ps5TouchGesture.None,
        DelayMs = Math.Clamp(DelayMs, 0, 30000), PressMs = Math.Clamp(PressMs,
            Enum.IsDefined(TouchGesture) && TouchGesture != Ps5TouchGesture.None ? Ps5TouchGestures.MinDurationMs : 30, 30000),
        GapMs = Math.Clamp(GapMs, 30, 30000), RepeatCount = Math.Clamp(RepeatCount, 0, 1000),
        Steps = (Steps ?? []).Where(s => s != null).Take(16).Select(s => s.Normalize()).ToArray()
    };

    public static bool HasOppositeDirections(GamepadButtons buttons) =>
        (buttons & (GamepadButtons.DPadUp | GamepadButtons.DPadDown)) == (GamepadButtons.DPadUp | GamepadButtons.DPadDown) ||
        (buttons & (GamepadButtons.DPadLeft | GamepadButtons.DPadRight)) == (GamepadButtons.DPadLeft | GamepadButtons.DPadRight);
    public static GamepadButtons SafeButtons(GamepadButtons buttons)
    {
        buttons &= AllowedButtons;
        if ((buttons & (GamepadButtons.DPadUp | GamepadButtons.DPadDown)) == (GamepadButtons.DPadUp | GamepadButtons.DPadDown))
            buttons &= ~(GamepadButtons.DPadUp | GamepadButtons.DPadDown);
        if ((buttons & (GamepadButtons.DPadLeft | GamepadButtons.DPadRight)) == (GamepadButtons.DPadLeft | GamepadButtons.DPadRight))
            buttons &= ~(GamepadButtons.DPadLeft | GamepadButtons.DPadRight);
        return buttons;
    }
}

public sealed record RearButtonProfile
{
    public RearButtonBinding Left { get; init; } = new();
    public RearButtonBinding Right { get; init; } = new();
    public RearButtonBinding C { get; init; } = new();
    public RearButtonProfile Normalize() => new()
    {
        Left = (Left ?? new()).Normalize(), Right = (Right ?? new()).Normalize(),
        C = (C ?? new()).Normalize()
    };
}

public sealed record RearButtonConfiguration
{
    public RearButtonProfile Xbox { get; init; } = new();
    public RearButtonProfile Ps5 { get; init; } = new();
    public RearButtonProfile Pro2 { get; init; } = new();
    public RearButtonProfile Pro1 { get; init; } = new();
    public RearButtonConfiguration Normalize() => new()
    {
        Xbox = (Xbox ?? new()).Normalize(), Ps5 = (Ps5 ?? new()).Normalize(),
        Pro1 = (Pro1 ?? new()).Normalize(), Pro2 = (Pro2 ?? new()).Normalize()
    };
    public RearButtonProfile? ForMode(ViiperVirtualMode mode) => mode switch
    {
        ViiperVirtualMode.Xbox or ViiperVirtualMode.XboxProfessionalImuTest => Xbox,
        ViiperVirtualMode.DualSenseLike or
            ViiperVirtualMode.DualSenseProfessionalImuTest => Ps5,
        ViiperVirtualMode.Pro1 => Pro1,
        ViiperVirtualMode.Pro2 => Pro2,
        _ => null
    };
    public RearButtonConfiguration WithMode(ViiperVirtualMode mode, RearButtonProfile profile) => mode switch
    {
        ViiperVirtualMode.Pro2 => this with { Pro2 = profile },
        ViiperVirtualMode.Pro1 => this with { Pro1 = profile },
        ViiperVirtualMode.Xbox => this with { Xbox = profile },
        ViiperVirtualMode.DualSenseLike => this with { Ps5 = profile },
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}

/// <summary>
/// Single output-consumer state machine. Evaluated ONLY on fresh physical input
/// frames; it never starts a timer, performs GATT operations, or fabricates FD2.
/// Configuration snapshots belong to the session and cannot be edited by the UI.
/// </summary>
public sealed class RearButtonMapper
{
    private readonly Channel left = new(), right = new(), c = new();
    private readonly Ps5StandardTouch standardTouch = new();
    private RearButtonConfiguration? current;
    private ViiperVirtualMode currentMode;
    private long lastTicks;
    private GamepadState? lastPhysical;
    private GamepadButtons lastMapped, lastNativeExtras;
    private bool lastTouchActive;
    private int touchOwner = -1;
    private ulong touchStarts, touchReleases, touchSuppressed;
    public string TouchMetrics => $"touch_starts={touchStarts} touch_releases={touchReleases} touch_conflicts_ignored={touchSuppressed} touch_owner={touchOwner} touch_cadence=fresh_source_frames";
    public bool HasPendingAction => left.Active || right.Active || c.Active || lastMapped != GamepadButtons.None || lastTouchActive;
    public void Reset()
    {
        current = null; lastTicks = 0; left.Reset(); right.Reset(); c.Reset(); lastPhysical = null; lastMapped = GamepadButtons.None;
        standardTouch.Reset(); lastNativeExtras = GamepadButtons.None;
        lastTouchActive = false; touchOwner = -1;
    }

    // Called by the single output consumer. Only remove this mapper's additions;
    // never release an independently held physical key or manufacture FD2 input.
    public bool TryCancelOutput(out GamepadState release, bool forceRelease = false)
    {
        bool needed = lastPhysical != null && (lastMapped != GamepadButtons.None || lastTouchActive ||
            (forceRelease && current?.ForMode(currentMode) != null));
        release = lastPhysical?.Clone() ?? GamepadState.Neutral();
        var profile = current?.ForMode(currentMode);
        if (profile?.Left.Enabled == true) release.Buttons &= ~GamepadButtons.PaddleLeft;
        if (profile?.Right.Enabled == true) release.Buttons &= ~GamepadButtons.PaddleRight;
        if (profile?.C.Enabled == true) release.Buttons &= ~GamepadButtons.Aux;
        release.Buttons |= lastNativeExtras;
        Reset();
        return needed;
    }

    // Brief input gaps may stop pulses/gestures, but an already active simple
    // hold follows the same short-gap policy as physical controls. At 500ms it
    // is released too, and requires a physical release/press to rearm.
    public bool TryHandleInputGap(TimeSpan age, out GamepadState release)
    {
        release = lastPhysical?.Clone() ?? GamepadState.Neutral();
        if (age.TotalMilliseconds <= 100 || lastPhysical == null) return false;
        bool keepHolds = age.TotalMilliseconds < 500;
        GamepadButtons held = SuspendChannelsForGap(keepHolds);
        if (release.IsPressed(GamepadButtons.DPadUp)) held &= ~GamepadButtons.DPadDown;
        if (release.IsPressed(GamepadButtons.DPadDown)) held &= ~GamepadButtons.DPadUp;
        if (release.IsPressed(GamepadButtons.DPadLeft)) held &= ~GamepadButtons.DPadRight;
        if (release.IsPressed(GamepadButtons.DPadRight)) held &= ~GamepadButtons.DPadLeft;
        held = RearButtonBinding.SafeButtons(held);
        bool needed = held != lastMapped || lastTouchActive;
        var profile = current?.ForMode(currentMode);
        if (profile?.Left.Enabled == true) release.Buttons &= ~GamepadButtons.PaddleLeft;
        if (profile?.Right.Enabled == true) release.Buttons &= ~GamepadButtons.PaddleRight;
        if (profile?.C.Enabled == true) release.Buttons &= ~GamepadButtons.Aux;
        release.Buttons |= held | lastNativeExtras;
        if ((held & GamepadButtons.L2) != 0) release.L2 = GamepadState.TriggerMax;
        if ((held & GamepadButtons.R2) != 0) release.R2 = GamepadState.TriggerMax;
        lastMapped = held; lastTouchActive = false; touchOwner = -1;
        return needed;
    }

    private GamepadButtons SuspendChannelsForGap(bool keepHolds)
    {
        standardTouch.Reset();
        return left.SuspendForGap(keepHolds) | right.SuspendForGap(keepHolds) | c.SuspendForGap(keepHolds);
    }

    public static bool ProfilesEquivalent(RearButtonProfile? a, RearButtonProfile? b) =>
        ReferenceEquals(a, b) || (a != null && b != null && BindingEquivalent(a.Left, b.Left) &&
            BindingEquivalent(a.Right, b.Right) && BindingEquivalent(a.C, b.C));
    private static bool BindingEquivalent(RearButtonBinding a, RearButtonBinding b) =>
        a.Enabled == b.Enabled && a.Action == b.Action && a.Buttons == b.Buttons && a.TouchGesture == b.TouchGesture && a.DelayMs == b.DelayMs &&
        a.PressMs == b.PressMs && a.GapMs == b.GapMs && a.RepeatCount == b.RepeatCount && a.Steps.SequenceEqual(b.Steps);

    public static GamepadState? MergeProfessionalControls(GamepadState mapped, GamepadState? professional)
    {
        if (professional == null || (professional.Buttons == mapped.Buttons &&
            professional.L2 == mapped.L2 && professional.R2 == mapped.R2 && professional.Ps5Touch == mapped.Ps5Touch)) return professional;
        var result = professional.Clone();
        result.Buttons = mapped.Buttons; result.L2 = mapped.L2; result.R2 = mapped.R2;
        result.Ps5Touch = mapped.Ps5Touch;
        return result;
    }

    public GamepadState Apply(GamepadState physical, ViiperVirtualMode mode,
        RearButtonConfiguration configuration, long ticks) =>
        Apply(physical, mode, configuration, ticks, GamepadButtons.None, null, GamepadButtons.None);

    internal GamepadState Apply(GamepadState physical, ViiperVirtualMode mode,
        RearButtonConfiguration configuration, long ticks, GamepadButtons nativeExtras,
        FaceButtonProfile? gestureProfile, GamepadButtons gestureDown)
    {
        var profile = configuration.ForMode(mode);
        bool profileChanged = !ReferenceEquals(current, configuration) &&
            !ProfilesEquivalent(current?.ForMode(currentMode), profile);
        if (profileChanged || currentMode != mode || ticks < lastTicks)
        {
            left.Reset(); right.Reset(); c.Reset(); standardTouch.Reset();
            touchOwner = -1;
        }
        else if (current != null && ticks - lastTicks > Stopwatch.Frequency / 10)
        {
            SuspendChannelsForGap(ticks - lastTicks < Stopwatch.Frequency / 2);
            touchOwner = -1;
        }
        current = configuration; currentMode = mode;
        lastTicks = ticks;
        lastPhysical = physical;
        lastNativeExtras = nativeExtras;
        lastMapped = GamepadButtons.None;
        lastTouchActive = false;
        if (profile == null || (!profile.Left.Enabled && !profile.Right.Enabled && !profile.C.Enabled &&
            nativeExtras == GamepadButtons.None && gestureProfile == null && !standardTouch.HasPending))
            return physical;
        bool ps5 = mode is ViiperVirtualMode.DualSenseLike or ViiperVirtualMode.DualSenseProfessionalImuTest;
        GamepadButtons mapped = left.Get(profile.Left, physical.IsPressed(GamepadButtons.PaddleLeft), ticks, ps5) |
            right.Get(profile.Right, physical.IsPressed(GamepadButtons.PaddleRight), ticks, ps5) |
            c.Get(profile.C, physical.IsPressed(GamepadButtons.Aux), ticks, ps5);
        Ps5TouchPoint touch = physical.Ps5Touch;
        // A gesture owns the single synthetic finger until it lifts. Concurrent
        // requests are discarded, never queued or resumed halfway through.
        Ps5TouchFrame l = left.Touch, r = right.Touch, center = c.Touch;
        if (ps5)
        {
            if (touchOwner < 0)
            {
                if (l.Started) touchOwner = 0;
                else if (r.Started) touchOwner = 1;
                else if (center.Started) touchOwner = 2;
            }
            var key = standardTouch.Sample(gestureProfile, gestureDown, ticks,
                touchOwner < 0 && !physical.Ps5Touch.Active, ref touchSuppressed);
            if (key.Started) touchOwner = 3;
            if (l.Started && touchOwner != 0) touchSuppressed++;
            if (r.Started && touchOwner != 1) touchSuppressed++;
            if (center.Started && touchOwner != 2) touchSuppressed++;
            if (touchOwner >= 0)
            {
                var frame = touchOwner switch { 0 => l, 1 => r, 2 => center, _ => key };
                touch = frame.Point;
                if (frame.Started) touchStarts++;
                if (!touch.Active) { touchReleases++; touchOwner = -1; }
            }
        }
        lastTouchActive = touch.Active && touch != physical.Ps5Touch;
        // A physical direction wins over an opposing macro; opposing rear macros
        // neutralize each other instead of producing an invalid D-pad chord.
        if (physical.IsPressed(GamepadButtons.DPadUp)) mapped &= ~GamepadButtons.DPadDown;
        if (physical.IsPressed(GamepadButtons.DPadDown)) mapped &= ~GamepadButtons.DPadUp;
        if (physical.IsPressed(GamepadButtons.DPadLeft)) mapped &= ~GamepadButtons.DPadRight;
        if (physical.IsPressed(GamepadButtons.DPadRight)) mapped &= ~GamepadButtons.DPadLeft;
        mapped = RearButtonBinding.SafeButtons(mapped);
        lastMapped = mapped;
        if (mapped != GamepadButtons.None || lastTouchActive) lastPhysical = physical.Clone();
        GamepadButtons buttons = physical.Buttons;
        if (profile.Left.Enabled) buttons &= ~GamepadButtons.PaddleLeft;
        if (profile.Right.Enabled) buttons &= ~GamepadButtons.PaddleRight;
        if (profile.C.Enabled) buttons &= ~GamepadButtons.Aux;
        buttons |= mapped | nativeExtras;
        if (buttons == physical.Buttons && touch == physical.Ps5Touch &&
            ((mapped & GamepadButtons.L2) == 0 || physical.L2 == GamepadState.TriggerMax) &&
            ((mapped & GamepadButtons.R2) == 0 || physical.R2 == GamepadState.TriggerMax)) return physical;
        var result = physical.Clone();
        result.Buttons = buttons; // OR preserves independently held face/shoulder keys.
        result.Ps5Touch = touch;
        if ((mapped & GamepadButtons.L2) != 0) result.L2 = GamepadState.TriggerMax;
        if ((mapped & GamepadButtons.R2) != 0) result.R2 = GamepadState.TriggerMax;
        return result;
    }

    private sealed class Channel
    {
        private bool initialized, down, active;
        private long start;
        private long lastPulse = -1;
        private GamepadButtons lastOutput;
        private readonly Ps5TouchPlayback touch = new();
        private bool allowTouch;
        private bool simpleHold;
        public Ps5TouchFrame Touch { get; private set; }
        public bool Active => active || touch.HasPending;
        public void Reset() { initialized = down = active = false; start = 0; lastPulse = -1; lastOutput = GamepadButtons.None; touch.Reset(); Touch = default; }
        public GamepadButtons SuspendForGap(bool keepHold)
        {
            touch.Reset(); Touch = default;
            if (keepHold && active && down && simpleHold) return lastOutput;
            active = false; lastOutput = GamepadButtons.None; lastPulse = -1;
            // Keep initialized/down: cancelled macros must not replay while held.
            return GamepadButtons.None;
        }
        private GamepadButtons Emit(GamepadButtons buttons, long pulse = 0,
            Ps5TouchGesture gesture = Ps5TouchGesture.None, double fraction = 0, bool cancelTouch = false)
        {
            Touch = cancelTouch || !allowTouch ? touch.Cancel() : touch.Sample(gesture, pulse, fraction);
            if (pulse != lastPulse && (lastOutput & buttons) != 0)
            {
                // Even if delivery skipped the configured gap, overlapping
                // consecutive pulses must expose an actual release frame.
                lastOutput = GamepadButtons.None;
                return GamepadButtons.None;
            }
            lastPulse = pulse; lastOutput = buttons;
            return buttons;
        }
        public GamepadButtons Get(RearButtonBinding binding, bool pressed, long ticks, bool ps5)
        {
            simpleHold = binding.Enabled && binding.Action == RearButtonAction.Hold &&
                binding.DelayMs == 0 && binding.TouchGesture == Ps5TouchGesture.None;
            allowTouch = ps5;
            if (!initialized)
            {
                initialized = true; down = pressed;
                // Starting a session or applying settings while held must not fire.
                return GamepadButtons.None;
            }
            if (!binding.Enabled) { active = false; down = pressed; return Emit(GamepadButtons.None, cancelTouch: true); }
            // No queue and no overlapping restart for delayed taps/sequences.
            if (pressed && !down && !active && !touch.HasPending) { active = true; start = ticks; touch.Reset(); }
            down = pressed;
            if (!pressed && binding.Action is RearButtonAction.Hold or RearButtonAction.Repeat)
            { active = false; return Emit(GamepadButtons.None, cancelTouch: true); }
            if (!active) return Emit(GamepadButtons.None);
            double elapsed = (ticks - start) * 1000.0 / Stopwatch.Frequency - binding.DelayMs;
            if (elapsed < 0) return Emit(GamepadButtons.None);
            switch (binding.Action)
            {
                case RearButtonAction.Hold: return Emit(binding.Buttons, gesture: elapsed < binding.PressMs ? binding.TouchGesture : Ps5TouchGesture.None,
                    fraction: elapsed / binding.PressMs);
                case RearButtonAction.Tap:
                    if (elapsed < binding.PressMs) return Emit(binding.Buttons, gesture: binding.TouchGesture, fraction: elapsed / binding.PressMs);
                    break;
                case RearButtonAction.Repeat:
                    int period = binding.PressMs + binding.GapMs;
                    double cycle = Math.Floor(elapsed / period);
                    if (binding.RepeatCount == 0 || cycle < binding.RepeatCount)
                        return elapsed % period < binding.PressMs
                            ? Emit(binding.Buttons, (long)cycle, binding.TouchGesture, elapsed % period / binding.PressMs)
                            : Emit(GamepadButtons.None);
                    break;
                case RearButtonAction.Sequence:
                    // First step uses the primary chord. Further steps have independent
                    // delay/duration. Late frames never replay a backlog of missed pulses.
                    if (elapsed < binding.PressMs) return Emit(binding.Buttons, gesture: binding.TouchGesture, fraction: elapsed / binding.PressMs);
                    elapsed -= binding.PressMs;
                    long stepIndex = 1;
                    foreach (var step in binding.Steps)
                    {
                        if (elapsed < step.DelayMs) return Emit(GamepadButtons.None);
                        elapsed -= step.DelayMs;
                        if (elapsed < step.PressMs) return Emit(step.Buttons, stepIndex, step.TouchGesture, elapsed / step.PressMs);
                        elapsed -= step.PressMs;
                        stepIndex++;
                    }
                    break;
            }
            active = false;
            return Emit(GamepadButtons.None);
        }
    }
}
