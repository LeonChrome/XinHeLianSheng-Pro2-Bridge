using System.Threading;
using System.Windows.Input;
using System.Windows.Threading;

namespace Y700Switch2V60Viiper;

public sealed partial class MainViewModel
{
    public PresetPicker MappingPicker { get; private set; } = null!;
    public PresetPicker RumblePicker { get; private set; } = null!;
    public ICommand DiscardLayoutCommand { get; private set; } = null!;
    public ICommand ResetHandsCommand { get; private set; } = null!;
    public ICommand ResetHdTuningCommand { get; private set; } = null!;
    private LiveBindings relayBindings = null!;
    private ViiperVirtualMode tuningMode;
    private bool editingExtra;
    private readonly DispatcherTimer tuningCommit = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(350) };
    private bool pendingTuning;
    private string tuningStatus = "";
    public string TuningStatus { get => tuningStatus; private set { tuningStatus = value; OnPropertyChanged(); } }

    private static string ProfileKey(ViiperVirtualMode mode) => mode switch
    {
        ViiperVirtualMode.DualSenseProfessionalImuTest => "dualsense",
        ViiperVirtualMode.XboxProfessionalImuTest => "xbox",
        _ => Pro2SlotModes.FromMode(mode).Key
    };
    private static ViiperVirtualMode ModeForRear(string name) => name switch
    {
        "Pro1" => ViiperVirtualMode.Pro1, "Pro2" => ViiperVirtualMode.Pro2,
        "PS5" => ViiperVirtualMode.DualSenseLike, _ => ViiperVirtualMode.Xbox
    };

    private void InitializePresetControls()
    {
        relayBindings = new(userSettings.FaceButtons,userSettings.RearButtons);
        MappingPicker = new(mode => FaceEditingMode = mode, EditLayoutPreset);
        RumblePicker = new(SelectTuningMode, EditRumblePreset);
        DiscardLayoutCommand = new RelayCommand(_ =>
        {
            DiscardFaceDraftCommand.Execute(null);
            DiscardRearDraftCommand.Execute(null);
            RearSettingsStatus = "已撤销当前预设的更改。";
            RefreshMappingControls();
        });
        ResetHandsCommand = new RelayCommand(_ => ChangeTuning(CurrentTuning with { Left=100, Right=100 }));
        ResetHdTuningCommand = new RelayCommand(_ => ChangeTuning(CurrentTuning.WithoutHdTuning()));
        tuningCommit.Tick += (_,_) => FlushTuning();
        FollowPrimaryMode(pro2Slots[0].SelectedMode);
    }
    private void FollowPrimaryMode(ViiperVirtualMode mode)
    {
        if (MappingPicker == null) return;
        var normal = Pro2SlotModes.FromKey(ProfileKey(mode)).Mode;
        FaceEditingMode = normal;
        SyncMappingModeFromFace();
        SelectTuningMode(normal);
    }

    public bool EditingExtra
    {
        get => editingExtra;
        set { if (editingExtra == value) return; editingExtra = value; OnPropertyChanged(); OnPropertyChanged(nameof(EditingRegular)); }
    }
    public bool EditingRegular { get => !EditingExtra; set { if(value) EditingExtra = false; } }
    public bool HasLayoutDraft => HasFaceDraft || HasRearDraft;
    public string LayoutDraftLabel => HasLayoutDraft ? "未保存 · 切换模式保留草稿" : "已保存";
    public string ExtraModeHint => FaceEditingMode == ViiperVirtualMode.Pro2 ? "未启用的按键保留原生功能" : "使用输出手柄的按键名称";

    private void SyncMappingModeFromFace()
    {
        RearEditingMode = FaceEditingMode switch
        {
            ViiperVirtualMode.Pro2 => "Pro2", ViiperVirtualMode.Pro1 => "Pro1",
            ViiperVirtualMode.DualSenseLike => "PS5", _ => "Xbox"
        };
        RefreshMappingControls();
    }

    private void RefreshMappingControls()
    {
        if (MappingPicker == null) return;
        MappingPicker.Refresh(FaceEditingMode,CurrentLayouts,!HasLayoutDraft && !Busy);
        OnPropertyChanged(nameof(LayoutDraftLabel)); OnPropertyChanged(nameof(HasLayoutDraft));
        OnPropertyChanged(nameof(ExtraModeHint));
    }
    private PresetBank<ButtonLayout> CurrentLayouts => userSettings.MappingPresets[ProfileKey(FaceEditingMode)];
    private bool EditLayoutPreset(PresetAction action,string name)
    {
        if (Busy) { RearSettingsStatus = "请等待连接或模式切换完成。"; return false; }
        if (action == PresetAction.Copy) return CommitLayout(name);
        if (HasLayoutDraft) { RearSettingsStatus = "请先保存或撤销更改。"; return false; }
        try
        {
            var next = CurrentLayouts.Edit(action,name);
            WriteLayout(next);
            if (action != PresetAction.Rename)
            {
                RestoreFaceDraft(next.Current.Value.Keys);
                AcceptFaceDraft();
                LoadRearDraft(next.Current.Value.Extra,dirty:false);
            }
            RearSettingsStatus = action == PresetAction.Rename ? "已重命名。" : "已应用 · " + next.Current.Name;
            RefreshMappingControls();
            return true;
        }
        catch (Exception ex) { RearSettingsStatus = FirstLine(ex.Message); return false; }
    }

    private bool CommitLayout(string? copyName)
    {
        if (Busy) { RearSettingsStatus = "请等待连接或模式切换完成后再保存。"; return false; }
        if (!TryCaptureFaceDraft(out var keys, out var error))
        {
            EditingExtra = false;
            RearSettingsStatus = error;
            return false;
        }
        if (!TryCaptureRearDraft(out var extra, out bool incomplete)) return false;
        if (incomplete && copyName != null)
        {
            EditingExtra = true;
            RearSettingsStatus = "请先修正顺序动作，再另存预设。";
            return false;
        }
        try
        {
            var values = new ButtonLayout(keys,extra);
            var bank = copyName == null ? CurrentLayouts.Update(values) : CurrentLayouts.Edit(PresetAction.Copy,copyName,values);
            WriteLayout(bank);
        }
        catch (Exception ex) { RearSettingsStatus = "保存失败：" + FirstLine(ex.Message); return false; }
        AcceptFaceDraft();
        if (!incomplete) rearDirtyModes.Remove(RearEditingMode);
        RefreshRearDraftStatus();
        RearSettingsStatus = incomplete ? "已停用有误的顺序动作，保留原配置。请修正草稿或撤销更改。" : "已保存并应用。";
        FaceStatus = "已保存并应用。";
        if (RearEditingMode == "PS5")
            AppendLog($"[PS5_TOUCH_CONFIG] GL={extra.Left.TouchGesture} GR={extra.Right.TouchGesture} C={extra.C.TouchGesture} single_finger=true gestures_in_sequences=true repeat_only_when_selected=true");
        return true;
    }

    private void WriteLayout(PresetBank<ButtonLayout> next)
    {
        var old = CurrentLayouts;
        var key = ProfileKey(FaceEditingMode);
        var before = new LiveBindings(userSettings.FaceButtons,userSettings.RearButtons);
        var updated = new LiveBindings(before.Keys.WithMode(FaceEditingMode,next.Current.Value.Keys),
            before.Extra.WithMode(FaceEditingMode,next.Current.Value.Extra));
        userSettings.MappingPresets[key] = next;
        userSettings.FaceButtons = updated.Keys;
        userSettings.RearButtons = updated.Extra;
        try { if (!previewOnly) userSettings.Save(); }
        catch
        {
            userSettings.MappingPresets[key] = old;
            userSettings.FaceButtons = before.Keys;
            userSettings.RearButtons = before.Extra;
            throw;
        }
        // Each input frame sees both halves from the same commit, including on the radio thread.
        Volatile.Write(ref relayBindings,updated);
        session?.PublishMappings(updated);
        foreach(var slot in pro2Slots) slot.Session?.PublishMappings(updated);
        AppendLog($"[BUTTON_PRESET] mode={key} index={next.Index} count={next.Entries.Length} applied=true");
    }

    private PresetBank<RumbleTuning> CurrentRumbles => userSettings.RumblePresets[ProfileKey(tuningMode)];
    private RumbleTuning CurrentTuning => CurrentRumbles.Current.Value;
    private RumbleGainProfile GainFor(ViiperVirtualMode mode) => userSettings.RumblePresets[ProfileKey(mode)].Current.Value.Gain();
    private ViiperVirtualMode SlotOutputMode(Pro2ControllerSlot slot) =>
        slot.Session?.Profile.Mode ?? (slot.Index == 1 ? session?.Profile.Mode : null) ?? slot.SelectedMode;
    private void ApplySlotGain(Pro2ControllerSlot slot,ViiperVirtualMode mode)
    {
        var gain = GainFor(mode);
        slot.InputSource.SetRumbleGain(gain);
        slot.PhysicalInput?.SetRumbleGain(gain);
    }
    private void ApplyTuningToOutputs()
    {
        foreach(var slot in pro2Slots)
        {
            var liveMode = SlotOutputMode(slot);
            if (ProfileKey(liveMode) == ProfileKey(tuningMode)) ApplySlotGain(slot,liveMode);
        }
        if (wirelessOutput is { } relay && activeRelay is { } live && ProfileKey(live.Mode)==ProfileKey(tuningMode))
            relay.RumbleProfile = GainFor(live.Mode);
    }
    public int LeftStrength { get => CurrentTuning.Left; set => ChangeTuning(CurrentTuning with {Left=value}); }
    public int RightStrength { get => CurrentTuning.Right; set => ChangeTuning(CurrentTuning with {Right=value}); }
    public int LeftLow { get => CurrentTuning.LeftLow; set => ChangeTuning(CurrentTuning with { LeftLow = value }); }
    public int LeftHigh { get => CurrentTuning.LeftHigh; set => ChangeTuning(CurrentTuning with { LeftHigh = value }); }
    public int LeftBoost { get => CurrentTuning.LeftBoost; set => ChangeTuning(CurrentTuning with { LeftBoost = value }); }
    public int LeftSoften { get => CurrentTuning.LeftSoften; set => ChangeTuning(CurrentTuning with { LeftSoften = value }); }
    public int RightLow { get => CurrentTuning.RightLow; set => ChangeTuning(CurrentTuning with { RightLow = value }); }
    public int RightHigh { get => CurrentTuning.RightHigh; set => ChangeTuning(CurrentTuning with { RightHigh = value }); }
    public int RightBoost { get => CurrentTuning.RightBoost; set => ChangeTuning(CurrentTuning with { RightBoost = value }); }
    public int RightSoften { get => CurrentTuning.RightSoften; set => ChangeTuning(CurrentTuning with { RightSoften = value }); }
    public bool HasHdTuning => CurrentTuning != CurrentTuning.WithoutHdTuning();
    public string LeftEffective => EffectiveLabel(CurrentTuning.Master, LeftStrength);
    public string RightEffective => EffectiveLabel(CurrentTuning.Master, RightStrength);
    private static string EffectiveLabel(int master,int side)
    {
        double value = master * side / 100d;
        return value > 300 ? "合计 300% · 已封顶" : $"合计 {value:0.##}%";
    }
    public System.Windows.Media.ImageSource Pro2Artwork => ControllerConnectionArtwork.For(ControllerInputKind.Pro2Ble);
    private void SelectTuningMode(ViiperVirtualMode mode)
    {
        if (mode != tuningMode) { CancelHdTrial(); HdTrialStatus=""; FlushTuning(); tuningMode=mode; if (!pendingTuning) TuningStatus=""; }
        RefreshTuning();
    }
    private void ChangeTuning(RumbleTuning value)
    {
        value = value.Normalize();
        if (CurrentTuning == value) return;
        userSettings.RumblePresets[ProfileKey(tuningMode)] = CurrentRumbles.Update(value);
        ApplyTuningToOutputs();
        TuningStatus = "";
        RefreshTuning();
        // Apply immediately. Coalesce slider disk writes, then flush before shutdown or switching modes.
        if (previewOnly) return;
        pendingTuning = true;
        tuningCommit.Stop(); tuningCommit.Start();
    }
    private bool EditRumblePreset(PresetAction action,string name)
    {
        CancelHdTrial(); HdTrialStatus="";
        var before = CurrentRumbles;
        try
        {
            var next = before.Edit(action,name);
            userSettings.RumblePresets[ProfileKey(tuningMode)] = next;
            UpdateLegacyGain();
            if (!previewOnly) userSettings.Save();
            tuningCommit.Stop(); pendingTuning = false;
            ApplyTuningToOutputs();
            RefreshTuning();
            TuningStatus="已保存";
            return true;
        }
        catch(Exception ex)
        {
            userSettings.RumblePresets[ProfileKey(tuningMode)] = before;
            UpdateLegacyGain();
            TuningStatus = FirstLine(ex.Message);
            return false;
        }
    }
    private void UpdateLegacyGain() =>
        userSettings.RumbleMultiplier = userSettings.RumblePresets[ProfileKey(pro2Slots[0].SelectedMode)].Current.Value.Master / 100d;
    private void FlushTuning()
    {
        tuningCommit.Stop();
        if (!pendingTuning) return;
        try
        {
            if (!previewOnly) userSettings.Save();
            pendingTuning = false;
            TuningStatus = "已保存";
            AppendLog($"[RUMBLE_PRESET] mode={tuningMode} {CurrentTuning.Gain().Telemetry}");
        }
        catch(Exception ex) { TuningStatus="保存失败 · "+FirstLine(ex.Message); AppendLog("[RUMBLE_PRESET] "+TuningStatus); }
    }
    private void RefreshTuning()
    {
        UpdateLegacyGain();
        RumblePicker.Refresh(tuningMode,CurrentRumbles,true);
        foreach (var property in new[]{nameof(RumblePercent), nameof(RumblePercentText), nameof(RumbleMultiplier), nameof(RumbleMultiplierText),
                     nameof(LeftStrength), nameof(RightStrength), nameof(LeftEffective), nameof(RightEffective),
                     nameof(LeftLow), nameof(LeftHigh), nameof(LeftBoost), nameof(LeftSoften),
                     nameof(RightLow), nameof(RightHigh), nameof(RightBoost), nameof(RightSoften), nameof(HasHdTuning)})
            OnPropertyChanged(property);
    }
}
