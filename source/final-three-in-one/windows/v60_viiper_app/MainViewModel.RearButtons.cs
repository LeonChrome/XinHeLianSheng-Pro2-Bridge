using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;

namespace Y700Switch2V60Viiper;

public sealed partial class MainViewModel
{
    private readonly Dictionary<string, ObservableCollection<RearButtonEditor>> rearEditors = new();
    private readonly HashSet<string> rearDirtyModes = new();
    private string rearEditingMode = "Xbox", rearSettingsStatus = "";
    private int selectedRearIndex;
    public IReadOnlyList<string> RearModes { get; } = ["Pro2", "Pro1", "Xbox", "PS5"];
    public string RearEditingMode
    {
        get => rearEditingMode;
        set { if (!RearModes.Contains(value) || rearEditingMode == value) return; rearEditingMode = value; FaceEditingMode = ModeForRear(value); RearSettingsStatus = ""; RefreshRearSelection(); OnPropertyChanged();
            OnPropertyChanged(nameof(RearEditors)); OnPropertyChanged(nameof(SelectedRearIndex)); OnPropertyChanged(nameof(SelectedRearEditor)); RefreshRearDraftStatus(); }
    }
    public ObservableCollection<RearButtonEditor> RearEditors => rearEditors[rearEditingMode];
    public int SelectedRearIndex
    {
        get => selectedRearIndex;
        set { if (value < 0 || value >= RearEditors.Count) return; selectedRearIndex = value; RefreshRearSelection();
            OnPropertyChanged(); OnPropertyChanged(nameof(SelectedRearEditor)); }
    }
    public RearButtonEditor SelectedRearEditor
    {
        get => RearEditors[selectedRearIndex];
        set
        {
            int index = RearEditors.IndexOf(value);
            if (index < 0) return;
            SelectedRearIndex = index;
        }
    }
    public string RearSettingsStatus
    { get => rearSettingsStatus; private set { rearSettingsStatus = value; OnPropertyChanged(); } }
    public bool HasRearDraft => rearDirtyModes.Contains(RearEditingMode);
    public string RearDraftStatus => HasRearDraft ? "未保存 · 切换保留草稿" : "已保存";
    public ICommand ApplyRearButtonsCommand { get; private set; } = null!;
    public ICommand ResetRearButtonsCommand { get; private set; } = null!;
    public ICommand DiscardRearDraftCommand { get; private set; } = null!;
    public ICommand SelectRearButtonCommand { get; private set; } = null!;
    public ICommand CancelRearButtonsCommand { get; private set; } = null!;
    private void RefreshRearSelection()
    {
        for (int i = 0; i < RearEditors.Count; i++) RearEditors[i].IsSelected = i == selectedRearIndex;
    }

