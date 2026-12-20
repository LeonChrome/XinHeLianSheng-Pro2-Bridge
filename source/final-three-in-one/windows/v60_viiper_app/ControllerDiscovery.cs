using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace Y700Switch2V60Viiper;

// A discovery result is an observation from this scan, never a saved address.
// An advertisement is only a candidate until the existing GATT + FD2 checks pass.
public sealed class ControllerObservation : INotifyPropertyChanged
{
    public NintendoHidDevice? Hid { get; }
    public Pro2ManualCandidate? Ble { get; }
    public ControllerInputKind Kind => Hid != null ? ControllerInputConfiguration.FromPhysical(Hid.Kind) : ControllerInputKind.Pro2Ble;
    public ControllerInputOption Option => ControllerInputConfiguration.Options.Single(o => o.Kind == Kind);
    public string Key => Hid != null ? "HID/" + Hid.PhysicalId : "BLE/" + Ble!.AddressText;
    public string Label => Hid?.SelectionLabel ?? "Pro2 候选 · 蓝牙";
    public string Detail => Hid != null ? (Hid.IsPro1 && Hid.Kind == NintendoInputKind.Pro1Bluetooth
        ? "Windows 已识别蓝牙 HID，连接时验证输入" : "已发现 USB 手柄，连接时验证访问权限")
        : Ble!.AddressText + "  ·  " + Ble.Signal + "  ·  " + Ble.Evidence + "，待验证";
    public string Hint => Hid?.PhysicalId ?? Ble!.DisplayName + " · " + Ble.AddressDetail;
    public string DeviceAdvice { get; }
    public ControllerObservation(NintendoHidDevice hid, string advice = "") { Hid = hid; DeviceAdvice = advice; }
    public ControllerObservation(Pro2ManualCandidate ble) { Ble = ble; DeviceAdvice = ""; }
    private bool selected;
    public bool Selected
    {
        get => selected;
        set { if (selected == value) return; selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record ControllerScanResult(IReadOnlyList<ControllerObservation> Devices, string Note);
public static class ControllerDiscovery
{
    public static bool HasMatch(ControllerInputConfiguration[]? inputs, string[]? addresses) =>
        ControllerInputConfiguration.Normalize(inputs).Any(c => !string.IsNullOrWhiteSpace(c.PhysicalId)) ||
        V60UserSettings.NormalizeAddressSlots(addresses).Any(a => BleDiagnosticTargetResolver.TryParsePublicAddress(a, out _));

    public static bool Plausible(Pro2ManualCandidate candidate)
    {
        if (!candidate.IsValid || candidate.Score < 30) return false;
        string name = candidate.Name ?? "";
        if (name.Contains("Joy-Con", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("JoyCon", StringComparison.OrdinalIgnoreCase)) return false;
        // A generic "switch" in a lamp's name is not evidence of a controller.
        return candidate.NintendoManufacturer || candidate.Score >= 80 ||
            name.Contains("Pro Controller", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Pro2", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Pro 2", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<ControllerScanResult> ScanAsync(
        Func<bool,CancellationToken,Task<IReadOnlyList<NintendoHidDevice>>> readHid,
        Func<Action<string>,CancellationToken,Task<IReadOnlyList<Pro2ManualCandidate>>> readBle,
        Action<string> stage, CancellationToken token, Func<NintendoHidDevice,string>? advice = null)
    {
        List<ControllerObservation> rows = new();
        List<string> notes = new();
        void Report(string note) { if (!string.IsNullOrWhiteSpace(note)) notes.Add(note); }
        foreach (bool wireless in new[] {false,true})
        {
            token.ThrowIfCancellationRequested();
            stage(wireless ? "正在查找蓝牙手柄" : "正在查找 USB 手柄");
            try
            {
                var devices = await readHid(wireless, token);
                foreach (var d in devices.Where(d => (d.Kind == NintendoInputKind.Pro1Bluetooth) == wireless &&
                    !string.IsNullOrWhiteSpace(d.PhysicalId)))
                {
                    token.ThrowIfCancellationRequested();
                    string hint = "";
                    if (advice != null)
                    {
                        try { hint = await Task.Run(() => advice(d),token).WaitAsync(TimeSpan.FromSeconds(2),token); }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception) { hint = "接口预检未完成，连接时将重试。"; }
                    }
                    rows.Add(new(d, hint));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                Report((wireless ? "Pro1 蓝牙" : "USB") + " 枚举失败（0x" + e.HResult.ToString("X8") + "），请重新扫描。");
            }
        }
        token.ThrowIfCancellationRequested();
        try
        {
            var found = await readBle(Report, token);
            foreach (var candidate in Pro2ManualCandidate.Sort(found.Where(Plausible))) rows.Add(new(candidate));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) { Report("蓝牙扫描失败（0x" + e.HResult.ToString("X8") + "），请检查系统蓝牙和访问权限后重试。"); }
        token.ThrowIfCancellationRequested();
        var result = rows.DistinctBy(r => r.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        if (result.Length == 1) result[0].Selected = true;
        return new(result, string.Join(" ", notes.Distinct()));
    }
}

public sealed partial class Pro2BleInputSource
{
    internal async Task<IReadOnlyList<Pro2ManualCandidate>> DiscoverForSetupAsync(
        IProgress<string> log, Action<string> note, CancellationToken token)
    {
        // Adapter information is advisory. A failed capability query alone must
        // not block a working watcher (including machines with multiple radios).
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(token).WaitAsync(TimeSpan.FromSeconds(2), token);
            if (adapter == null) note("Windows 未返回默认蓝牙适配器。请检查设备管理器和蓝牙开关。");
            else if (!adapter.IsLowEnergySupported || !adapter.IsCentralRoleSupported)
                note("默认适配器未报告 BLE 中央能力，可改用 USB 或检查其他适配器。");
            else
            {
                var radio = await adapter.GetRadioAsync().AsTask(token).WaitAsync(TimeSpan.FromSeconds(2), token);
                if (radio?.State == Windows.Devices.Radios.RadioState.Off) note("默认蓝牙已关闭。请开启蓝牙后重新扫描。");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) { log.Report("[DISCOVERY] adapter_probe=" + e.GetType().Name); }
        var errors = new List<string>();
        int advertisements = 0;
        var found = await ScanCandidatesCoreAsync(log, TimeSpan.FromSeconds(5), BluetoothLEScanningMode.Active,
            "setup_active", token, scanFailure:errors.Add, observedCount:n => advertisements += n);
        if (!found.Any(c => ControllerDiscovery.Plausible(ToManualCandidate(c))))
            found.AddRange(await ScanCandidatesCoreAsync(log, TimeSpan.FromSeconds(3), BluetoothLEScanningMode.Passive,
                "setup_passive", token, scanFailure:errors.Add, observedCount:n => advertisements += n));
        token.ThrowIfCancellationRequested();
        if (errors.Count > 0) note("蓝牙扫描未全部完成（" + string.Join("、",errors.Distinct()) + "）。请检查蓝牙开关和权限，再重新扫描。");
        else if (advertisements > 0 && !found.Any(c => ControllerDiscovery.Plausible(ToManualCandidate(c))))
            note("已收到附近广播，未识别到 Pro2。请按住手柄配对键，等灯滚动后重新扫描。");
        else if (advertisements == 0) note("未收到蓝牙广播。请确认蓝牙已开启，手柄进入配对状态后重新扫描。");
        return found.Select(ToManualCandidate).ToArray();
    }
}
