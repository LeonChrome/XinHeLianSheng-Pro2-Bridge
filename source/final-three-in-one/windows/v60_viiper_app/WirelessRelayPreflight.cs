using System.IO;
using System.Text.Json;
using System.Net.Sockets;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace Y700Switch2V60Viiper;

public sealed record RelayReadiness(string Code, string Advice, bool Prepare = false)
{
    public bool Allowed => Code is "ready" or "prepare";
}

/// <summary>Only reads local PnP and Windows radio state. No GATT, pairing or driver operations.</summary>
public static class WirelessRelayPreflight
{
    private static readonly Guid MachineContainer = new("00000000-0000-0000-ffff-ffffffffffff");

    private static bool HasContainer(Guid value) => value != Guid.Empty && value != MachineContainer;

    public static bool SameInstance(WirelessRelayRadio a, WirelessRelayRadio b) =>
        a.InstanceId.Equals(b.InstanceId, StringComparison.OrdinalIgnoreCase) &&
        (!HasContainer(a.Container) || a.Container == b.Container);

    public static bool CanReceive(ControllerInputKind kind, WirelessRelayRadio tx, WirelessRelayRadio other)
    {
        if (!other.SystemBluetoothReady || string.IsNullOrWhiteSpace(other.InstanceId) ||
            tx.InstanceId.Equals(other.InstanceId, StringComparison.OrdinalIgnoreCase) ||
            HasContainer(tx.Container) && tx.Container == other.Container) return false;
        return kind switch
        {
            ControllerInputKind.Pro2Ble => other.BleCentral != false,
            ControllerInputKind.Pro1Bluetooth => other.Classic != false,
            _ => false
        };
    }

    public static RelayReadiness Check(ControllerInputKind kind, WirelessPadMode mode, bool useSwitch,
        WirelessRelayRadio tx, IReadOnlyList<WirelessRelayRadio> radios)
    {
        if (!radios.Any(r => SameInstance(tx,r)))
            return new("missing","未找到原发射器。插回设备后刷新，或重新选择。");
        if (!WirelessRelayEnvironment.IsSupportedUsbInstance(tx.InstanceId))
            return new("unsupported_id","此设备没有可用的 USB 发射接口。请选择兼容的 USB 蓝牙发射器。");
        if (!tx.StatusKnown) return new("unknown","未读取到发射器状态。请刷新，仍失败时检查设备管理器。");
        if (tx.ProblemCode == 22) return new("disabled","发射器已禁用（代码 22）。如需使用，请在设备管理器中启用后刷新。");
        if (!tx.Healthy && !tx.CanPrepare)
            return new("pnp_error",tx.DeviceStatus+"。请检查所选设备的驱动和连接后刷新。");
        bool wireless = kind is ControllerInputKind.Pro2Ble or ControllerInputKind.Pro1Bluetooth;
        if (useSwitch && (wireless || mode != WirelessPadMode.Pro1))
            return new("switch_route","一代 Switch 模式需 USB 有线输入与 Pro1 输出。");
        bool prepare = useSwitch ? !tx.SwitchReady : !tx.Ready;
        if (useSwitch && prepare && !tx.SwitchCanPrepare)
            return new("switch_unsupported",tx.SwitchHint);
        if (!useSwitch && mode == WirelessPadMode.Pro1 && prepare)
            return new("pro1_winusb","Pro1 需要已就绪的 WinUSB 发射器。连接一代 Switch 时可改用 USB 输入并开启「一代 Switch 模式」。");
        if (prepare && !tx.CanPrepare)
            return new("unsupported",tx.SelectionHint+"请更换兼容发射器，或切回本机电脑。");
        if (wireless && !radios.Any(r => CanReceive(kind,tx,r)))
        {
            var receiver = kind == ControllerInputKind.Pro2Ble ? "BLE 中央" : "经典蓝牙";
            return new("no_receiver","未检测到另一只可用的 Windows "+receiver+"适配器。请开启接收端蓝牙后刷新，或改用 USB 输入。");
        }
        return prepare
            ? new("prepare","需授权临时切换所选适配器的驱动，使用它的蓝牙设备会断开。停止后自动尝试恢复。",true)
            : new("ready","发射器已就绪，沿用现有 WinUSB 驱动。");
    }

    public static string Confirmation(WirelessRelayRadio tx, ControllerInputKind kind) =>
        "仅临时切换以下发射器的驱动，是否继续？\n\n"+tx.Name+"\n"+tx.InstanceId+"\n"+
        "当前驱动 "+tx.Service+" "+tx.DriverVersion+" · "+tx.DeviceStatus+"\n\n"+
        (kind is ControllerInputKind.Pro1Bluetooth or ControllerInputKind.Pro2Ble
            ? "无线输入需要另一只 Windows 蓝牙适配器。"
            : "USB 输入只需一只发射器。")+
        "此适配器上的蓝牙键鼠、耳机和其他连接会断开。请先准备其他操作方式。\n\n"+
        "助手将先备份，再临时切换到 WinUSB。遇到代码 10 或 43 时可能重启该设备。停止或失败后会尝试恢复原驱动，失败时可从本次备份手动恢复。";

