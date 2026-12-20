using System.Net.Sockets;
using Y700Switch2V60Viiper;

internal static class Local45Tests
{
    public static void Run(Action<bool,string> check)
    {
        var good = new UsbipProbeResult(true, "ok");
        static SocketError NeverProbe(int _) => throw new InvalidOperationException("No bind expected");
        static SocketError Free(int _) => SocketError.Success;
        foreach (string host in new[] { "127.0.0.1", "localhost", " ::1 ", "", "LOCALHOST" })
        {
            var ok = LocalConnectionPreflight.Evaluate(host, "3242", false, good, Free);
            check(ok.CanContinue && ok.UsbipReady && ok.Message.Contains("3242/3241"),
                "local aliases probe the embedded IPv4 endpoint " + host);
            var owned = LocalConnectionPreflight.Evaluate(host, "3242", true, good, NeverProbe);
            check(owned.CanContinue && owned.Details.Contains("server=owned") && !owned.Message.Contains("占用"),
                "another slot reuses the owned service without probing occupied ports " + host);
        }
        foreach (string port in new[] { "0", "-1", "65536", "abc", "" })
            check(!LocalConnectionPreflight.Evaluate("127.0.0.1", port, false, good, NeverProbe).CanContinue,
                "invalid port rejected before socket probe " + port);
        foreach (string host in new[] { "0.0.0.0", "::", "http://localhost:3242" })
            check(!LocalConnectionPreflight.Evaluate(host,"3242",false,null,NeverProbe).CanContinue,
                "wildcard or URL rejected as destination " + host);
        var remote = LocalConnectionPreflight.Evaluate("192.0.2.33","3242",false,null,NeverProbe);
        check(remote.CanContinue && !remote.UsbipReady && remote.Message.Contains("远端"),
            "remote server checked on connection only");
        var missing = LocalConnectionPreflight.Evaluate("127.0.0.1","3242",false,null,Free);
        check(!missing.CanContinue && !missing.UsbipReady && missing.Message.Contains("未找到") &&
            !missing.Message.Contains("未安装"), "missing locator cannot prove installation state");
        var failed = LocalConnectionPreflight.Evaluate("127.0.0.1","3242",false,
            new UsbipProbeResult(false, "error\ncode=5"), Free);
        check(!failed.CanContinue && failed.Details.Contains("code=5") && !failed.Details.Contains('\n') &&
            !failed.Message.Contains("未安装"), "a failed driver query does not imply a missing driver");
        foreach (int busy in new[] { 3241, 3242 })
        {
            var alternate = LocalConnectionPreflight.Evaluate("localhost","3242",false,good,
                p => p == busy ? SocketError.AddressAlreadyInUse : SocketError.Success);
            check(alternate.CanContinue && alternate.Message.Contains(busy.ToString()) &&
                alternate.Message.Contains("33242/33241"), "blocked API or USB uses alternate pair " + busy);
        }
        var reserved = LocalConnectionPreflight.Evaluate("localhost","3242",false,good,_ => SocketError.AccessDenied);
        check(!reserved.CanContinue && reserved.UsbipReady && reserved.Message.Contains("拒绝绑定") &&
            !reserved.Message.Contains("已占用"), "denied port is not necessarily occupied");
        var invalidIp = LocalConnectionPreflight.Evaluate("localhost","3242",false,good,_ => SocketError.AddressNotAvailable);
        check(!invalidIp.CanContinue && invalidIp.Message.Contains("127.0.0.1"), "loopback unavailable is distinct from port conflict");
        foreach (string number in new[] {"1","33242","65535"})
        {
            var ports = new HashSet<int>();
            var no = LocalConnectionPreflight.Evaluate("localhost",number,false,good,p =>
            {
                check(p is > 0 and <= 65535 && ports.Add(p), "candidate port in range, checked only once");
                return SocketError.AddressAlreadyInUse;
            });
            check(!no.CanContinue && ports.Count >= 10 && ports.Count <= 18, "bounded fallback checks both ports");
        }
        check(LocalConnectionPreflight.IsViiperPing("{ \"server\" : \"VIIPER\", \"version\" : \"1.0\" }"),
            "expected server reply");
        foreach (string response in new[] { "", "[]", "{}", "not JSON", "{\"server\":42}", "{\"server\":\"other\"}" })
            check(!LocalConnectionPreflight.IsViiperPing(response), "unknown listeners never validate as VIIPER");

        string locked = LocalConnectionPreflight.DeviceFailure(NintendoInputKind.Pro2Usb, "HID", 32, true);
        string denied = LocalConnectionPreflight.DeviceFailure(NintendoInputKind.Pro2Usb, "HID", 5, false);
        string outOfRange = LocalConnectionPreflight.DeviceFailure(NintendoInputKind.Pro2Usb, "HID", 1167, true);
        string bt = LocalConnectionPreflight.DeviceFailure(NintendoInputKind.Pro1Bluetooth, "HID", 32, true);
        check(locked.Contains("共享冲突") && locked.Contains("可能") && locked.Contains("成功后再打开") &&
              !locked.Contains("被 Steam 占用"), "Steam is circumstantial evidence only");
        check(denied.Contains("拒绝访问") && !denied.Contains("Steam"), "no Steam speculation when not running");
        check(!outOfRange.Contains("Steam") && outOfRange.Contains("数据线"), "unplug has its own recovery");
        check(!bt.Contains("Steam") && !bt.Contains("数据线"), "wired instructions never leak into Bluetooth");
        const string dump = """
          Port 01: Nintendo VID_057E
            -> usbip://192.0.2.33:3241/379-1
            Remote bus/dev 379/1
          Port 02: Nintendo VID_057E
            -> usbip://localhost.example:3241/379-1
          Port 03: Nintendo VID_057E
            -> usbip://127.0.0.1:33241/379-1
          Port 04: Nintendo VID_057E
            -> usbip://localhost:3241/379-10
          Port 05: Nintendo VID_057E
            -> usbip://127.0.0.1:3241/379-1
          Port 06: Nintendo VID_057E
            -> usbip://localhost:3241/379-1
          Port 07: Nintendo VID_057E
            -> usbip://[::1]:3241/379-1
          Port 08: Nintendo VID_057E
            -> usbip://localhost:3241/legacy
            Remote bus/dev 0379/0001
          """;
        check(ControllerEnumerationDiagnostics.FindUsbipPortsForRemoteDevice(dump, 3241, 379, "1")
            .SequenceEqual(new[]{5,6,7,8}), "scope cleanup to loopback, server port and bus/device");
        check(ControllerEnumerationDiagnostics.FindUsbipPortsForRemoteDevice(dump, 33241, 379, "1")
            .SequenceEqual(new[]{3}), "different local server's ports remain untouched");
    }
}
