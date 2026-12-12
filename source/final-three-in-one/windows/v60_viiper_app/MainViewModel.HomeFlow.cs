using System.Windows.Input;
using System.Windows.Media;

namespace Y700Switch2V60Viiper;

public sealed partial class MainViewModel
{
    private bool dualRadioExpanded;
    private ICommand? selectHomeStep;
    public bool HomeUsb => pro2Slots[0].SelectedInputKind is ControllerInputKind.Pro1Usb or ControllerInputKind.Pro2Usb;
    public bool HomeWireless => !HomeUsb;
    public bool HomePro2 => pro2Slots[0].SelectedInputKind is ControllerInputKind.Pro2Usb or ControllerInputKind.Pro2Ble;
    public bool HomePro1 => !HomePro2;
    public ImageSource HomePro1Artwork => ControllerConnectionArtwork.For(ControllerInputKind.Pro1Usb);
    public bool HomeOfferRelay => HomeUsb || IsBluetoothOutput || dualRadioExpanded;
    public bool HomeDualToggleVisible => HomeWireless && IsLocalOutput && WirelessRelayRuntime.IsAvailable;
    public string HomeDualLabel => dualRadioExpanded ? "收起" : "双蓝牙";
    public string HomeRelayLabel => HomeUsb ? "蓝牙转发" : "双蓝牙转发";
    public string HomeDestinationHint => IsBluetoothOutput ? "切回本机将停止转发" :
        Running ? "切换到转发会先停止本机输出" : HomeUsb ? "通过蓝牙将手柄发给另一台设备" : "一只蓝牙接收手柄，另一只发给外部设备";
    public ICommand SelectHomeStepCommand => selectHomeStep ??= new RelayCommand(parameter =>
    {
        var primary = pro2Slots[0];
        if (!CanOperate || !primary.CanChangeConnection) return;
        var action = parameter as string;
        if (action == "dual")
        {
            if (!HomeDualToggleVisible) return;
            dualRadioExpanded = !dualRadioExpanded;
            NotifyHomeFlow();
            return;
        }
        if (action is not ("usb" or "wireless" or "pro1" or "pro2")) return;
        bool usb = action == "usb" || action != "wireless" && HomeUsb;
        bool pro2 = action == "pro2" || action != "pro1" && HomePro2;
        var next = (usb, pro2) switch
        {
            (true,true) => ControllerInputKind.Pro2Usb, (true,false) => ControllerInputKind.Pro1Usb,
            (false,true) => ControllerInputKind.Pro2Ble, _ => ControllerInputKind.Pro1Bluetooth
        };
        if (primary.SelectedInputKind == next) return;
        bool returnToPC = HomeUsb && !usb && IsBluetoothOutput && !HasWirelessOutput;
        primary.SelectedInputKind = next;
        // An idle wired forwarding choice is not consent to a two-radio session.
        // Leave a running transmitter alone until the user changes destination explicitly.
        if (returnToPC) SelectOutputDestinationCommand.Execute("local");
    });

    private void NotifyHomeFlow()
    {
        if (HomeUsb || IsBluetoothOutput) dualRadioExpanded = false;
        foreach (var name in new[] {nameof(HomeUsb),nameof(HomeWireless),nameof(HomePro1),nameof(HomePro2),
            nameof(HomeDualToggleVisible),nameof(HomeOfferRelay),nameof(HomeDualLabel),nameof(HomeRelayLabel),nameof(HomeDestinationHint)})
            OnPropertyChanged(name);
    }
}
