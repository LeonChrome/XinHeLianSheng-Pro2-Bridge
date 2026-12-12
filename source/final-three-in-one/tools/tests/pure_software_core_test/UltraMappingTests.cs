using Y700Switch2V60Viiper;

internal static class UltraMappingTests
{
    public static void Run(Action<bool,string> check)
    {
        var vm = new MainViewModel(previewOnly: true);
        try
        {
            check(vm.FaceEditingMode == ViiperVirtualMode.Pro2, "Mapping editor opens on the default output identity");
            foreach (var option in Pro2SlotModes.Options)
            {
                vm.FaceEditingMode = option.Mode;
                check(vm.FaceMappingNotice.Length == 0 && !vm.HasFaceDraft, "No warning on a complete face map " + option.Label);
                vm.FaceRows[1].Target = GamepadButtons.North;
                check(vm.HasFaceDraft && vm.FaceMappingNotice.Contains("X、A 共用 " + vm.FaceRows[0].TargetSymbol),
                    "Shared mapping is visible " + option.Label);
                vm.FaceRows[3].Target = GamepadButtons.None;
                check(vm.FaceMappingNotice.Contains("Y 已停用") && vm.FaceRows[3].TargetSymbol == "—",
                    "Disabled face button indicated " + option.Label);
                vm.SaveFaceMappingCommand.Execute(null);
                check(!vm.HasFaceDraft && vm.FaceMappingNotice.Length != 0, "Deliberate duplicate can be saved " + option.Label);
                vm.ResetFaceMappingCommand.Execute(null);
                check(vm.HasFaceDraft && vm.FaceMappingNotice.Length == 0, "Position reset previews without applying " + option.Label);
                vm.DiscardFaceDraftCommand.Execute(null);
                check(!vm.HasFaceDraft && vm.SelectedFacePreset == FaceLayoutPreset.Custom &&
                      vm.FaceRows[1].Target == GamepadButtons.North && vm.FaceRows[3].Target == GamepadButtons.None,
                    "Revert restores saved custom map " + option.Label);
            }
            vm.RearEditingMode = "Xbox";
            vm.RearEditors[1].Delay = "404";
            vm.RearEditingMode = "PS5";
            var c = vm.RearEditors[2];
            c.Enabled = true;
            vm.SelectedRearIndex = 0;
            vm.ApplyRearButtonsCommand.Execute(null);
            check(vm.SelectedRearIndex == 2 && c.ValidationHint.Length > 0 && vm.HasRearDraft, "Invalid editor is selected on save");
            c.TouchAction = Ps5TouchGesture.CircleClockwise;
            c.Duration = "410";
            foreach (string speed in new[] { "slow", "normal", "fast" })
            {
                c.RepeatPresetCommand.Execute(speed);
                check(c.ValidationHint == "" && c.TryBuild(out var binding, out _) && binding.PressMs == 410 &&
                      binding.GapMs == (speed == "slow" ? 160 : speed == "normal" ? 80 : 40),
                    "Repeat preset preserves valid gesture duration " + speed);
            }
            c.Duration = "70";
            c.RepeatPresetCommand.Execute("fast");
            check(c.TryBuild(out var repaired, out _) && repaired.PressMs == Ps5TouchGestures.DefaultDurationMs,
                "Short gesture duration repaired by repeat preset");
            c.Action = "顺序按键";
            c.AddStepCommand.Execute(null);
            c.AddStepCommand.Execute(null);
            c.Steps[1].First = GamepadButtons.None;
            c.Steps[1].TouchAction = Ps5TouchGesture.SwipeUp;
            c.Enabled = false;
            check(c.TryBuild(out var disabled, out _) && !disabled.Enabled && disabled.Steps.Length == 2,
                "Disabled sequence preserves validated steps");
            vm.ApplyRearButtonsCommand.Execute(null);
            vm.ResetRearButtonsCommand.Execute(null);
            vm.DiscardRearDraftCommand.Execute(null);
            var reloaded = vm.SelectedRearEditor;
            check(!vm.HasRearDraft && !reloaded.Enabled && reloaded.Steps.Count == 2 &&
                  reloaded.Steps[1].TouchAction == Ps5TouchGesture.SwipeUp, "Disabled profile reload preserves step gestures");
            reloaded.Enabled = true;
            reloaded.Steps[1].Delay = "-5";
            check(reloaded.ValidationHint.Contains("第 3 步"), "Invalid step identified by displayed number");
            reloaded.Enabled = false;
            vm.ApplyRearButtonsCommand.Execute(null);
            check(vm.HasRearDraft && vm.RearSettingsStatus.Contains("停用"), "Disabled malformed sequence retains unsaved edit");
            vm.DiscardRearDraftCommand.Execute(null);
            check(!vm.SelectedRearEditor.Enabled && vm.SelectedRearEditor.Steps.Count == 2 &&
                  vm.SelectedRearEditor.Steps[1].Delay == "100", "Invalid incomplete edit cannot replace saved steps");
            vm.RearEditingMode = "Xbox";
            check(vm.HasRearDraft && vm.RearEditors[1].Delay == "404", "Other mode draft survived profile reset and revert");
        }
        finally { vm.ShutdownAsync().GetAwaiter().GetResult(); }
    }
}
