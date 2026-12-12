using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Serialization;

namespace Y700Switch2V60Viiper;

public enum FaceLayoutPreset { Position, NintendoNames, Xbox, PlayStation, Custom }

// Keep the old JSON property names. Missing properties in 4.0/4.1 profiles retain
// their physical positions. GL/GR/C are never physical sources in this map.
public sealed record FaceButtonProfile
{
    public static IReadOnlyList<GamepadButtons> Sources { get; } = Array.AsReadOnly<GamepadButtons>(
    [
        GamepadButtons.North, GamepadButtons.East, GamepadButtons.South, GamepadButtons.West,
        GamepadButtons.LeftStick, GamepadButtons.RightStick,
        GamepadButtons.L1, GamepadButtons.R1, GamepadButtons.L2, GamepadButtons.R2,
        GamepadButtons.Back, GamepadButtons.Start,
        GamepadButtons.DPadUp, GamepadButtons.DPadRight, GamepadButtons.DPadDown, GamepadButtons.DPadLeft,
        GamepadButtons.Home, GamepadButtons.Capture
    ]);

    public FaceLayoutPreset Preset { get; init; }
    public GamepadButtons North { get; init; } = GamepadButtons.North;
    public GamepadButtons East { get; init; } = GamepadButtons.East;
    public GamepadButtons South { get; init; } = GamepadButtons.South;
    public GamepadButtons West { get; init; } = GamepadButtons.West;
    public GamepadButtons LeftStick { get; init; } = GamepadButtons.LeftStick;
    public GamepadButtons RightStick { get; init; } = GamepadButtons.RightStick;
    public GamepadButtons L1 { get; init; } = GamepadButtons.L1;
    public GamepadButtons R1 { get; init; } = GamepadButtons.R1;
    public GamepadButtons L2 { get; init; } = GamepadButtons.L2;
    public GamepadButtons R2 { get; init; } = GamepadButtons.R2;
    public GamepadButtons Back { get; init; } = GamepadButtons.Back;
    public GamepadButtons Start { get; init; } = GamepadButtons.Start;
    public GamepadButtons DPadUp { get; init; } = GamepadButtons.DPadUp;
    public GamepadButtons DPadRight { get; init; } = GamepadButtons.DPadRight;
    public GamepadButtons DPadDown { get; init; } = GamepadButtons.DPadDown;
    public GamepadButtons DPadLeft { get; init; } = GamepadButtons.DPadLeft;
    public GamepadButtons Home { get; init; } = GamepadButtons.Home;
    public GamepadButtons Capture { get; init; } = GamepadButtons.Capture;
    // Sparse, immutable and optional for older profiles. A gesture consumes
    // its source, unlike Capture which is the independent mechanical click.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<GamepadButtons, Ps5TouchGesture>? Gestures { get; init; }

    public Ps5TouchGesture GestureOf(GamepadButtons source) =>
        Gestures != null && Gestures.TryGetValue(source, out var gesture) && Enum.IsDefined(gesture)
            ? gesture : Ps5TouchGesture.None;

    public FaceButtonProfile WithGesture(GamepadButtons source, Ps5TouchGesture gesture)
    {
        if (gesture == Ps5TouchGesture.None || !Enum.IsDefined(gesture))
            return WithTarget(source, GamepadButtons.None);
        var map = Gestures ?? ImmutableDictionary<GamepadButtons, Ps5TouchGesture>.Empty;
        return SetButton(source, GamepadButtons.None) with { Gestures = map.SetItem(source, gesture) };
    }