    public static string InterfaceInstance(string id)
    {
        if (id.StartsWith(@"\\?\",StringComparison.Ordinal)) id=id[4..];
        int suffix=id.IndexOf("#{",StringComparison.Ordinal);
        return (suffix<0?id:id[..suffix]).Replace('#','\\');
    }

    public static async Task<IReadOnlyList<WirelessRelayRadio>> SnapshotAsync(bool includeReceivers,
        Action<string> log, CancellationToken token)
    {
        var found = (await Task.Run(WirelessRelayEnvironment.EnumerateForSelection,token).ConfigureAwait(false)).ToArray();
        if (!includeReceivers || found.Length<2) return found;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var adapters=await DeviceInformation.FindAllAsync(BluetoothAdapter.GetDeviceSelector())
                .AsTask(timeout.Token).ConfigureAwait(false);
            foreach(var info in adapters)
            {
                string id=InterfaceInstance(info.Id);
                int index=Array.FindIndex(found,r=>r.InstanceId.Equals(id,StringComparison.OrdinalIgnoreCase));
                if(index<0) continue;
                try
                {
                    var adapter=await BluetoothAdapter.FromIdAsync(info.Id).AsTask(timeout.Token).ConfigureAwait(false);
                    if(adapter==null) continue;
                    found[index]=found[index] with { WindowsInterface=true,
                        BleCentral=adapter.IsLowEnergySupported && adapter.IsCentralRoleSupported,
                        Classic=adapter.IsClassicSupported };
                    var radio=await adapter.GetRadioAsync().AsTask(timeout.Token).ConfigureAwait(false);
                    if(radio!=null && radio.State!=RadioState.Unknown)
                        found[index]=found[index] with { Powered=radio.State==RadioState.On };
                }
                catch(Exception e) when(!timeout.IsCancellationRequested)
                { log("[RELAY_RX_PROBE] instance="+id+" capabilities=unknown error="+e.GetType().Name); }
            }
        }
        catch(Exception e) when(!token.IsCancellationRequested)
        {
            // A missing WinRT property doesn't invalidate a started BTHUSB node.
            log("[RELAY_RX_PROBE] using_pnp_only=true error="+e.GetType().Name);
        }
        token.ThrowIfCancellationRequested();
        return found;
    }

    // This is the same per-instance mutex held by RadioDriver.ps1 during a
    // temporary loan and its restore. A WinUSB node can still be in transition.
    public static void EnsureNotLeased(string instance)
    {
        string id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(instance.ToUpperInvariant())));
        try
        {
            if (!Mutex.TryOpenExisting(@"Local\PRO2RadioDriver_"+id,out var guard)) return;
            using (guard)
            {
                bool acquired;
                try { acquired = guard.WaitOne(0); }
                catch(AbandonedMutexException){ acquired=true; }
                if (!acquired) throw new IOException("此发射器仍由驱动管理程序占用。请等待上次转发恢复完成，刷新后重试。");
                guard.ReleaseMutex();
            }
        }
        catch (UnauthorizedAccessException e)
        {
            throw new IOException("无法确认此发射器的驱动切换是否结束。请先确认上次转发已停止，再刷新重试。",e);
        }
    }

    public static bool RestoreConfirmed(WirelessRelayRadio tx, string folder)
    {
        try { return MatchesRestoreReceipt(tx, File.ReadAllText(Path.Combine(folder,"restore-result.json"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static bool MatchesRestoreReceipt(WirelessRelayRadio tx, string json)
    {
        if (!tx.Healthy || !tx.Service.Equals("BTHUSB",StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return root.TryGetProperty("success",out var ok) && ok.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("after",out var after) &&
                after.TryGetProperty("instance",out var id) && tx.InstanceId.Equals(id.GetString(),StringComparison.OrdinalIgnoreCase) &&
                after.TryGetProperty("service",out var service) && tx.Service.Equals(service.GetString(),StringComparison.OrdinalIgnoreCase) &&
                after.TryGetProperty("version",out var version) && tx.DriverVersion.Length > 0 &&
                tx.DriverVersion.Equals(version.GetString(),StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
    }

    public static string UdpFailure(SocketException error) =>
        $"本机 127.0.0.1 动态 UDP 端口绑定失败（{error.SocketErrorCode} / {error.NativeErrorCode}）。"+
        (error.SocketErrorCode==SocketError.AddressAlreadyInUse
            ? "请稍后重试以重新分配端口。"
            : "可能受系统策略或端口资源限制。检查本机回环通信后重试。");
}