    private void InitializeRearButtonSettings()
    {
        rearEditingMode = Pro2SlotModes.FromKey(userSettings.SelectedModeKey).Mode switch
        {
            ViiperVirtualMode.DualSenseLike => "PS5",
            ViiperVirtualMode.Pro1 => "Pro1",
            ViiperVirtualMode.Pro2 => "Pro2",
            _ => "Xbox"
        };
        var config = userSettings.RearButtons.Normalize();
        rearEditors["Xbox"] = MakeRearEditors(false, config.Xbox);
        rearEditors["PS5"] = MakeRearEditors(true, config.Ps5);
        rearEditors["Pro2"] = MakeRearEditors(false, config.Pro2, true);
        rearEditors["Pro1"] = MakeRearEditors(false, config.Pro1, true);
        foreach (string mode in RearModes) TrackRearDraft(mode);
        RefreshRearSelection();
        SelectRearButtonCommand = new RelayCommand(parameter =>
        { if (parameter is RearButtonEditor editor) SelectedRearEditor = editor; });
        ApplyRearButtonsCommand = new RelayCommand(_ => ApplyRearButtonSettings(), _ => !Busy);
        CancelRearButtonsCommand = new RelayCommand(_ =>
        {
            CancelWirelessRearButtons();
            session?.CancelRearButtons();
            foreach (var slot in pro2Slots) slot.Session?.CancelRearButtons();
            RearSettingsStatus = "已请求停止背键与 C 键；松开后重新按下可再次使用。";
        });
        ResetRearButtonsCommand = new RelayCommand(_ =>
        {
            LoadRearDraft(new(), dirty: true);
            RearSettingsStatus = $"已重置 {RearEditingMode} 的三个按键，保存后生效。";
        });
        DiscardRearDraftCommand = new RelayCommand(_ =>
        {
            if (!HasRearDraft) return;
            LoadRearDraft(SavedRearProfile, dirty: false);
            RearSettingsStatus = $"已恢复 {RearEditingMode} 上次保存的配置。";
        });
    }
    private RearButtonProfile SavedRearProfile => RearEditingMode switch
    {
        "PS5" => userSettings.RearButtons.Ps5,
        "Pro1" => userSettings.RearButtons.Pro1,
        "Pro2" => userSettings.RearButtons.Pro2,
        _ => userSettings.RearButtons.Xbox
    };
    private void LoadRearDraft(RearButtonProfile profile, bool dirty)
    {
        rearEditors[RearEditingMode] = MakeRearEditors(RearEditingMode == "PS5", profile, RearEditingMode is "Pro1" or "Pro2");
        TrackRearDraft(RearEditingMode);
        if (dirty) rearDirtyModes.Add(RearEditingMode); else rearDirtyModes.Remove(RearEditingMode);
        RefreshRearDraftStatus();
        RefreshRearSelection();
        OnPropertyChanged(nameof(RearEditors));
        OnPropertyChanged(nameof(SelectedRearIndex));
        OnPropertyChanged(nameof(SelectedRearEditor));
    }
    private void RefreshRearDraftStatus()
    {
        OnPropertyChanged(nameof(RearDraftStatus));
        OnPropertyChanged(nameof(HasRearDraft));
        RefreshMappingControls();
    }
    private static ObservableCollection<RearButtonEditor> MakeRearEditors(bool ps5, RearButtonProfile profile, bool nintendo = false) =>
        [new("左背键 · GL", ps5, profile.Left, nintendo), new("右背键 · GR", ps5, profile.Right, nintendo),
         new("C 键", ps5, profile.C, nintendo)];
    private void TrackRearDraft(string mode)
    {
        foreach (var editor in rearEditors[mode]) editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(RearButtonEditor.ActionSummary)) return;
            if (!rearEditors[mode].Contains(editor)) return;
            bool changed = rearDirtyModes.Add(mode);
            if (RearEditingMode == mode)
            {
                if (RearSettingsStatus.Length != 0) RearSettingsStatus = "";
                if (changed) RefreshRearDraftStatus();
            }
        };
    }

    private void ApplyRearButtonSettings() => CommitLayout(null);

    private bool TryCaptureRearDraft(out RearButtonProfile profile, out bool incomplete)
    {
        profile = SavedRearProfile;
        // Save only the visible profile. Invalid drafts in another mode must
        // neither block this save nor silently replace that mode's live mapping.
        var bindings = new List<RearButtonBinding>();
        var saved = SavedRearProfile;
        RearButtonBinding[] previousBindings = [saved.Left, saved.Right, saved.C];
        incomplete = false;
        foreach (var editor in RearEditors)
        {
            if (!editor.TryBuild(out var binding, out string error))
            {
                SelectedRearEditor = editor;
                EditingExtra = true;
                RearSettingsStatus = RearEditingMode + " · " + error;
                return false;
            }
            if (!binding.Enabled && editor.IsSequence && binding.Steps.Length != editor.Steps.Count)
            {
                // Allow disabling immediately, but do not overwrite an intact macro with
                // a partial edit. Keep that edit in memory so the user can correct it.
                binding = previousBindings[bindings.Count] with { Enabled = false };
                incomplete = true;
            }
            bindings.Add(binding);
        }
        profile = new RearButtonProfile { Left = bindings[0], Right = bindings[1], C = bindings[2] }.Normalize();
        return true;
    }
}