    public GamepadButtons TargetOf(GamepadButtons source) => source switch
    {
        GamepadButtons.North => North,
        GamepadButtons.East => East,
        GamepadButtons.South => South,
        GamepadButtons.West => West,
        GamepadButtons.LeftStick => LeftStick,
        GamepadButtons.RightStick => RightStick,
        GamepadButtons.L1 => L1,
        GamepadButtons.R1 => R1,
        GamepadButtons.L2 => L2,
        GamepadButtons.R2 => R2,
        GamepadButtons.Back => Back,
        GamepadButtons.Start => Start,
        GamepadButtons.DPadUp => DPadUp,
        GamepadButtons.DPadRight => DPadRight,
        GamepadButtons.DPadDown => DPadDown,
        GamepadButtons.DPadLeft => DPadLeft,
        GamepadButtons.Home => Home,
        GamepadButtons.Capture => Capture,
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    public FaceButtonProfile WithTarget(GamepadButtons source, GamepadButtons target)
    {
        var result = SetButton(source, target);
        if (Gestures == null || !Gestures.ContainsKey(source)) return result;
        return result with { Gestures = Gestures.Count == 1 ? null : Gestures.Remove(source) };
    }

    private FaceButtonProfile SetButton(GamepadButtons source, GamepadButtons target) => source switch
    {
        GamepadButtons.North => this with { North = target },
        GamepadButtons.East => this with { East = target },
        GamepadButtons.South => this with { South = target },
        GamepadButtons.West => this with { West = target },
        GamepadButtons.LeftStick => this with { LeftStick = target },
        GamepadButtons.RightStick => this with { RightStick = target },
        GamepadButtons.L1 => this with { L1 = target },
        GamepadButtons.R1 => this with { R1 = target },
        GamepadButtons.L2 => this with { L2 = target },
        GamepadButtons.R2 => this with { R2 = target },
        GamepadButtons.Back => this with { Back = target },
        GamepadButtons.Start => this with { Start = target },
        GamepadButtons.DPadUp => this with { DPadUp = target },
        GamepadButtons.DPadRight => this with { DPadRight = target },
        GamepadButtons.DPadDown => this with { DPadDown = target },
        GamepadButtons.DPadLeft => this with { DPadLeft = target },
        GamepadButtons.Home => this with { Home = target },
        GamepadButtons.Capture => this with { Capture = target },
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    public static bool SupportsTarget(GamepadButtons target, ViiperVirtualMode? mode = null)
    {
        if (target == GamepadButtons.None) return true;
        if (target is GamepadButtons.PaddleLeft or GamepadButtons.PaddleRight or GamepadButtons.Aux)
            return mode == ViiperVirtualMode.Pro2;
        if ((target & ~FaceButtonMapper.StandardMask) != 0 || !BitOperations.IsPow2((ulong)target)) return false;
        return target != GamepadButtons.Capture ||
            mode is not (ViiperVirtualMode.Xbox or ViiperVirtualMode.XboxProfessionalImuTest);
    }

    public FaceButtonProfile Normalize(ViiperVirtualMode? mode = null)
    {
        var sanitized = Enum.IsDefined(Preset) ? this : this with { Preset = FaceLayoutPreset.Custom };
        if (Gestures != null)
        {
            var map = Gestures;
            bool allowTouch = mode is null or ViiperVirtualMode.DualSenseLike or ViiperVirtualMode.DualSenseProfessionalImuTest;
            foreach (var (source, gesture) in Gestures)
            {
                if (!allowTouch || !Sources.Contains(source) || gesture == Ps5TouchGesture.None || !Enum.IsDefined(gesture))
                    map = map.Remove(source);
                else if (TargetOf(source) != GamepadButtons.None)
                    sanitized = sanitized.SetButton(source, GamepadButtons.None);
            }
            if (map.IsEmpty || !ReferenceEquals(map, Gestures))
                sanitized = sanitized with { Gestures = map.IsEmpty ? null : map };
        }
        foreach (var source in Sources)
            if (!SupportsTarget(sanitized.TargetOf(source), mode))
                sanitized = sanitized.WithTarget(source, GamepadButtons.None);
        return sanitized;
    }

    public bool SameMapping(FaceButtonProfile other) =>
        ReferenceEquals(this, other) || Sources.All(source =>
            TargetOf(source) == other.TargetOf(source) && GestureOf(source) == other.GestureOf(source));

    public static FaceButtonProfile ForPreset(FaceLayoutPreset preset, ViiperVirtualMode mode)
    {
        var result = new FaceButtonProfile { Preset = preset };
        if (preset == FaceLayoutPreset.NintendoNames && mode is not (ViiperVirtualMode.Pro1 or ViiperVirtualMode.Pro2))
            result = result with { North = GamepadButtons.West, East = GamepadButtons.South, South = GamepadButtons.East, West = GamepadButtons.North };
        return result.Normalize(mode);
    }
}

public sealed record FaceButtonConfiguration
{
    public FaceButtonProfile Pro2 { get; init; } = new();
    public FaceButtonProfile Pro1 { get; init; } = new();
    public FaceButtonProfile Xbox { get; init; } = new() { Capture = GamepadButtons.None };
    public FaceButtonProfile Ps5 { get; init; } = new();
    public FaceButtonConfiguration Normalize() => new()
    {
        Pro2 = (Pro2 ?? new()).Normalize(ViiperVirtualMode.Pro2),
        Pro1 = (Pro1 ?? new()).Normalize(ViiperVirtualMode.Pro1),
        Xbox = (Xbox ?? new()).Normalize(ViiperVirtualMode.Xbox),
        Ps5 = (Ps5 ?? new()).Normalize(ViiperVirtualMode.DualSenseLike)
    };

    public FaceButtonProfile ForMode(ViiperVirtualMode mode) => mode switch
    {
        ViiperVirtualMode.Pro2 => Pro2, ViiperVirtualMode.Pro1 => Pro1,
        ViiperVirtualMode.DualSenseLike or ViiperVirtualMode.DualSenseProfessionalImuTest => Ps5, _ => Xbox
    };

    public FaceButtonConfiguration WithMode(ViiperVirtualMode mode, FaceButtonProfile profile) => mode switch
    {
        ViiperVirtualMode.Pro2 => this with { Pro2 = profile.Normalize(mode) },
        ViiperVirtualMode.Pro1 => this with { Pro1 = profile.Normalize(mode) },
        ViiperVirtualMode.DualSenseLike or ViiperVirtualMode.DualSenseProfessionalImuTest => this with { Ps5 = profile.Normalize(mode) },
        _ => this with { Xbox = profile.Normalize(ViiperVirtualMode.Xbox) }
    };
}

// One instance per session. Compile only when its immutable profile changes.
// A physical press is translated once, before rear-button chords are added.
public sealed class FaceButtonMapper
{
    public const GamepadButtons FaceMask = GamepadButtons.North | GamepadButtons.East | GamepadButtons.South | GamepadButtons.West;
    public const GamepadButtons StandardMask = (GamepadButtons)((1UL << 18) - 1);
    private readonly GamepadButtons[] targets = new GamepadButtons[18];
    private FaceButtonProfile? current;
    private ViiperVirtualMode? currentMode;
    private GamepadButtons remapped, gestureSources;
    private GamepadButtons blocked;

    public void Reset()
    {
        current = null;
        currentMode = null;
        blocked = remapped = gestureSources = GamepadButtons.None;
    }

    private void SelectProfile(FaceButtonProfile profile, GamepadButtons down, ViiperVirtualMode? mode)
    {
        remapped = gestureSources = GamepadButtons.None;
        bool ps5 = mode is ViiperVirtualMode.DualSenseLike or ViiperVirtualMode.DualSenseProfessionalImuTest;
        foreach (var source in FaceButtonProfile.Sources)
        {
            int index = BitOperations.TrailingZeroCount((ulong)source);
            var target = profile.TargetOf(source);
            var gesture = ps5 ? profile.GestureOf(source) : Ps5TouchGesture.None;
            if (gesture != Ps5TouchGesture.None) gestureSources |= source;
            if (gesture != Ps5TouchGesture.None || !FaceButtonProfile.SupportsTarget(target, mode))
                target = GamepadButtons.None;
            // Suppress only changed sources already held during apply. Unrelated
            // movement and trigger holds must survive editing a different button.
            if (current != null && (targets[index] != target || current.GestureOf(source) != gesture))
                blocked |= down & source;
            targets[index] = target;
            if (target != source) remapped |= source;
        }
        current = profile;
        currentMode = mode;
    }

    // Translate a fresh frame exactly once. Native Pro2 extra buttons go
    // directly to the output, never through the physical GL/GR/C macro inputs.
    public GamepadState ApplyWithRear(GamepadState physical, ViiperVirtualMode mode,
        FaceButtonProfile profile, RearButtonMapper rear, RearButtonConfiguration extra, long ticks)
    {
        var mapped = MapButtons(physical, profile, mode, out var nativeExtras);
        return rear.Apply(mapped, mode, extra, ticks, nativeExtras,
            gestureSources == GamepadButtons.None ? null : profile,
            physical.Buttons & gestureSources & ~blocked);
    }

    // Stateless targets only, for button-only callers and stale-input fallback.
    public GamepadState Apply(GamepadState physical, FaceButtonProfile profile, ViiperVirtualMode? mode = null)
    {
        var mapped = MapButtons(physical, profile, mode, out var nativeExtras);
        if (nativeExtras == GamepadButtons.None) return mapped;
        if (ReferenceEquals(physical, mapped)) mapped = physical.Clone();
        mapped.Buttons |= nativeExtras;
        return mapped;
    }

    private GamepadState MapButtons(GamepadState physical, FaceButtonProfile profile,
        ViiperVirtualMode? mode, out GamepadButtons nativeExtras)
    {
        nativeExtras = GamepadButtons.None;
        if (!ReferenceEquals(current, profile) || mode != currentMode)
            SelectProfile(profile, physical.Buttons, mode);
        blocked &= physical.Buttons;
        var translated = (ulong)(physical.Buttons & remapped & ~blocked);
        if (translated == 0 && blocked == GamepadButtons.None) return physical;

        var buttons = physical.Buttons & StandardMask & ~(remapped | blocked);
        while (translated != 0)
        {
            buttons |= targets[BitOperations.TrailingZeroCount(translated)];
            translated &= translated - 1;
        }
        // Preserve diagonals but neutralize mutually exclusive directions from
        // a custom mapping. RearButtonBinding.SafeButtons strips extra bits, so
        // restore the untouched physical GL/GR/C separately.
        nativeExtras = buttons & ~StandardMask;
        buttons = (physical.Buttons & ~StandardMask) | RearButtonBinding.SafeButtons(buttons);
        if (buttons == physical.Buttons) return physical;
        var mapped = physical.Clone();
        mapped.Buttons = buttons;
        var changed = buttons ^ physical.Buttons;
        if ((changed & GamepadButtons.L2) != 0)
            mapped.L2 = mapped.IsPressed(GamepadButtons.L2) ? GamepadState.TriggerMax : (ushort)0;
        if ((changed & GamepadButtons.R2) != 0)
            mapped.R2 = mapped.IsPressed(GamepadButtons.R2) ? GamepadState.TriggerMax : (ushort)0;
        return mapped;
    }
}
