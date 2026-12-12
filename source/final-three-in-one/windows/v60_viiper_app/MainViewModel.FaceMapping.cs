using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;

namespace Y700Switch2V60Viiper;

public sealed record FaceKeyChoice(GamepadButtons Button, string Label, Ps5TouchGesture Gesture = Ps5TouchGesture.None)
{
    public string Symbol => Gesture != Ps5TouchGesture.None ? Label : Button == GamepadButtons.None ? "—" : Label.Split(' ')[0];
}
public sealed record FacePresetChoice(FaceLayoutPreset Preset, string Label);
public sealed record FaceMappingGroup(string Title, IReadOnlyList<FaceBindingEditor> Rows);
public sealed class FaceBindingEditor : INotifyPropertyChanged
{
    private FaceKeyChoice chosen;
    public GamepadButtons Source { get; }
    public GamepadButtons DefaultTarget { get; }
    public string PhysicalLabel { get; }
    public string Position { get; }
    public IReadOnlyList<FaceKeyChoice> Choices { get; }
    public FaceKeyChoice Chosen
    {
        get => chosen;
        set
        {
            if (value == null || value == chosen || !Choices.Contains(value)) return;
            chosen = value;
            foreach (string property in new[]{nameof(Chosen),nameof(Target),nameof(Gesture),nameof(TargetLabel),
                nameof(TargetSymbol),nameof(PreviewDescription),nameof(IsModified)})
                PropertyChanged?.Invoke(this, new(property));
        }
    }
    // Click and touch trajectories are different commands, even for the same touchpad.
    public GamepadButtons Target
    {
        get => chosen.Button;
        set => Select(value,Ps5TouchGesture.None);
    }
    public Ps5TouchGesture Gesture => chosen.Gesture;
    public void Select(GamepadButtons button,Ps5TouchGesture gesture)
    {
        var result = Choices.FirstOrDefault(c => c.Gesture == gesture && (gesture != Ps5TouchGesture.None || c.Button == button));
        if (result != null) Chosen = result;
    }
    public bool IsModified => Gesture != Ps5TouchGesture.None || Target != DefaultTarget;
    public string TargetLabel => chosen.Label;
    public string TargetSymbol => chosen.Symbol;
    public string PreviewDescription => $"实体 {PhysicalLabel}（{Position}） → {TargetLabel}";
    public FaceBindingEditor(GamepadButtons source, string label, string position, IReadOnlyList<FaceKeyChoice> choices, GamepadButtons key)
    {
        Source = source;
        DefaultTarget = choices.Any(c => c.Button == source) ? source : GamepadButtons.None;
        PhysicalLabel = label;
        Position = position;
        Choices = choices;
        chosen = choices.First(c => c.Gesture == Ps5TouchGesture.None && c.Button == GamepadButtons.None);
        Target = key;
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed partial class MainViewModel
{
    private readonly Dictionary<ViiperVirtualMode, ObservableCollection<FaceBindingEditor>> faceDrafts = new();
    private readonly Dictionary<ViiperVirtualMode, IReadOnlyList<FaceMappingGroup>> faceGroups = new();
    private readonly Dictionary<ViiperVirtualMode, FaceLayoutPreset> facePresets = new();
    private readonly HashSet<ViiperVirtualMode> faceDirty = new();
    private ViiperVirtualMode faceEditingMode = ViiperVirtualMode.Xbox;
    private bool changingFacePreset;
    private string faceStatus = "";
    public IReadOnlyList<Pro2SlotModeOption> FaceModes => Pro2SlotModes.Options;
    public IReadOnlyList<FacePresetChoice> FacePresets { get; } = [new(FaceLayoutPreset.Position,"按位置（默认）"),
        new(FaceLayoutPreset.NintendoNames,"Pro2 字母对应"), new(FaceLayoutPreset.Xbox,"Xbox 位置习惯"),
        new(FaceLayoutPreset.PlayStation,"PS5 位置习惯"), new(FaceLayoutPreset.Custom,"自定义")];
    public ViiperVirtualMode FaceEditingMode
    {
        get => faceEditingMode;
        set
        {
            if (!faceDrafts.ContainsKey(value) || value == faceEditingMode) return;
            faceEditingMode = value;
            FaceStatus = "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(FaceRows));
            OnPropertyChanged(nameof(FaceGroups));
            OnPropertyChanged(nameof(FaceModeLabel));
            OnPropertyChanged(nameof(FaceCaptureHint));
            RefreshFacePage();
            SyncMappingModeFromFace();
        }
    }
    public FaceLayoutPreset SelectedFacePreset
    {
        get => facePresets[faceEditingMode];
        set
        {
            if (!Enum.IsDefined(value) || value == SelectedFacePreset) return;
            if (value == FaceLayoutPreset.Custom) facePresets[faceEditingMode] = value;
            else LoadFaceDraft(FaceButtonProfile.ForPreset(value, faceEditingMode), faceOnly: true);
            MarkFaceDraft();
        }
    }
    public ObservableCollection<FaceBindingEditor> FaceRows => faceDrafts[faceEditingMode];
    public IReadOnlyList<FaceMappingGroup> FaceGroups => faceGroups[faceEditingMode];
    public bool HasFaceDraft => faceDirty.Contains(faceEditingMode);
    public string FaceDraftStatus => HasFaceDraft ? "未保存 · 切换保留草稿" : "已保存";
    public string FaceStatus { get => faceStatus; private set { faceStatus = value; OnPropertyChanged(); } }
    public string FaceModeLabel => Pro2SlotModes.FromMode(faceEditingMode).Label;
    public string FaceCaptureHint => faceEditingMode switch
    {
        ViiperVirtualMode.Xbox => "Xbox 没有独立截图键，可把实体截图键改为其他按键。",
        ViiperVirtualMode.DualSenseLike => "每个按键都可选择触控板点击、轻触、滑动或画圈。",
        ViiperVirtualMode.Pro2 => "可输出原生 GL、GR 和 C 键，不触发背键动作。",
        _ => "截图和 HOME 可分别指定输出。"
    };
    public string FacePresetHint => SelectedFacePreset switch
    {
        FaceLayoutPreset.NintendoNames when faceEditingMode == ViiperVirtualMode.DualSenseLike => "A 对应 ×，B 对应 ○，X 对应 □，Y 对应 △。",
        FaceLayoutPreset.NintendoNames => "实体按键和输出按键的字母一致。",
        FaceLayoutPreset.Custom => "选「不输出」可停用按键。",
        _ => "面键按上下左右的实际位置对应。"
    };

    // Duplicate outputs are valid. Explain their cost without blocking deliberate remaps.
    public string FaceMappingNotice
    {
        get
        {
            var notes = new List<string>();
            foreach (var group in FaceRows.Where(r => r.Target != GamepadButtons.None || r.IsModified).GroupBy(row => row.Chosen))
            {
                var labels = string.Join("、", group.Select(row => row.PhysicalLabel));
                if (group.Key.Button == GamepadButtons.None && group.Key.Gesture == Ps5TouchGesture.None) notes.Add(labels + " 已停用");
                else if (group.Count() > 1) notes.Add(labels + " 共用 " + group.First().TargetSymbol);
            }
            var unused = FaceRows[0].Choices
                .Where(choice => (choice.Button & FaceButtonMapper.StandardMask) != 0 && FaceRows.All(row => row.Target != choice.Button))
                .Select(choice => choice.Symbol).ToArray();
            if (unused.Length != 0) notes.Add("常规键无法输出 " + string.Join("、", unused));
            return string.Join(" · ", notes);
        }
    }
    public ICommand SaveFaceMappingCommand { get; private set; } = null!;
    public ICommand ResetFaceMappingCommand { get; private set; } = null!;
    public ICommand DiscardFaceDraftCommand { get; private set; } = null!;

    public static string FaceLabel(ViiperVirtualMode mode, GamepadButtons key)
    {
        bool nintendo = mode is ViiperVirtualMode.Pro1 or ViiperVirtualMode.Pro2;
        bool ps5 = mode is ViiperVirtualMode.DualSenseLike or ViiperVirtualMode.DualSenseProfessionalImuTest;
        return key switch
        {
            GamepadButtons.North => nintendo ? "X · 上" : ps5 ? "△ · 上" : "Y · 上",
            GamepadButtons.East => nintendo ? "A · 右" : ps5 ? "○ · 右" : "B · 右",
            GamepadButtons.South => nintendo ? "B · 下" : ps5 ? "× · 下" : "A · 下",
            GamepadButtons.West => nintendo ? "Y · 左" : ps5 ? "□ · 左" : "X · 左",
            GamepadButtons.LeftStick => ps5 ? "L3 · 左摇杆" : "LS · 左摇杆",
            GamepadButtons.RightStick => ps5 ? "R3 · 右摇杆" : "RS · 右摇杆",
            GamepadButtons.L1 => nintendo ? "L" : ps5 ? "L1" : "LB",
            GamepadButtons.R1 => nintendo ? "R" : ps5 ? "R1" : "RB",
            GamepadButtons.L2 => nintendo ? "ZL" : ps5 ? "L2" : "LT",
            GamepadButtons.R2 => nintendo ? "ZR" : ps5 ? "R2" : "RT",
            GamepadButtons.Back => nintendo ? "−" : ps5 ? "Create" : "View",
            GamepadButtons.Start => nintendo ? "+" : ps5 ? "Options" : "Menu",
            GamepadButtons.DPadUp => "↑ · 方向上",
            GamepadButtons.DPadDown => "↓ · 方向下",
            GamepadButtons.DPadLeft => "← · 方向左",
            GamepadButtons.DPadRight => "→ · 方向右",
            GamepadButtons.Home => nintendo ? "HOME" : ps5 ? "PS" : "Xbox",
            GamepadButtons.Capture when nintendo => "截图",
            GamepadButtons.Capture when ps5 => "触控板点击",
            GamepadButtons.PaddleLeft when mode == ViiperVirtualMode.Pro2 => "GL · 左背键",
            GamepadButtons.PaddleRight when mode == ViiperVirtualMode.Pro2 => "GR · 右背键",
            GamepadButtons.Aux when mode == ViiperVirtualMode.Pro2 => "C · 语音键",
            _ => "不输出"
        };
    }

    private void InitializeFaceMapping()
    {
        faceEditingMode = Pro2SlotModes.FromKey(userSettings.SelectedModeKey).Mode;
        userSettings.FaceButtons = (userSettings.FaceButtons ?? new()).Normalize();
        foreach (var mode in Pro2SlotModes.Options.Select(m => m.Mode))
        {
            var profile = userSettings.FaceButtons.ForMode(mode);
            var choices = FaceButtonProfile.Sources.Where(key => FaceButtonProfile.SupportsTarget(key, mode))
                .Select(key => new FaceKeyChoice(key, FaceLabel(mode, key))).ToList();
            if (mode == ViiperVirtualMode.Pro2)
                foreach (var key in new[] { GamepadButtons.PaddleLeft, GamepadButtons.PaddleRight, GamepadButtons.Aux })
                    if (FaceButtonProfile.SupportsTarget(key,mode)) choices.Add(new(key, FaceLabel(mode,key)));
            if (mode == ViiperVirtualMode.DualSenseLike)
                choices.AddRange(Ps5TouchGestures.Choices.Where(c=>c.Gesture!=Ps5TouchGesture.None)
                    .Select(c=>new FaceKeyChoice(GamepadButtons.None, "触控板 · " + c.Label, c.Gesture)));
            choices.Add(new(GamepadButtons.None,"不输出"));
            var rows = new ObservableCollection<FaceBindingEditor>();
            string[] physical = ["X", "A", "B", "Y", "LS", "RS", "L", "R", "ZL", "ZR", "−", "+", "↑", "→", "↓", "←", "HOME", "截图"];
            string[] positions = ["上", "右", "下", "左", "左摇杆按下", "右摇杆按下", "左肩键", "右肩键", "左扳机", "右扳机", "减号", "加号", "方向上", "方向右", "方向下", "方向左", "主菜单", "截屏"];
            foreach (var source in FaceButtonProfile.Sources)
            {
                var row = new FaceBindingEditor(source, physical[rows.Count], positions[rows.Count], choices, profile.TargetOf(source));
                row.Select(profile.TargetOf(source),profile.GestureOf(source));
                rows.Add(row);
            }
            faceDrafts[mode] = rows;
            faceGroups[mode] = [new("面键与摇杆按下", rows.Take(6).ToArray()),
                new("肩键、扳机与菜单", rows.Skip(6).Take(6).ToArray()), new("方向键与系统", rows.Skip(12).ToArray())];
            facePresets[mode] = profile.Preset;
            foreach (var row in rows)
                row.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName != nameof(FaceBindingEditor.Target) || changingFacePreset) return;
                    if ((row.Source & FaceButtonMapper.FaceMask) != 0) facePresets[mode] = FaceLayoutPreset.Custom;
                    if (mode == faceEditingMode) MarkFaceDraft();
                    else faceDirty.Add(mode);
                };
        }
        SaveFaceMappingCommand = new RelayCommand(_ => SaveFaceMapping(), _ => !Busy);
        ResetFaceMappingCommand = new RelayCommand(_ =>
        {
            LoadFaceDraft(FaceButtonProfile.ForPreset(FaceLayoutPreset.Position, faceEditingMode));
            MarkFaceDraft();
        });
        DiscardFaceDraftCommand = new RelayCommand(_ =>
        {
            if (!HasFaceDraft) return;
            LoadFaceDraft(userSettings.FaceButtons.ForMode(faceEditingMode));
            AcceptFaceDraft();
            FaceStatus = "已恢复上次保存的映射。";
        });
    }

