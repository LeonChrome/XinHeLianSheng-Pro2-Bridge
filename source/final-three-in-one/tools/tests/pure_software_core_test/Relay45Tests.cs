using System.Net.Sockets;
using Y700Switch2V60Viiper;

internal static class Relay45Tests
{
    public static void Run(Action<bool,string> check)
    {
        // Pure policy fixtures. Do not inspect the local driver store, open a
        // radio, create a UDP endpoint or launch a helper during the tests.
        var tx = new WirelessRelayRadio(@"USB\VID_0BDA&PID_0852\A","Realtek","BTHUSB",true,true)
            { Container=new Guid("22d4c384-6fa5-4a91-926d-fc62ea030fe9") };
        var win = tx with { Service="WinUSB" };
        var rx = new WirelessRelayRadio(@"USB\VID_8087&PID_0033\B","Intel","BTHUSB",false,false);
        var actions = new WirelessRelayRadio(@"USB\VID_10D7&PID_B012\C","Actions","WinUSB",true,false);
        var hci = rx with {Service="WinUSB",BluetoothUsbClass=true};
        var restored = tx with { DriverVersion = "1.0" };
        string receipt = System.Text.Json.JsonSerializer.Serialize(new { success = true,
            after = new {instance = tx.InstanceId, service = tx.Service, version = restored.DriverVersion} });
        check(WirelessRelayPreflight.MatchesRestoreReceipt(restored,receipt), "verified restore matches PnP and receipt");
        foreach (var mismatch in new[]{restored with {InstanceId = rx.InstanceId},restored with {ProblemCode=43},
            restored with {DriverVersion="2.0"}, restored with {Service="WinUSB"}})
            check(!WirelessRelayPreflight.MatchesRestoreReceipt(mismatch,receipt),"other or failed adapters never clear a pending restore");
        foreach(var invalid in new[]{"{", "[]", "{}", receipt.Replace("true","false")})
            check(!WirelessRelayPreflight.MatchesRestoreReceipt(restored,invalid),"missing or negative receipt remains unconfirmed");
        var usb=ControllerInputKind.Pro2Usb;
        var ble=ControllerInputKind.Pro2Ble;
        var bt=ControllerInputKind.Pro1Bluetooth;
        RelayReadiness Evaluate(WirelessRelayRadio selected,ControllerInputKind kind,WirelessPadMode mode,
            bool sw=false,params WirelessRelayRadio[] others) =>
            WirelessRelayPreflight.Check(kind,mode,sw,selected,[selected,..others]);
        check(Evaluate(tx,usb,WirelessPadMode.Pro1,true) is {Allowed:true,Prepare:true},"Switch relay requires preparation for system Realtek");
        check(Evaluate(win,usb,WirelessPadMode.Pro1,true) is {Allowed:true,Prepare:false},"ready transmitter does not change drivers");
        check(Evaluate(hci,usb,WirelessPadMode.Pro1,true).Allowed && !Evaluate(hci,usb,WirelessPadMode.Ps5).Allowed,"generic WinUSB HCI only allowed for dedicated Switch transport");
        check(Evaluate(actions,usb,WirelessPadMode.Pro1,true).Code=="switch_unsupported","known unsupported Switch transmitter blocked");
        check(Evaluate(actions,usb,WirelessPadMode.Pro1).Allowed,"ordinary Pro1 remains available for non-Switch receivers");
        check(Evaluate(tx,usb,WirelessPadMode.Pro1).Code=="pro1_winusb","ordinary Pro1 requires already prepared transmitter");
        check(Evaluate(tx,ble,WirelessPadMode.Pro1,true,rx).Code=="switch_route","upstream Switch never borrows wireless input");
        check(Evaluate(tx,usb,WirelessPadMode.Xbox,true).Code=="switch_route","Switch is Pro1 only");
        check(!Evaluate(tx with {InstanceId=@"USB\VID_0BDA&PID_0852\*"},usb,WirelessPadMode.Xbox).Allowed,"no wildcard radio");
        check(Evaluate(tx with {ProblemCode=22},usb,WirelessPadMode.Xbox).Code=="disabled","disabled radio is not silently enabled");
        check(Evaluate(tx with {StatusKnown=false},usb,WirelessPadMode.Ps5).Code=="unknown","unknown status fails closed");
        check(!Evaluate(win with {ProblemCode=43},usb,WirelessPadMode.Xbox).Allowed,"faulty WinUSB does not trigger a driver change");
        check(Evaluate(tx with {ProblemCode=43},usb,WirelessPadMode.Xbox).Prepare,"guarded recovery requires consent");
        check(Evaluate(tx,ble,WirelessPadMode.Xbox).Code=="no_receiver","one Windows radio cannot do both jobs");
        check(Evaluate(tx,ble,WirelessPadMode.Xbox,false,tx with {InstanceId=tx.InstanceId.ToLowerInvariant()}).Code=="no_receiver","case changes are not a second radio");
        check(Evaluate(win,ble,WirelessPadMode.Ps5,false,rx with {Container=tx.Container}).Code=="no_receiver","two interfaces in one radio do not count twice");
        check(!Evaluate(win,ble,WirelessPadMode.Ps5,false,rx with {Powered=false}).Allowed,"powered-off receiver rejected");
        check(!Evaluate(win,ble,WirelessPadMode.Ps5,false,rx with {BleCentral=false}).Allowed,"Pro2 needs BLE central");
        check(!Evaluate(win,bt,WirelessPadMode.Ps5,false,rx with {Classic=false}).Allowed,"Pro1 needs Classic");
        check(Evaluate(win,bt,WirelessPadMode.Ps5,false,rx with {BleCentral=false,Classic=true}).Allowed,"Pro1 Classic independent from BLE capability");
        check(Evaluate(win,ble,WirelessPadMode.Ps5,false,rx with {Service="ibtusb",WindowsInterface=true,BleCentral=true}).Allowed,"Windows-managed vendor driver recognized");
        check(!Evaluate(win,ble,WirelessPadMode.Ps5,false,rx with {Service="ibtusb"}).Allowed,"unknown service without a Windows interface not inferred");
        check(!Evaluate(win,bt,WirelessPadMode.Ps5,false,actions with {WindowsInterface=true}).Allowed,"WinUSB transmitter never counted as a receiver");
        check(WirelessRelayPreflight.SameInstance(tx,win),"same instance survives controlled binding");
        check(!WirelessRelayPreflight.SameInstance(tx,win with {Container=Guid.NewGuid()}),"physical replacement rejected");
        check(WirelessRelayPreflight.Check(usb,WirelessPadMode.Xbox,false,tx,[rx]).Code=="missing","no automatic replacement after unplug");
        check(WirelessRelayPreflight.InterfaceInstance(@"\\?\USB#VID_8087&PID_0033#B#{1234}")==rx.InstanceId,"WinRT radio mapped to exact PnP instance");
        string text=WirelessRelayPreflight.Confirmation(tx,ble);
        check(text.Contains(tx.InstanceId) && text.Contains("断开") && text.Contains("另一只") && text.Contains("恢复"),"consent names affected device, interruption, separate receiver and recovery");
        string failed=WirelessRelayPreflight.UdpFailure(new SocketException((int)SocketError.AddressAlreadyInUse));
        check(failed.Contains("127.0.0.1")&&failed.Contains("UDP")&&failed.Contains("重试"),"loopback failures are actionable and separate from Bluetooth");
    }
}
