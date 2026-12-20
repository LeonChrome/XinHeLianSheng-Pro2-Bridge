using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Y700Switch2V60Viiper;

public sealed record LocalConnectionCheck(bool CanContinue, bool UsbipReady, string Message, string Details);

internal sealed record ViiperPortPair(int ApiPort, int UsbPort, string Source);

// Local play only. Never send a ping to an unknown listener to infer ownership.
// Recheck the pair immediately before launch. A successful probe does not reserve it.
public static class LocalConnectionPreflight
{
    public static Task<LocalConnectionCheck> CheckAsync(
        string host, string port, string? usbipPath, bool ownServerRunning, CancellationToken token)
    {
        return Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (!IsLocal(host)) return Evaluate(host, port, ownServerRunning, null, ProbePort);
            UsbipRuntime? client = null;
            UsbipProbeResult? driver = null;
            try
            {
                client = UsbipRuntimeLocator.Find(usbipPath ?? "");
                token.ThrowIfCancellationRequested();
                if (client != null)
                    driver = await UsbipRuntimeLocator.ProbeAsync(client, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                return new LocalConnectionCheck(false, false, "USBIP 检查出错。请在设置中重新选择 usbip.exe 后重试。",
                    "usbip=check_error detail=" + Compact(ex.Message));
            }
            token.ThrowIfCancellationRequested();
            var check = Evaluate(host, port, ownServerRunning, driver, ProbePort);
            return check with { Details = check.Details + (client == null ? "" :
                " source=" + client.Source + " exe=\"" + client.ExePath + "\"") };
        }, token);
    }

    // Separating observations from the decision lets tests replay busy and denied
    // ports without binding sockets, launching usbip or needing any hardware.
    public static LocalConnectionCheck Evaluate(string host, string port, bool ownServerRunning,
        UsbipProbeResult? driver, Func<int, SocketError> probe)
    {
        if (!int.TryParse(port, out int api) || api is < 1 or > 65535)
            return new(false, driver?.Ready == true, "VIIPER 端口无效。请使用 1 到 65535 的端口后重试。",
                "api_port=invalid");
        if (!IsLocal(host))
        {
            string name = (host ?? "").Trim();
            if (Uri.CheckHostName(name) == UriHostNameType.Unknown ||
                (IPAddress.TryParse(name, out var ip) && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))))
                return new(false, false, "VIIPER 地址无效。本机连接请使用 127.0.0.1。", "address=invalid");
            return new(true, false, "当前使用远端 VIIPER，连接时将检查服务响应。",
                "remote=" + name + ":" + api + " local_usbip=skipped");
        }

        var notes = new List<string>();
        var detail = new List<string> { "ip=127.0.0.1", "api_requested=" + api };
        bool ready = driver?.Ready == true;
        if (driver == null)
        {
            notes.Add("未找到 usbip.exe。请在设置中选择已有程序，或手动安装 USBIP 后重试。");
            detail.Add("usbip=not_found installation=unknown");
        }
        else if (!ready)
        {
            notes.Add("USBIP 查询失败。请确认设置中的程序路径和驱动状态，按安装器提示操作后重试。");
            detail.Add("usbip=probe_failed detail=\"" + Compact(driver.Detail) + "\"");
        }
        else
        {
            detail.Add("usbip=port_query_ok");
        }

        bool usable = ownServerRunning;
        if (ownServerRunning)
        {
            // Another slot may already be using both ports. The owning process
            // and protocol are checked again by StartLocalViiperServerAsync.
            detail.Add("server=owned bind_probe=skipped");
            if (ready) notes.Add("USBIP 查询通过。连接时将复用本助手的本机服务。");
        }
        else
        {
            string? firstIssue = null;
            foreach (var pair in BuildViiperPortCandidates(api))
            {
                var a = probe(pair.ApiPort);
                var b = probe(pair.UsbPort);
                detail.Add($"api={pair.ApiPort}/{a} usb={pair.UsbPort}/{b}");
                if (a != SocketError.Success || b != SocketError.Success)
                {
                    firstIssue ??= a != SocketError.Success
                        ? DescribePort(pair.ApiPort, a) : DescribePort(pair.UsbPort, b);
                    continue;
                }
                usable = true;
                if (firstIssue != null)
                    notes.Add(firstIssue + $"。连接时可改用本机备用端口 {pair.ApiPort}/{pair.UsbPort}。");
                else if (ready)
                    notes.Add($"USBIP 查询通过 · 127.0.0.1 · 本机端口 {pair.ApiPort}/{pair.UsbPort} 可用");
                break;
            }
            if (!usable)
                notes.Add(firstIssue + "。备用端口也未通过检查，请检查本机端口和访问权限后重试。");
        }
        return new(ready && usable, ready, string.Join(" ", notes), string.Join(" ", detail));
    }

    private static string Compact(string text)
    {
        string line = text.Replace('\r',' ').Replace('\n',' ').Replace('"','\'');
        return line.Length > 300 ? line[..300] : line;
    }

    public static bool IsLocal(string? host)
    {
        string name = host?.Trim() ?? "";
        return name.Length == 0 || name.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(name, out var address) && IPAddress.IsLoopback(address));
    }

    internal static int DeriveUsbPort(int api) => api == 1 ? 2 : api - 1;

    internal static IReadOnlyList<ViiperPortPair> BuildViiperPortCandidates(int requested)
    {
        var candidates = new List<ViiperPortPair>();
        void Add(int api, string source)
        {
            if (api is >= 1 and <= 65535 && !candidates.Any(p => p.ApiPort == api))
                candidates.Add(new(api, DeriveUsbPort(api), source));
        }
        Add(requested, "requested");
        if (requested != 3242)
        {
            Add(requested + 100, "requested_plus_100");
            Add(requested + 200, "requested_plus_200");
            Add(requested + 1000, "requested_plus_1000");
        }
        for (int i = 1; i <= 5; i++) Add(32242 + 1000 * i, "fallback_" + i);
        return candidates;
    }

    internal static SocketError ProbePort(int port)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            return SocketError.Success;
        }
        catch (SocketException e)
        {
            // Windows can report AccessDenied for an existing exclusive listener,
            // but also for an excluded port. Avoid guessing which one occurred.
            if (e.SocketErrorCode == SocketError.AccessDenied)
            {
                try
                {
                    if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x =>
                        x.Port == port && (x.Address.Equals(IPAddress.Loopback) || x.Address.Equals(IPAddress.Any))))
                        return SocketError.AddressAlreadyInUse;
                }
                catch (Exception) { /* Retain the original socket error. */ }
            }
            return e.SocketErrorCode;
        }
        catch (Exception) { return SocketError.SocketError; }
    }

    internal static string DescribePort(int port, SocketError result) => result switch
    {
        SocketError.AddressAlreadyInUse => $"本机端口 {port} 已占用",
        SocketError.AccessDenied => $"本机端口 {port} 拒绝绑定，可能受系统保留或权限限制",
        SocketError.AddressNotAvailable => "无法绑定本机地址 127.0.0.1",
        _ => $"本机端口 {port} 检查失败（{result}）"
    };

    public static bool IsViiperPing(string response)
    {
        try
        {
            using var doc = JsonDocument.Parse(response);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("server", out var name) &&
                   name.ValueKind == JsonValueKind.String && name.GetString() == "VIIPER";
        }
        catch (JsonException) { return false; }
    }

    // No read/write handles or vendor commands until the user actually connects.
    // PID attribution cannot be inferred from a sharing violation alone.
    public static string CheckDevice(NintendoHidDevice device)
    {
        if (NintendoPhysicalInputSource.InUse(device.PhysicalId))
            return "这只手柄已由本助手打开。切换槽位前请先断开原槽位。";
        if (device.Kind == NintendoInputKind.Pro1Bluetooth) return "";
        if (device.Kind == NintendoInputKind.Pro2Usb)
        {
            try
            {
                if (!Pro2UsbCommands.MatchingInterfaces(device).Any())
                    return Pro2UsbCommands.MissingInterfaceAdvice;
            }
            catch (Exception)
            {
                return "未能核对 Pro2 USB 命令接口，连接时将重试。";
            }
        }
        return SteamAdvice();
    }

    internal static string SteamAdvice()
    {
        return SteamRunning()
            ? "Steam 正在运行，尚未确认是否占用。若有线连接失败，请退出 Steam 后重试，连接成功后再打开。"
            : "建议先连接手柄，成功后再打开 Steam。";
    }

    internal static bool SteamRunning()
    {
        try
        {
            var processes = Process.GetProcessesByName("steam");
            foreach (var p in processes) p.Dispose();
            return processes.Length != 0;
        }
        catch (Exception) { return false; }
    }

    public static string DeviceFailure(NintendoInputKind kind, string stage, int code, bool steamRunning)
    {
        bool wired = kind != NintendoInputKind.Pro1Bluetooth;
        string reopen = wired
            ? "请检查 USB 数据线并重新插拔，再扫描连接。"
            : "请唤醒手柄，确认 Windows 蓝牙中已连接后重试。";
        string blocked = wired && steamRunning
            ? "Steam 正在运行，可能占用了接口。请先退出 Steam 后重试，连接成功后再打开。"
            : "请检查其他手柄工具和设备访问权限后重试。";
        string reason = code switch
        {
            5 => "系统拒绝访问，可能是权限限制或接口占用。" + blocked,
            32 or 33 => "接口共享冲突，尚未确认占用程序。" + blocked,
            2 or 3 or 433 or 1167 => "设备接口不可达。" + reopen,
            _ => "请检查设备状态后重试。" + reopen
        };
        return $"{stage}失败（Win32 {code}）。" + reason;
    }
}