    private void MarkFaceDraft()
    {
        faceDirty.Add(faceEditingMode);
        RearSettingsStatus = "";
        FaceStatus = "";
        RefreshFacePage();
    }
    private void LoadFaceDraft(FaceButtonProfile profile, bool faceOnly = false)
    {
        changingFacePreset = true;
        try
        {
            facePresets[faceEditingMode] = profile.Preset;
            foreach (var row in FaceRows)
                if (!faceOnly || (row.Source & FaceButtonMapper.FaceMask) != 0)
                    row.Select(profile.TargetOf(row.Source),profile.GestureOf(row.Source));
        }
        finally { changingFacePreset = false; }
    }
    public void RestoreFaceDraft(FaceButtonProfile profile)
    {
        LoadFaceDraft(profile.Normalize(faceEditingMode));
        MarkFaceDraft();
    }
    public FaceButtonProfile CaptureFaceDraft()
    {
        var profile = FaceButtonProfile.ForPreset(SelectedFacePreset, faceEditingMode);
        foreach (var row in FaceRows)
        {
            if (row.Gesture != Ps5TouchGesture.None) profile = profile.WithGesture(row.Source,row.Gesture);
            else if (profile.TargetOf(row.Source) != row.Target || profile.GestureOf(row.Source) != Ps5TouchGesture.None)
                profile = profile.WithTarget(row.Source, row.Target);
        }
        return profile.Normalize(faceEditingMode);
    }
    public bool TryCaptureFaceDraft(out FaceButtonProfile profile, out string error)
    {
        error = "";
        foreach (var row in FaceRows)
        {
            if (row.Gesture != Ps5TouchGesture.None
                ? faceEditingMode == ViiperVirtualMode.DualSenseLike && Enum.IsDefined(row.Gesture)
                : FaceButtonProfile.SupportsTarget(row.Target, faceEditingMode)) continue;
            error = $"{FaceModeLabel} 不支持「{row.PhysicalLabel}」当前指定的输出。";
            profile = userSettings.FaceButtons.ForMode(faceEditingMode);
            return false;
        }
        profile = CaptureFaceDraft();
        return true;
    }
    public void AcceptFaceDraft()
    {
        faceDirty.Remove(faceEditingMode);
        FaceStatus = "";
        RefreshFacePage();
    }
    private void RefreshFacePage()
    {
        OnPropertyChanged(nameof(SelectedFacePreset));
        OnPropertyChanged(nameof(FaceDraftStatus));
        OnPropertyChanged(nameof(FacePresetHint));
        OnPropertyChanged(nameof(HasFaceDraft));
        OnPropertyChanged(nameof(FaceMappingNotice));
        RefreshMappingControls();
    }
    private void SaveFaceMapping() => ApplyRearButtonSettings();
}
