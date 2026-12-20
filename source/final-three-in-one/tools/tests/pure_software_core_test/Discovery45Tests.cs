using Windows.Devices.Bluetooth;
using Y700Switch2V60Viiper;

internal static class Discovery45Tests
{
    static NintendoHidDevice Hid(string id,NintendoInputKind kind) => new("path-"+id, "instance-"+id, id,kind,64,64,"Nintendo");
    static Pro2ManualCandidate Ble(ulong address,short rssi=-45) =>
        new(address,BluetoothAddressType.Public,"",rssi,true,30);

    public static async Task Run(Action<bool,string> check)
    {
        check(!ControllerDiscovery.HasMatch(null,null),"empty setup discovers");
        check(!ControllerDiscovery.HasMatch([new(ControllerInputKind.Pro2Usb,"  ")],["invalid"]),"empty preferences are not matches");
        check(ControllerDiscovery.HasMatch([new(ControllerInputKind.Pro1Usb,"USB-test")],null),"remembered USB keeps normal home");
        check(ControllerDiscovery.HasMatch(null,["12:34:56:78:90:AB"]),"remembered BLE keeps normal home");
        List<string> stages = new();
        var result = await ControllerDiscovery.ScanAsync((wireless,_) =>
        {
            stages.Add(wireless ? "classic" : "usb");
            return Task.FromResult<IReadOnlyList<NintendoHidDevice>>([
                Hid("usb-a",NintendoInputKind.Pro2Usb), Hid("USB-a",NintendoInputKind.Pro2Usb),
                Hid("classic-a",NintendoInputKind.Pro1Bluetooth)]);
        },(_,_) =>
        {
            stages.Add("ble");
            return Task.FromResult<IReadOnlyList<Pro2ManualCandidate>>([Ble(1),Ble(1,-35),
                Ble(0),Ble(3) with {Name="Joy-Con (R)"},Ble(4) with {Name="Smart Switch",NintendoManufacturer=false,Score=40},
                Ble(5) with {Name="Unknown",NintendoManufacturer=false,Score=0}]);
        },_=>{},default);
        check(stages.SequenceEqual(["usb","classic","ble"]), "transport discovery is sequential");
        check(result.Devices.Count==3 && result.Devices.Last().Ble?.Rssi==-35 && result.Devices.All(r=>!r.Selected),
            "dedupe real identities, retain strongest candidate, no multi-selection by default");
        check(result.Devices[0].Kind==ControllerInputKind.Pro2Usb && result.Devices[1].Kind==ControllerInputKind.Pro1Bluetooth,
            "USB then paired classic HID");
        var partial=await ControllerDiscovery.ScanAsync((bt,_)=>bt?throw new UnauthorizedAccessException():
            Task.FromResult<IReadOnlyList<NintendoHidDevice>>([Hid("usb-a",NintendoInputKind.Pro1Usb)]),
            (_,_)=>throw new TimeoutException(),_=>{},default);
        check(partial.Devices.Single().Selected && partial.Note.Contains("Pro1") && partial.Note.Contains("蓝牙扫描"),
            "a failed BT pass does not discard the only USB result");
        var hintFailure=await ControllerDiscovery.ScanAsync((bt,_)=>Task.FromResult<IReadOnlyList<NintendoHidDevice>>(
            bt ? [] : [Hid("usb-b",NintendoInputKind.Pro2Usb)]),(_,_)=>Task.FromResult<IReadOnlyList<Pro2ManualCandidate>>([]),
            _=>{},default,_=>throw new UnauthorizedAccessException());
        check(hintFailure.Devices.Single().Selected && hintFailure.Devices[0].DeviceAdvice.Contains("预检未完成"),
            "optional preflight cannot remove a detected device");
        check(!ControllerDiscovery.HasMatch(null,["00:00:00:00:00:00","FF:FF:FF:FF:FF:FF"]), "invalid addresses never suppress setup");
        var empty=await ControllerDiscovery.ScanAsync((_,_)=>Task.FromResult<IReadOnlyList<NintendoHidDevice>>([]),
            (note,_)=>{note("蓝牙已关闭"); return Task.FromResult<IReadOnlyList<Pro2ManualCandidate>>([]);},_=>{},default);
        check(empty.Devices.Count==0 && empty.Note=="蓝牙已关闭","empty retry clears stale list and keeps radio error");
        using var cts=new CancellationTokenSource();
        bool started=false;
        try
        {
            await ControllerDiscovery.ScanAsync((_,_)=>{cts.Cancel();return Task.FromResult<IReadOnlyList<NintendoHidDevice>>([]);},
                (_,_)=>{started=true;throw new Exception();},_=>{},cts.Token);
            check(false,"scan should be canceled");
        }
        catch(OperationCanceledException){check(!started,"cancel USB pass prevents BLE scan");}
    }

    public static void CheckUi(MainViewModel vm,Action<bool,string> check,Action pump,Action save)
    {
        var rows = new ControllerObservation[]{new(Hid("USB-01",NintendoInputKind.Pro2Usb)),
            new(Hid("Classic-02",NintendoInputKind.Pro1Bluetooth)),new(Ble(0x112233445566))};
        vm.PreviewDiscovery(new(rows,""));
        pump();
        check(vm.DiscoveryOpen && !vm.ShowConnectionHome && !vm.CanAcceptDiscovery,"first screen asks for a controller, not transport");
        rows[0].Selected=rows[2].Selected=true;
        pump();
        check(vm.CanAcceptDiscovery && vm.DiscoveryCount==2,"one or multiple detected controllers selectable");
        save();
        vm.CloseDiscoveryCommand.Execute(null);pump();
        check(!vm.DiscoveryOpen && vm.Pro2Slots[0].IsBleInputSelected,"manual mode leaves current inputs intact");
        vm.PreviewDiscovery(new(Enumerable.Range(1,5).Select(i=>new ControllerObservation(Ble((ulong)i)){Selected=true}).ToArray(),""));
        check(!vm.CanAcceptDiscovery,"five selected exceeds four slots");
        vm.PreviewDiscovery(new(rows,""));
        vm.AcceptDiscoveryCommand.Execute(null);pump();
        check(vm.ShowConnectionHome && vm.Pro2Slots[0].SelectedPhysicalId=="USB-01" &&
            vm.Pro2Slots[1].IsBleInputSelected && vm.Pro2Slots[1].Enabled && !vm.Pro2Slots[2].Enabled &&
            vm.DiscoveryStartLabel.Contains("2") && vm.DiscoverySummary.Contains("11:22:33:44:55:66"),"only selected USB and BLE assigned to slots");
        vm.PreviewDiscovery(new([new ControllerObservation(Ble(0x112233445577)){Selected=true}],""));
        vm.AcceptDiscoveryCommand.Execute(null);pump();
        check(vm.Pro2Slots[0].IsBleInputSelected && !vm.Pro2Slots[1].Enabled,"single selection replaces previous group");
    }
}
