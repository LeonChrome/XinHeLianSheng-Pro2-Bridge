using System.Reflection;
using Y700Switch2V60Viiper;

internal static class UltraSlotRegressionTests
{
    public static void Run(Action<bool,string> check)
    {
        var vm = new MainViewModel(previewOnly:true);
        try
        {
            var owner=vm.Pro2Slots[1];
            var peer=vm.Pro2Slots[2];
            var original=new NintendoHidDevice("fixture","test","usb-a",NintendoInputKind.Pro2Usb,64,64,"Pro2");
            var alternative=original with {PhysicalId="usb-b"};
            owner.SelectedInputKind=ControllerInputKind.Pro2Usb;
            owner.PhysicalInput=new NintendoPhysicalInputSource(original);
            var monitor=new TaskCompletionSource<bool>();
            owner.PhysicalReconnectTask=monitor.Task;
            owner.RefreshFromSource();
            check(owner.DisplayStatus.Contains("等待原手柄"),"reconnecting HID slot does not report a live controller");
            peer.LoadInputConfiguration(new(ControllerInputKind.Pro2Usb,"USB-A"));
            peer.UpdateDeviceChoices([original,alternative],vm.Pro2Slots);
            check(peer.PhysicalDeviceChoices.SequenceEqual([alternative]) && peer.SelectedPhysicalDevice==null &&
                peer.DeviceChoiceHint.Contains("手柄 2"),"unplugged HID awaiting reconnect belongs to the original slot, case-insensitive");
            check(peer.SelectedPhysicalId=="USB-A","a missing preferred HID is never silently replaced");
            owner.UpdateDeviceChoices([original],vm.Pro2Slots);
            check(owner.SelectedPhysicalDevice==original,"reservation never hides a slot's own device");
            monitor.SetResult(true);
            owner.RefreshFromSource();
            peer.UpdateDeviceChoices([alternative],vm.Pro2Slots);
            check(peer.DeviceChoiceHint.Contains("未找到") && peer.SelectedPhysicalDevice==null,
                "missing saved device is explained even if other controllers are available");
            peer.UpdateDeviceChoices([original,alternative],vm.Pro2Slots);
            check(peer.SelectedPhysicalDevice==original && peer.DeviceChoiceHint.Length==0,
                "explicit pause releases the reservation and the remembered identity is restored");
            peer.LastConnectionError="old";
            peer.SelectedPhysicalDevice=alternative;
            check(peer.LastConnectionError.Length==0,"a newly selected device does not inherit an unrelated error");
            peer.LoadInputConfiguration(new(ControllerInputKind.Pro2Ble));
            check(peer.SelectedPhysicalDevice==null && peer.PhysicalDeviceChoices.Count==0,
                "loading another transport clears stale HID selection and choices");
            int invalidations=0;
            peer.PropertyChanged+=(_,e)=>{if(e.PropertyName==nameof(Pro2ControllerSlot.InputChoiceHint))invalidations++;};
            for(int i=0;i<100;i++) peer.RefreshFromSource();
            check(invalidations==0,"steady telemetry does not rebind connection controls");
            peer.SelectedInputKind=ControllerInputKind.Pro1Bluetooth;
            check(invalidations>0,"a real transport change refreshes the selector immediately");
            owner.PhysicalInput=null;
            owner.VirtualDeviceRunning=true;
            vm.Running=true;
            var reconcile=typeof(MainViewModel).GetMethod("ReconcileSlotOutputs",BindingFlags.Instance|BindingFlags.NonPublic)!;
            reconcile.Invoke(vm,null);
            check(vm.Running && vm.MultiControllerSummary.Contains("输出就绪 0"),
                "a sibling keeps the app running, but its unconfirmed virtual output is not shown as ready");
            owner.VirtualDeviceRunning=false;
            reconcile.Invoke(vm,null);
            check(!vm.Running && vm.CanManageRuntime,"removing the last output releases runtime management");
        }
        finally { vm.ShutdownAsync().GetAwaiter().GetResult(); }
    }
}
