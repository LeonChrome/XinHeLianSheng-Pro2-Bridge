using System.Text.Json.Serialization;

namespace Y700Switch2V60Viiper;

public sealed record RumbleTuning(int Master = 100, int Left = 100, int Right = 100)
{
    // Percentages live with the named preset. Older banks omit these properties,
    // so use initializers to preserve their amplitudes, including intentional mute.
    public int LeftLow { get; init; } = 100;
    public int LeftHigh { get; init; } = 100;
    public int LeftBoost { get; init; }
    public int LeftSoften { get; init; }
    public int RightLow { get; init; } = 100;
    public int RightHigh { get; init; } = 100;
    public int RightBoost { get; init; }
    public int RightSoften { get; init; }

    public RumbleTuning Normalize() => this with
    {
        Master = Math.Clamp(Master,0,300),
        Left = Math.Clamp(Left,0,300), Right = Math.Clamp(Right,0,300),
        LeftLow = Math.Clamp(LeftLow,0,200), LeftHigh = Math.Clamp(LeftHigh,0,200),
        LeftBoost = Math.Clamp(LeftBoost,0,100), LeftSoften = Math.Clamp(LeftSoften,0,100),
        RightLow = Math.Clamp(RightLow,0,200), RightHigh = Math.Clamp(RightHigh,0,200),
        RightBoost = Math.Clamp(RightBoost,0,100), RightSoften = Math.Clamp(RightSoften,0,100)
    };

    public RumbleTuning WithoutHdTuning() => new(Master, Left, Right);

    public RumbleGainProfile Gain() => new(Master / 100d, Left / 100d, Right / 100d,
        new HdRumbleSide(LeftLow / 100d, LeftHigh / 100d, LeftBoost / 100d, LeftSoften / 100d),
        new HdRumbleSide(RightLow / 100d, RightHigh / 100d, RightBoost / 100d, RightSoften / 100d));
}

internal sealed record LiveBindings(FaceButtonConfiguration Keys, RearButtonConfiguration Extra);

public sealed record ButtonLayout(FaceButtonProfile Keys, RearButtonProfile Extra)
{
    public ButtonLayout Normalize(ViiperVirtualMode mode) => new((Keys ?? new()).Normalize(mode), (Extra ?? new()).Normalize());
}

// A preset name is unique only within a mode. A label is never used to route hardware.
public sealed record PresetEntry<T>(string Name, T Value) where T : class;

public sealed record PresetBank<T>(PresetEntry<T>[] Entries, int Index) where T : class
{
    [JsonIgnore] public PresetEntry<T> Current => Entries[Index];
    public static PresetBank<T> FromLegacy(T current) => new([new("默认",current)],0);
    public PresetBank<T> Normalize(T fallback, Func<T,T> normalize)
    {
        var clean = new List<PresetEntry<T>>();
        int active = 0;
        foreach (var pair in (Entries ?? []).Select((entry, i) => (entry, i)))
        {
            if (pair.entry?.Value == null) continue;
            string name = pair.entry.Name?.Trim() ?? "";
            if (!IsValid(name) || clean.Any(e=>SameName(e.Name,name))) continue;
            if (pair.i == Index) active = clean.Count;
            clean.Add(new(name, normalize(pair.entry.Value)));
        }
        return clean.Count == 0 ? FromLegacy(fallback) : new(clean.ToArray(), active);
    }

    private static bool SameName(string a, string b) => string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
    private static bool IsValid(string name) => name.Length is > 0 and <= 24 && !name.Any(char.IsControl);
    public PresetBank<T> Update(T value) => Replace(Current with { Value = value });
    private PresetBank<T> Replace(PresetEntry<T> entry)
    {
        var copy = Entries.ToArray();
        copy[Index] = entry;
        return new(copy, Index);
    }
    public PresetBank<T> Edit(PresetAction action, string name, T? value = null)
    {
        name = name.Trim();
        if (action == PresetAction.Select)
        {
            int index = Array.FindIndex(Entries,e=>SameName(e.Name,name));
            if (index < 0) throw new ArgumentException("预设不存在，请重新选择。");
            return this with { Index = index };
        }
        if (action == PresetAction.Delete)
        {
            if (Entries.Length == 1) throw new ArgumentException("每种模式至少保留一个预设。");
            return new(Entries.Where((_,i) => i != Index).ToArray(), Math.Max(Index - 1,0));
        }
        if (!IsValid(name)) throw new ArgumentException("请输入 1 到 24 个字符的名称。");
        if (Entries.Where((_,i) => action != PresetAction.Rename || i != Index).Any(e => SameName(e.Name,name)))
            throw new ArgumentException("当前模式已有同名预设。");
        return action switch
        {
            PresetAction.Rename => Replace(Current with { Name = name }),
            PresetAction.Copy => new([.. Entries, new(name, value ?? Current.Value)],Entries.Length),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
    }
}

public enum PresetAction { Select, Copy, Rename, Delete }

public sealed partial class V60UserSettings
{
    public Dictionary<string,PresetBank<RumbleTuning>> RumblePresets { get; set; } = new();
    public Dictionary<string,PresetBank<ButtonLayout>> MappingPresets { get; set; } = new();

    // First use imports the active 4.0/4.1 controls. Keep a mirror for older builds.
    public void InitializePresets()
    {
        RumblePresets ??= new();
        MappingPresets ??= new();
        foreach (var option in Pro2SlotModes.Options)
        {
            var keys = new ButtonLayout(FaceButtons.ForMode(option.Mode), RearButtons.ForMode(option.Mode) ?? new());
            var gain = new RumbleTuning((int)Math.Round(NormalizeRumbleMultiplier(RumbleMultiplier) * 100));
            RumblePresets[option.Key] = RumblePresets.GetValueOrDefault(option.Key)?.Normalize(gain,v=>v.Normalize())
                ?? PresetBank<RumbleTuning>.FromLegacy(gain);
            var maps = MappingPresets[option.Key] = MappingPresets.GetValueOrDefault(option.Key)?.Normalize(keys,v=>v.Normalize(option.Mode))
                ?? PresetBank<ButtonLayout>.FromLegacy(keys);
            FaceButtons = FaceButtons.WithMode(option.Mode, maps.Current.Value.Keys);
            RearButtons = RearButtons.WithMode(option.Mode, maps.Current.Value.Extra);
        }
    }
}
