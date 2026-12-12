using System.Text.Json;
using Y700Switch2V60Viiper;

internal static class FullButtonMappingTests
{
    public static void Run(Action<bool, string> check)
    {
        var keys = FaceButtonProfile.Sources;
        check(keys.Distinct().Count() == 18 && keys.Aggregate((a, b) => a | b) == FaceButtonMapper.StandardMask,
            "All 18 physical standard buttons appear once, excluding GL/GR/C");
        const GamepadButtons rear = GamepadButtons.PaddleLeft | GamepadButtons.PaddleRight | GamepadButtons.Aux;
        foreach (var mode in Pro2SlotModes.Options.Select(option => option.Mode))
        {
            var identity = FaceButtonProfile.ForPreset(FaceLayoutPreset.Position, mode);
            var wireProfile = mode switch
            {
                ViiperVirtualMode.Pro2 => ViiperDeviceProfile.Pro2,
                ViiperVirtualMode.Pro1 => ViiperDeviceProfile.Pro1,
                ViiperVirtualMode.DualSenseLike => ViiperDeviceProfile.DualSenseLike,
                _ => ViiperDeviceProfile.Xbox
            };
            foreach (var source in keys)
            foreach (var target in keys.Append(GamepadButtons.None))
            {
                var expected = mode == ViiperVirtualMode.Xbox && target == GamepadButtons.Capture
                    ? GamepadButtons.None : target;
                var profile = identity.WithTarget(source, target).Normalize(mode);
                var raw = Frame(source | rear);
                var mapped = new FaceButtonMapper().Apply(raw, profile);
                var reference = Frame(expected | rear);
                check(mapped.Buttons == reference.Buttons && mapped.L2 == reference.L2 && mapped.R2 == reference.R2 &&
                      mapped.Lx == 1630 && mapped.GyroZ == 367 && mapped.SourceTimestampTicks == 876 &&
                      mapped.MotionTimestampUs == 321 && raw.Buttons == (source | rear),
                    $"{mode} {source} -> {target} maps once and preserves telemetry, motion and rear input");
                check(VirtualPadPackets.FromGamepad(wireProfile, mapped)
                        .SequenceEqual(VirtualPadPackets.FromGamepad(wireProfile, reference)),
                    $"{mode} {source} -> {target} reaches the USB report with correct digital and analog triggers");
                if (mode != ViiperVirtualMode.Pro2)
                    check(RadioBytes(mode, mapped).SequenceEqual(RadioBytes(mode, reference)),
                        $"{mode} {source} -> {target} matches the Bluetooth relay report including Xbox guide");
            }
            var saved = identity with { Home = GamepadButtons.South, DPadLeft = GamepadButtons.Start, L2 = GamepadButtons.RightStick };
            var config = new FaceButtonConfiguration().WithMode(mode, saved);
            var loaded = JsonSerializer.Deserialize<FaceButtonConfiguration>(JsonSerializer.Serialize(config))!.Normalize();
            check(loaded.ForMode(mode).SameMapping(saved) && Pro2SlotModes.Options.Where(o => o.Mode != mode)
                .All(o => loaded.ForMode(o.Mode).SameMapping(FaceButtonProfile.ForPreset(FaceLayoutPreset.Position, o.Mode))),
                "All standard buttons persist per output identity " + mode);
        }
        var legacy = JsonSerializer.Deserialize<FaceButtonConfiguration>("""{"Pro1":{"North":1,"South":8},"Xbox":{"East":4}}""")!.Normalize();
        check(legacy.Pro1.North == GamepadButtons.South && legacy.Pro1.South == GamepadButtons.North &&
              legacy.Pro1.Capture == GamepadButtons.Capture && legacy.Pro1.LeftStick == GamepadButtons.LeftStick &&
              legacy.Xbox.East == GamepadButtons.West && legacy.Xbox.Capture == GamepadButtons.None &&
              legacy.Xbox.Home == GamepadButtons.Home, "Old four-key JSON retains all previous supported controls");
        var invalid = new FaceButtonProfile { L1 = GamepadButtons.PaddleLeft, Start = GamepadButtons.East | GamepadButtons.West }.Normalize();
        check(invalid.L1 == GamepadButtons.None && invalid.Start == GamepadButtons.None, "Invalid targets cannot inject rear events or macros");

        var swap = new FaceButtonProfile { L2 = GamepadButtons.Home, Home = GamepadButtons.L2 };
        var engine = new FaceButtonMapper();
        var held = Frame(GamepadButtons.Home | GamepadButtons.R2);
        var normal = new FaceButtonProfile();
        check(ReferenceEquals(engine.Apply(held, normal), held), "Default profile passes frames without allocation");
        var changed = engine.Apply(held, swap);
        check(changed.Buttons == GamepadButtons.R2 && changed.R2 == GamepadState.TriggerMax && changed.L2 == 0,
            "Hot apply releases only held changed controls, preserving unrelated triggers");
        check(engine.Apply(held, swap).Buttons == GamepadButtons.R2, "A held source cannot rearm the new binding");
        engine.Apply(Frame(GamepadButtons.None), swap);
        check(engine.Apply(held, swap).Buttons == (GamepadButtons.L2 | GamepadButtons.R2), "Release then press re-arms the new target");
        check(engine.Apply(Frame(GamepadButtons.L2), swap).Buttons == GamepadButtons.Home, "Swap has no chained remapping");
        var opposing = new FaceButtonProfile { L1 = GamepadButtons.DPadDown, R1 = GamepadButtons.DPadRight };
        var neutralized = new FaceButtonMapper().Apply(Frame(GamepadButtons.L1 | GamepadButtons.DPadUp | GamepadButtons.R1 | rear), opposing);
        check(neutralized.Buttons == (rear | GamepadButtons.DPadRight), "Opposite directions neutralize without removing perpendicular or rear buttons");
        var many = new FaceButtonProfile { L1 = GamepadButtons.Start, R1 = GamepadButtons.Start };
        var shared = new FaceButtonMapper();
        check(shared.Apply(Frame(GamepadButtons.L1 | GamepadButtons.R1), many).Buttons == GamepadButtons.Start &&
              shared.Apply(Frame(GamepadButtons.R1), many).Buttons == GamepadButtons.Start &&
              shared.Apply(Frame(GamepadButtons.None), many).Buttons == 0, "Shared targets release on the last source only");
        var rearMapper = new RearButtonMapper();
        var rearConfig = new RearButtonConfiguration
        {
            Pro1 = new() { Left = new() { Enabled = true, Buttons = GamepadButtons.L2 } }
        };
        rearMapper.Apply(new(), ViiperVirtualMode.Pro1, rearConfig, 0);
        var afterRear = rearMapper.Apply(new FaceButtonMapper().Apply(Frame(GamepadButtons.PaddleLeft), swap),
            ViiperVirtualMode.Pro1, rearConfig, 1);
        check(afterRear.Buttons == GamepadButtons.L2 && afterRear.L2 == GamepadState.TriggerMax,
            "Rear output uses virtual keys directly, without being translated twice");

        var vm = new MainViewModel(previewOnly: true);
        try
        {
            vm.FaceEditingMode = ViiperVirtualMode.Xbox;
            check(vm.FaceRows.Count == 18 && vm.FaceGroups.SelectMany(g => g.Rows).SequenceEqual(vm.FaceRows) &&
                  vm.FaceRows.All(row => row.Choices.All(choice => choice.Button != GamepadButtons.Capture)),
                "Every Xbox row omits unsupported Capture as output");
            var capture = vm.FaceRows.Single(row => row.Source == GamepadButtons.Capture);
            capture.Target = GamepadButtons.Back;
            vm.SelectedFacePreset = FaceLayoutPreset.NintendoNames;
            check(vm.TryCaptureFaceDraft(out var draft, out _) && draft.Capture == GamepadButtons.Back &&
                draft.North == GamepadButtons.West, "ABXY preset does not overwrite other button assignments");
            vm.ResetFaceMappingCommand.Execute(null);
            check(capture.Target == GamepadButtons.None && vm.FaceMappingNotice == "", "Reset restores supported defaults without spurious Xbox warning");
            vm.RestoreFaceDraft(draft);
            check(vm.HasFaceDraft && vm.CaptureFaceDraft().SameMapping(draft), "Draft can be restored from a named layout");
            vm.AcceptFaceDraft();
            check(!vm.HasFaceDraft, "Accept clears only dirty state");
        }
        finally { vm.ShutdownAsync().GetAwaiter().GetResult(); }
    }

    private static byte[] RadioBytes(ViiperVirtualMode mode, GamepadState state)
    {
        if (mode == ViiperVirtualMode.Pro1)
            return new WirelessPro1Protocol(new byte[6]).BuildRelaySnapshot(state, 3000, 1000);
        var protocol = new WirelessControllerProtocol(WirelessPadModes.FromVirtual(mode));
        var packet = protocol.BuildInput(state, 3000);
        return protocol.AuxiliaryInput is { } aux ? [..packet, ..aux] : packet;
    }

    private static GamepadState Frame(GamepadButtons buttons) => new()
    {
        Buttons = buttons,
        L2 = (buttons & GamepadButtons.L2) != 0 ? GamepadState.TriggerMax : (ushort)0,
        R2 = (buttons & GamepadButtons.R2) != 0 ? GamepadState.TriggerMax : (ushort)0,
        Lx = 1630, GyroZ = 367, GyroValid = true, SourceTimestampTicks = 876, MotionTimestampUs = 321
    };
}
