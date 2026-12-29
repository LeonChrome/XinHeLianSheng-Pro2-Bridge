using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Y700Switch2V60Viiper;

public sealed partial class MainViewModel
{
    private Pro2ManualCandidate? manualReconnectTarget;
    private string? manualReconnectAddress => manualReconnectTarget?.AddressText;
    private System.Collections.Generic.IReadOnlySet<string> PrimaryPreferredAddresses(Pro2ControllerSlot slot) =>
        string.IsNullOrWhiteSpace(manualReconnectAddress) ? PreferredAddressSetForSlot(slot) :
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { manualReconnectAddress };
    public async Task<bool> RunManualConnectionSessionAsync(Func<CancellationToken, Task<bool>> showDialog)
    {
        bool success = false;
        await RunExclusiveAsync("手动连接 Pro2", async token =>
        {
            if (PrimaryPhysical != null || !pro2Slots[0].IsBleInputSelected)
            { Status = "请先将手柄 1 改用 Pro2 无线连接。"; return; }
            bool resumePrimary = AutoReconnectEnabled;
            bool[] resumeSlots = pro2Slots.Select(slot => slot.AutoReconnectEnabled).ToArray();
            try
            {
                // A BLE manual scan must not pause USB/Classic reconnect guards.
                await StopPrimaryBleReconnectOnlyAsync();
                foreach (var slot in pro2Slots.Skip(1)) await slot.StopAutoReconnectAsync();
                AppendLog("[BLE_MANUAL] session_begin auto_reconnect_paused=true");
                success = await showDialog(token);
            }
            finally
            {
                // A sleeping or offline controller has no live source. Restore the guard
                // itself, without creating a virtual device or starting a second guard.
                if (!shuttingDown && !lifetimeCts.IsCancellationRequested)
                {
                    for (int i = 0; i < pro2Slots.Length; i++)
                    {
                        var slot = pro2Slots[i];
                        if (previewOnly && AutoSleepState(slot.Index).ResumeAddress.Length == 0) continue;
                        if (!slot.Enabled || !slot.IsBleInputSelected || slot.PhysicalInput != null ||
                            slot.AutoReconnectEnabled || (i == 0 && AutoReconnectEnabled)) continue;
                        if (i == 0 && resumePrimary) StartAutoReconnect();
                        else if (resumeSlots[i]) StartBleSlotGuard(slot);
                    }
                }
                AppendLog("[BLE_MANUAL] session_end connected=" + success);
                RaiseConnectionStateChanged();
            }
        }, isStartupAutomationOperation: true); // A cancelled scan must not cancel startup recovery.
        return success;
    }

    public async Task<System.Collections.Generic.IReadOnlyList<Pro2ManualCandidate>> ScanManualCandidatesAsync(
        IProgress<Pro2ManualCandidate> progress, CancellationToken token)
    {
        if (previewOnly) return [];
        await bleOperationGate.WaitAsync(token);
        try { return await inputSource.ScanManualAsync(new DirectProgress<string>(AppendLog), progress, token); }
        finally { bleOperationGate.Release(); }
    }

    public async Task<ManualConnectionResult> ConnectManualCandidateAsync(Pro2ManualCandidate candidate, CancellationToken token)
    {
        if (previewOnly) return new(false, "界面预览不连接蓝牙设备。");
        if (!candidate.IsValid) return new(false, "地址无效，请重新扫描。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        Status = "正在连接手动选择的地址：" + candidate.AddressText;
        InputStatus = Status;
        bool SelectedSourceLive() => inputSource.IsRunning &&
            string.Equals(inputSource.ConnectedAddress, candidate.AddressText, StringComparison.OrdinalIgnoreCase) &&
            inputSource.ConnectedAddressType == candidate.AddressType &&
            inputSource.TryGetLatest(out _, out TimeSpan age) && age.TotalMilliseconds < LostInputTimeoutMilliseconds;
        bool acquired = false;
        try
        {
            await bleOperationGate.WaitAsync(deadline.Token);
            acquired = true;
            var excluded = ConnectedPro2AddressesExcept(pro2Slots[0]);
            if (excluded.Contains(candidate.AddressText))
                return new(false, "此地址已被其他手柄通道占用。");
            bool sameLiveSource = SelectedSourceLive();
            if (!sameLiveSource) await inputSource.StopAsync();
            bool accepted = false;
            try
            {
                await inputSource.StartManualAsync(candidate, excluded, ResolveStickCalibration,
                    new DirectProgress<string>(AppendLog), deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (!SelectedSourceLive())
                    return new(false, "此地址未通过 Pro2 身份或真实 FD2 输入验证。请确认配对广播，或尝试其他候选。");
                accepted = true;
            }
            finally
            {
                // Cancellation can race a successful GATT open. Never let a restored
                // guard adopt an unconfirmed candidate in place of its previous pad.
                if (!accepted && !sameLiveSource && (inputSource.IsRunning || inputSource.IsTransportConnected))
                    await inputSource.StopAsync();
            }
            ClearSleepState(pro2Slots[0]);
            RememberConnectedAddress(pro2Slots[0]);
            ForgetDiscoveryChoice(1);
            manualReconnectTarget = candidate;
            startupAutomationPaused = false;
            if (startupAutomationWaitingForUsbip)
            {
                startupAutomationWaitingForUsbip = false;
                startupAutomationRan = true;
            }
            MarkStartupAutomationConnected("manual");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return new(false, "连接超时。请确认手柄仍在广播，然后重新扫描。");
        }
        finally
        {
            if (acquired) bleOperationGate.Release();
            InputStatus = inputSource.Status;
            pro2Slots[0].RefreshFromSource();
            RaiseConnectionStateChanged();
        }
        // Same output/calibration/rate policy as the main connection button; no second bridge implementation.
        try { await EnterGameAsync(token, allowAutomaticConnect: false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // A virtual-driver/setup failure is not a failed physical Bluetooth connection.
            enterGamePending = false;
            Status = "真实 Pro2 已连接；虚拟输出尚未启动：" + FirstLine(ex.Message);
            AppendLog("[BLE_MANUAL] physical_connected=true virtual_output_error=" + ex);
            StartAutoReconnect();
        }
        RaiseConnectionStateChanged();
        RefreshCompactTelemetry();
        return new(SelectedSourceLive(), Status);
    }
}
