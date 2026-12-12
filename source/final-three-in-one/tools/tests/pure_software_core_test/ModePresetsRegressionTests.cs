using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Y700Switch2V60Viiper;

internal static class ModePresetsRegressionTests
{
    private static V60UserSettings Settings(MainViewModel vm) =>
        (V60UserSettings)typeof(MainViewModel).GetField("userSettings",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(vm)!;
    public static void Run(Action<bool,string> check)
    {
        var legacy = JsonSerializer.Deserialize<V60UserSettings>("""{"RumbleMultiplier":0.7,"RearButtons":{"Pro1":{"C":{"Enabled":true,"Buttons":4}}}}""")!;
        legacy.InitializePresets();
        check(legacy.RumblePresets.Count==4 && legacy.RumblePresets.Values.All(b=>b.Current.Value==new RumbleTuning(70)), "import global gain for all output modes");
        check(legacy.MappingPresets["pro1"].Current.Value.Extra.C.Enabled && !legacy.MappingPresets["pro2"].Current.Value.Extra.C.Enabled,"old C binding scoped to Pro1");
        var vm = new MainViewModel(previewOnly:true);
        try
        {
            var settings = Settings(vm);
            var modeList = Pro2SlotModes.Options;
            for (int i=0; i<4; i++) vm.Pro2Slots[i].SelectedMode = modeList[i].Mode;
            for (int i=0; i<4; i++)
            {
                var option=modeList[i];
                vm.RumblePicker.Mode = option.Mode;
                check(vm.RumblePicker.Edit(PresetAction.Copy,"竞速"),"same name permitted in separate banks");
                vm.RumblePercent=91+i; vm.LeftStrength=27+i; vm.RightStrength=133+i;
                check(vm.RumblePicker.Edit(PresetAction.Rename,"竞速 1") && !vm.RumblePicker.Edit(PresetAction.Rename,"默认"), "unique names enforced");
                check(vm.RumblePicker.Current=="竞速 1" && vm.RumblePercentText==(91+i)+"%", "rename preserves precise gain");
                vm.MappingPicker.Mode=option.Mode;
                check(vm.FaceEditingMode==option.Mode && vm.RearEditingMode==(i==0?"Pro2":option.Label),"shared face and GL/GR/C mode");
                var button=vm.FaceRows.First(r=>r.Source==GamepadButtons.L1);
                button.Target=GamepadButtons.North;
                var c=vm.RearEditors[2];
                c.Buttons.First(b=>b.Key==GamepadButtons.R1).Selected=true;
                c.Enabled=true;
                check(vm.HasLayoutDraft && !vm.MappingPicker.CanSwitch && vm.MappingPicker.Edit(PresetAction.Copy,"动作"),"save both drafts to new profile");
                check(!vm.HasLayoutDraft && settings.FaceButtons.ForMode(option.Mode).L1==GamepadButtons.North && settings.RearButtons.ForMode(option.Mode)!.C.Enabled,"ordinary/C commit as one");
                vm.MappingPicker.Current="默认";
                check(!vm.RearEditors[2].Enabled && button.Target==GamepadButtons.L1, "load previous preset together");
                vm.MappingPicker.Current="动作";
                check(vm.RearEditors[2].Enabled && button.Target==GamepadButtons.North, "reload combined changes");
                check(vm.MappingPicker.Edit(PresetAction.Rename,"动作类") && !vm.MappingPicker.Edit(PresetAction.Copy,"  "),"rename & reject invalid name");
            }
            for(int i=0;i<4;i++)
            {
                var source=vm.Pro2Slots[i].InputSource;
                check(source.RumbleProfile==new RumbleGainProfile((91+i)/100d,(27+i)/100d,(133+i)/100d),"independent live profile "+i);
            }
            vm.Pro2Slots[0].SelectedMode=ViiperVirtualMode.Pro1;
            check(vm.RumblePicker.Mode==ViiperVirtualMode.Pro1 && vm.MappingPicker.Mode==ViiperVirtualMode.Pro1 &&
                vm.RumblePercentText=="92%" && vm.LeftStrength==28 && vm.RightStrength==134 && vm.MappingPicker.Current=="动作类","home selection recalls BOTH presets");
            var restored = JsonSerializer.Deserialize<V60UserSettings>(JsonSerializer.Serialize(settings))!;
            restored.InitializePresets();
            foreach(var item in modeList)
            {
                var maps=restored.MappingPresets[item.Key];
                check(maps.Entries.Length==2 && maps.Current.Name=="动作类" && maps.Current.Value.Extra.C.Enabled &&
                    maps.Current.Value.Keys.L1==GamepadButtons.North && restored.RumblePresets[item.Key].Current.Name=="竞速 1","relaunch saved bank "+item.Key);
            }
            vm.FaceRows[0].Target=GamepadButtons.None;
            vm.MappingPicker.Current="默认";
            check(vm.HasFaceDraft && vm.MappingPicker.Current=="动作类","unsaved mapping blocks accidental preset change");
            vm.DiscardLayoutCommand.Execute(null);
            check(vm.MappingPicker.Edit(PresetAction.Delete,"") && !vm.MappingPicker.Edit(PresetAction.Delete,"") && vm.MappingPicker.Current=="默认","last preset cannot be deleted");
            vm.RumblePicker.Current="默认";
            check(vm.Pro2Slots[0].InputSource.RumbleProfile.IsUnity && vm.Pro2Slots[1].InputSource.RumbleProfile.IsUnity &&
                !vm.Pro2Slots[2].InputSource.RumbleProfile.IsUnity, "active preset applied to matching output slots only");
            var state=GamepadState.Neutral();
            state.Buttons=GamepadButtons.Aux | GamepadButtons.PaddleLeft;
            var mapper=new RearButtonMapper();
            mapper.Apply(GamepadState.Neutral(),ViiperVirtualMode.Pro2,restored.RearButtons,1);
            var mapped=mapper.Apply(state,ViiperVirtualMode.Pro2,restored.RearButtons,2);
            check(mapped.Buttons==(GamepadButtons.R1|GamepadButtons.PaddleLeft),"GL passthrough while C remapped in native mode");
            var buttons=new FaceButtonMapper();
            var prev=restored.FaceButtons.ForMode(ViiperVirtualMode.Pro2);
            state.Buttons=GamepadButtons.L1;
            check(buttons.Apply(state,prev).Buttons==GamepadButtons.North,"active layout");
            check(buttons.Apply(state,new FaceButtonProfile()).Buttons==0,"held changed source does not trigger new mapping");
            buttons.Apply(GamepadState.Neutral(),new FaceButtonProfile());
            check(buttons.Apply(state,new FaceButtonProfile()).Buttons==GamepadButtons.L1,"released key rearms");
        }
        finally { vm.ShutdownAsync().GetAwaiter().GetResult(); }
    }

    public static void Ui(PresetStrip strip, MainViewModel vm, Action<bool,string> check, Action pump)
    {
        var modes=(ComboBox)strip.FindName("ModeBox");
        var names=(ComboBox)strip.FindName("PresetBox");
        void Click(string name)
        {
            var button=(Button)strip.FindName(name);
            check(button.IsVisible && button.IsEnabled,"visible preset control "+name);
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); pump();
        }
        void Edit(string action,string value)
        {
            Click(action);
            ((TextBox)strip.FindName("NewName")).Text=value;
            Click("ConfirmButton");
        }
        var root = Window.GetWindow(strip);
        foreach(var name in new[]{"MainGain","LeftGain","RightGain"})
        {
            var slider=(Slider)root.FindName(name);
            Slider.IncreaseSmall.Execute(null,slider); pump();
            check(slider.Value==101 && vm.RumblePercentText==(name=="MainGain"?"101%":"100%") &&
                vm.LeftStrength==(name=="LeftGain"?101:100) && vm.RightStrength==(name=="RightGain"?101:100), "one percent precision on "+name);
            Slider.DecreaseSmall.Execute(null,slider); pump();
        }
        modes.SetCurrentValue(Selector.SelectedValueProperty,ViiperVirtualMode.DualSenseLike); pump();
        check(vm.RumblePicker.Mode==ViiperVirtualMode.DualSenseLike && vm.Pro2Slots[0].SelectedMode==ViiperVirtualMode.Pro2, "editor target does not change game output");
        Edit("Copy","演示");
        vm.LeftStrength=67; vm.RightStrength=83; pump();
        Edit("Rename","轻柔");
        check((string?)names.SelectedItem=="轻柔" && vm.RumblePicker.Current=="轻柔","actual rename through WPF");
        names.SetCurrentValue(Selector.SelectedItemProperty,"默认"); pump();
        check(vm.LeftStrength==100 && vm.RightStrength==100 && vm.RumblePicker.Current=="默认","WPF preset recall");
        names.SetCurrentValue(Selector.SelectedItemProperty,"轻柔"); pump();
        check(vm.LeftStrength==67 && vm.RightStrength==83,"new preset selected by name");
        Click("Delete"); Click("ConfirmButton");
        check(vm.RumblePicker.Current=="默认" && names.Items.Count==1 && !vm.RumblePicker.CanDelete,"WPF preset deletion");
        modes.SetCurrentValue(Selector.SelectedValueProperty,ViiperVirtualMode.Pro2); pump();
    }
}
