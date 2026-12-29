using System.Diagnostics;
using Windows.Devices.Bluetooth.Advertisement;

namespace Y700Switch2V60Viiper;

// v2.5 auto sleep + any-button wake. The virtual pad stays attached (neutral) while the
// controller sleeps, so games do not see an unplug.
public sealed partial class MainViewModel
{
    private static readonly int[] AutoSleepMinuteChoices = [5, 10, 15, 20, 30, 60];
    private static readonly TimeSpan WakePairingRetryInterval = TimeSpan.FromMinutes(2);
    private readonly Dictionary<int, AutoSleepSlotState> autoSleepStates = new();

    private sealed class AutoSleepSlotState
    {
        public bool Sleeping;
        // Reconstructed from the saved slot on startup. A remembered address
        // alone does not prove the controller is asleep or registered to this PC.
        public string ResumeAddress = "";
        public bool WaitingForHostWake;
        public bool ListenerUnavailable;
        public string SleepingAddress = "";
        public DateTime SleepingSinceUtc;
        public string WakeReadyAddress = "";
        public long LastPairingAttemptTicks;
        public string LastPairingAttemptAddress = "";
        public long LastSleepAttemptTicks;
        public double BeforeSleepFd2Hz;
        public double BeforeSleepParsedHz;
        public long WakeObservedTicks;
        public bool WakeRateReported;
        public bool WakeRateWasLow;
        public Pro2WakeAdvertisement? WakeAdvertisement;
    }

    public IReadOnlyList<int> AutoSleepMinuteOptions => AutoSleepMinuteChoices;
    public const string HostModeDetails = "仅本机无线 Pro2，每只独立计时。首次自动休眠前登记唤醒，可能占用 Switch 2 配对记录。若主机无法连接，请与主机重新配对。重启电脑后想直接按键连接，请在设置中开启开机自启和启动后自动进入。";
    public string HostModeDelaySummary => $"闲置 {AutoSleepMinutes} 分钟自动离线，按键唤醒并重连" +
        (!AutoSleepEnabled ? "" : !AutoReconnectOnStartupEnabled ? " · 启动后需点连接" :
            !LaunchAtLoginEnabled ? " · 先打开助手" : " · 登录后自动等待");
    private string LiveHostModeStatus => AutoSleepEnabled ? $"主机模式 · 闲置 {AutoSleepMinutes} 分钟后休眠" : "";

    private void RefreshHostModeTimers()
    {
        // Time spent idle before opting in (or shortening the delay) does not count.
        // A sleeping pad still needs its existing listener until its next button press.
        foreach (var slot in pro2Slots)
        {
            if (slot.IsSleeping || slot.PhysicalInput != null || !slot.InputSource.IsRunning) continue;
            if (AutoSleepEnabled) slot.InputSource.ResetUserActivity();
            slot.SleepStatus = LiveHostModeStatus;
        }
    }

    public bool AutoSleepEnabled
    {
        get => userSettings.AutoSleepEnabled;
        set
        {
            if (userSettings.AutoSleepEnabled == value) return;
            userSettings.AutoSleepEnabled = value;
            if (!value)
                foreach (var slot in pro2Slots) CancelPendingHostResume(slot);
            RefreshHostModeTimers();
            SaveUserSettings("[PRO2_SLEEP]");
            AppendLog("[PRO2_SLEEP] user_enabled=" + value + " idle_minutes=" + AutoSleepMinutes);
            OnPropertyChanged();
            OnPropertyChanged(nameof(HostModeDelaySummary));
        }
    }

    public int AutoSleepMinutes
    {
        get => AutoSleepMinuteChoices.Contains(userSettings.AutoSleepMinutes) ? userSettings.AutoSleepMinutes : 10;
        set
        {
            if (!AutoSleepMinuteChoices.Contains(value) || userSettings.AutoSleepMinutes == value) return;
            userSettings.AutoSleepMinutes = value;
            if (AutoSleepEnabled) RefreshHostModeTimers();
            SaveUserSettings("[PRO2_SLEEP]");
            AppendLog("[PRO2_SLEEP] idle_minutes=" + value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(HostModeDelaySummary));
        }
    }

    public bool IsPrimarySleeping => AutoSleepState(1).Sleeping;
    private bool WaitingForHostWake(Pro2ControllerSlot slot) =>
        slot.AutoReconnectEnabled && AutoSleepState(slot.Index).WaitingForHostWake;

    private string HostResumeTarget(Pro2ControllerSlot slot)
    {
        if (!AutoSleepEnabled || !IsLocalOutput || !slot.Enabled || !slot.IsBleInputSelected ||
            slot.PhysicalInput != null || slot.InputSource.IsRunning) return "";
        var address = slot.Index == 1 && manualReconnectTarget != null
            ? manualReconnectTarget.AddressText : LastKnownPro2AddressForSlot(slot);
        return BleDiagnosticTargetResolver.TryParsePublicAddress(address, out _) &&
            !ConnectedPro2AddressesExcept(slot).Contains(address) ? address : "";
    }

    private void CancelPendingHostResume(Pro2ControllerSlot slot)
    {
        var state = AutoSleepState(slot.Index);
        if (state.ResumeAddress.Length == 0 || slot.InputSource.IsRunning) return;
        state.ResumeAddress = "";
        state.WaitingForHostWake = false;
        state.WakeAdvertisement = null;
        slot.AutoReconnectCts?.Cancel();
        slot.AutoReconnectEnabled = false;
        slot.Status = "已停止等待，点击连接可重试。";
        slot.SleepStatus = "";
        RaiseConnectionStateChanged();
    }

    private void ClearSleepState(Pro2ControllerSlot slot)
    {
        lock (autoSleepStates) autoSleepStates.Remove(slot.Index);
        slot.IsSleeping = false;
        slot.SleepStatus = "";
        if (slot.Index == 1) OnPropertyChanged(nameof(IsPrimarySleeping));
    }

    private AutoSleepSlotState AutoSleepState(int slotIndex)
    {
        lock (autoSleepStates)
        {
            if (!autoSleepStates.TryGetValue(slotIndex, out AutoSleepSlotState? state))
            {
                state = new AutoSleepSlotState();
                autoSleepStates[slotIndex] = state;
            }
            return state;
        }
    }

    private void OnAutoSleepLiveSessionStarted(Pro2ControllerSlot slot, Pro2BleInputSource source)
    {
        source.ResetUserActivity();
        AutoSleepSlotState state = AutoSleepState(slot.Index);
        state.WakeReadyAddress = "";
        state.LastPairingAttemptTicks = 0;
        state.LastSleepAttemptTicks = 0;
        state.Sleeping = false;
        state.ResumeAddress = "";
        state.WaitingForHostWake = false;
        state.ListenerUnavailable = false;
        state.WakeAdvertisement = null;
        slot.IsSleeping = false;
        slot.SleepStatus = LiveHostModeStatus;
        OnPropertyChanged(nameof(IsPrimarySleeping));
    }

    /// <summary>
    /// Called from the reconnect guard while the slot is live. Returns true when the controller
    /// was put to sleep (the caller must then continue its loop).
    /// </summary>
    private async Task<bool> TryEnterAutoSleepAsync(
        Pro2ControllerSlot slot,
        Pro2BleInputSource source,
        CancellationToken cancellationToken)
    {
        if (Busy || slot.PhysicalInput!=null || source.IsReadingNfc || !ReferenceEquals(slot.InputSource,source) || !AutoSleepEnabled || !source.IsRunning ||
            source.UserIdleFor < TimeSpan.FromMinutes(AutoSleepMinutes)) return false;
        string address = source.ConnectedAddress;
        if (string.IsNullOrWhiteSpace(address)) return false;
        AutoSleepSlotState state = AutoSleepState(slot.Index);
        var progress = new DirectProgress<string>(line => AppendLog("[PRO2_SLOT " + slot.Index + "] " + line));

        if (state.LastSleepAttemptTicks != 0 &&
            Stopwatch.GetElapsedTime(state.LastSleepAttemptTicks) < WakePairingRetryInterval) return false;
        int minutes = AutoSleepMinutes;
        bool Eligible() => AutoSleepEnabled && !Busy && IsLocalOutput && slot.Enabled && slot.PhysicalInput == null &&
            source.IsRunning && !source.IsReadingNfc &&
            !source.IsCompatibilityOptimizationRunning &&
            string.Equals(source.ConnectedAddress, address, StringComparison.OrdinalIgnoreCase) &&
            source.UserIdleFor >= TimeSpan.FromMinutes(AutoSleepMinutes);

        Pro2SleepResult result = await Pro2SleepSafety.EnterAsync(bleOperationGate, Eligible, async () =>
        {
            // Prepare wake only when actually idle, serialized with all slot connection/tuning work.
            if (string.Equals(state.WakeReadyAddress, address, StringComparison.OrdinalIgnoreCase)) return true;
            if (state.LastPairingAttemptTicks != 0 &&
                string.Equals(state.LastPairingAttemptAddress, address, StringComparison.OrdinalIgnoreCase) &&
                Stopwatch.GetElapsedTime(state.LastPairingAttemptTicks) < WakePairingRetryInterval)
            {
                return false;
            }

            state.LastPairingAttemptTicks = Stopwatch.GetTimestamp();
            state.LastPairingAttemptAddress = address;
            Pro2WakePairingResult pairing = await source.EnsureWakePairingAsync(progress, cancellationToken);
            AppendLog("[PRO2_SLEEP] slot=" + slot.Index + " address=" + address + " wake_pairing=" + pairing);
            if (pairing is Pro2WakePairingResult.AlreadyPaired or Pro2WakePairingResult.Paired)
            {
                state.WakeReadyAddress = address;
            }
            else
            {
                if (AutoSleepEnabled) slot.SleepStatus = "主机模式暂缓休眠 · " + source.WakePairingAdvice;
                return false;
            }
            return true;
        }, async () =>
        {
            minutes = AutoSleepMinutes;
            state.LastSleepAttemptTicks = Stopwatch.GetTimestamp();
            var rate = source.GetRateEvidence();
            state.BeforeSleepFd2Hz = rate.RecentWindow ? rate.Fd2Hz : 0;
            state.BeforeSleepParsedHz = rate.RecentWindow ? rate.ParsedHz : 0;
            AppendLog("[PRO2_SLEEP] slot=" + slot.Index + " address=" + address +
                " idle_s=" + source.UserIdleFor.TotalSeconds.ToString("F0") + " entering_sleep=true" +
                " before_fd2_hz=" + state.BeforeSleepFd2Hz.ToString("F2") +
                " before_parsed_hz=" + state.BeforeSleepParsedHz.ToString("F2"));
            return await source.SendSleepCommandAsync(progress, cancellationToken, Eligible);
        }, async () =>
        {
            // Commit intent before cleanup, so cancellation cannot lose the sleeping address.
            state.Sleeping = true;
            state.SleepingAddress = address;
            state.SleepingSinceUtc = DateTime.UtcNow;
            state.WakeAdvertisement = null;
            slot.IsSleeping = true;
            await source.StopAsync();
            // The sleep-induced disconnect is expected; do not report it as an outage.
            while (source.TryConsumeDisconnectSignal(out _)) { }
            AppendLog("[PRO2_SLEEP] slot=" + slot.Index + " sleeping=true link_dropped=true peers_preserved=true");
        }, cancellationToken);
        if (result != Pro2SleepResult.Sleeping)
        {
            if (result == Pro2SleepResult.CommandFailed && AutoSleepEnabled)
                slot.SleepStatus = "休眠未确认，保留连接，稍后重试";
            AppendLog("[PRO2_SLEEP] slot=" + slot.Index + " result=" + result + " forced_stop=false");
            return false;
        }

        string text = "已自动休眠（" + minutes + " 分钟无操作）· 按手柄任意键唤醒";
        slot.RefreshFromSource();
        slot.Status = text;
        slot.SleepStatus = "已休眠 · 按任意键唤醒；其他手柄不受影响";
        if (slot.Index == 1)
        {
            InputStatus = "Pro2 " + text + "。虚拟手柄保持在线。";
            Status = "Pro2 休眠中，按任意键后会自动重连。";
        }
        UpdateMultiSlotInputStatus();
        RaiseConnectionStateChanged();
        OnPropertyChanged(nameof(IsPrimarySleeping));
        return true;
    }

    /// <summary>
    /// Wait without GATT for a sleeping controller or a saved host-mode slot
    /// restored after startup. Other inputs keep their normal connection path.
    /// </summary>
    private async Task WaitWhileAutoSleepingAsync(
        Pro2ControllerSlot slot,
        CancellationToken cancellationToken)
    {
        AutoSleepSlotState state = AutoSleepState(slot.Index);
        bool restoring = state.ResumeAddress.Length != 0;
        if (!state.Sleeping && !restoring) return;
        if (slot.InputSource.IsRunning)
        {
            // A manual connection can succeed while the previous guard is paused.
            if (state.Sleeping) ClearSleepState(slot);
            return;
        }
        string address = restoring ? state.ResumeAddress : state.SleepingAddress;
        if (!BleDiagnosticTargetResolver.TryParsePublicAddress(address, out ulong target))
        {
            ClearSleepState(slot);
            AppendLog("[PRO2_WAKE] slot=" + slot.Index + " invalid_saved_address=true");
            return;
        }

        // A short scan backoff may already have captured the next wake.
        if (restoring && state.WakeAdvertisement != null) return;
        state.WaitingForHostWake = restoring;
        try
        {
            await Pro2SleepSafety.WaitForWakeAsync(async token =>
            {
                state.ListenerUnavailable = false;
                if (restoring)
                {
                    slot.Status = slot.SleepStatus = "主机模式 · 等待上次手柄，按任意键唤醒";
                    RaiseConnectionStateChanged();
                }
                state.WakeAdvertisement = await ListenForWakeAdvertisementAsync(slot.Index, target, token);
                return state.WakeAdvertisement != null;
            }, async (error, token) =>
            {
                state.WakeAdvertisement = null;
                state.ListenerUnavailable = true;
                AppendLog("[PRO2_WAKE] slot=" + slot.Index + " listener_retry=true restoring=" + restoring + " error=" + error?.Message);
                slot.Status = slot.SleepStatus = "蓝牙监听暂不可用，正在重试";
                RaiseConnectionStateChanged();
                await Task.Delay(2000, token);
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            state.WaitingForHostWake = false;
        }
        state.Sleeping = false;
        state.WakeObservedTicks = Stopwatch.GetTimestamp();
        state.WakeRateReported = false;
        state.WakeRateWasLow = false;
        slot.IsSleeping = false;
        slot.Status = "检测到手柄唤醒，正在重连…";
        slot.SleepStatus = slot.Status;
        AppendLog("[PRO2_WAKE] slot=" + slot.Index + " confirmed_advertisement=true address=" + address +
            " connectable=" + state.WakeAdvertisement?.Connectable +
            (restoring ? " restored_after_startup=true" :
                " slept_seconds=" + (DateTime.UtcNow - state.SleepingSinceUtc).TotalSeconds.ToString("F0")));
        UpdateMultiSlotInputStatus();
        RaiseConnectionStateChanged();
        OnPropertyChanged(nameof(IsPrimarySleeping));
    }

    private Task<Pro2WakeAdvertisement?> ListenForWakeAdvertisementAsync(
        int slot, ulong target, CancellationToken token) =>
        hostResumeGate.ListenAsync(ct => ListenOnCurrentRadioAsync(slot, target, ct), token);

    private async Task<Pro2WakeAdvertisement?> ListenOnCurrentRadioAsync(
        int slot, ulong target, CancellationToken token)
    {
        if (previewOnly)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        }
        var woke = new TaskCompletionSource<Pro2WakeAdvertisement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
        Windows.Foundation.TypedEventHandler<BluetoothLEAdvertisementWatcher, BluetoothLEAdvertisementReceivedEventArgs> onReceived = (_, args) =>
        {
            bool connectable = args.AdvertisementType is BluetoothLEAdvertisementType.ConnectableUndirected
                or BluetoothLEAdvertisementType.ConnectableDirected ||
                args.AdvertisementType == BluetoothLEAdvertisementType.Extended && args.IsConnectable;
            if (!Pro2ReconnectAdvertisementPolicy.CanUse(target, args.BluetoothAddress, connectable,
                DateTimeOffset.UtcNow - args.Timestamp)) return;
            bool nintendo = args.Advertisement.ManufacturerData.Any(data => data.CompanyId == 0x0553);
            var candidate = new Pro2ManualCandidate(args.BluetoothAddress, args.BluetoothAddressType,
                args.Advertisement.LocalName ?? "", args.RawSignalStrengthInDBm, nintendo, nintendo ? 30 : 0);
            if (candidate.IsValid) woke.TrySetResult(new(candidate, Stopwatch.GetTimestamp(), connectable));
        };
        Windows.Foundation.TypedEventHandler<BluetoothLEAdvertisementWatcher, BluetoothLEAdvertisementWatcherStoppedEventArgs> onStopped = (_, args) =>
        {
            stopped.TrySetResult(true);
            if (args.Error != Windows.Devices.Bluetooth.BluetoothError.Success)
                woke.TrySetException(new InvalidOperationException("watcher_stopped=" + args.Error));
            else woke.TrySetResult(null);
        };
        watcher.Received += onReceived;
        watcher.Stopped += onStopped;

        try
        {
            using CancellationTokenRegistration registration =
                token.Register(() => woke.TrySetCanceled(token));
            watcher.Start();
            AppendLog("[PRO2_WAKE] slot=" + slot + " waiting address=" + target.ToString("X12") +
                      " watcher=" + watcher.Status + " scan=passive");
            if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Created)
                await Task.WhenAny(woke.Task, Task.Delay(TimeSpan.FromSeconds(5), token));
            if (!woke.Task.IsCompleted && watcher.Status != BluetoothLEAdvertisementWatcherStatus.Started)
                throw new InvalidOperationException("watcher_start=" + watcher.Status);
            return await woke.Task;
        }
        finally
        {
            watcher.Received -= onReceived;
            try
            {
                watcher.Stop();
                if (watcher.Status is not (BluetoothLEAdvertisementWatcherStatus.Stopped or BluetoothLEAdvertisementWatcherStatus.Aborted))
                    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
                AppendLog("[PRO2_WAKE_SCAN_RELEASE] slot=" + slot + " stopped=true status=" + watcher.Status + " before_gatt_reconnect=true");
            }
            finally { watcher.Stopped -= onStopped; }
        }
    }

    private async Task WaitForOfflineRetryAsync(Pro2ControllerSlot slot, TimeSpan delay, CancellationToken token)
    {
        string savedAddress = slot.Index == 1 && manualReconnectTarget != null
            ? manualReconnectTarget.AddressText : LastKnownPro2AddressForSlot(slot);
        string reason = slot.InputSource.ConnectionDiagnosis.Code;
        if (!Pro2ReconnectAdvertisementPolicy.CanInterruptScanBackoff(reason) ||
            !BleDiagnosticTargetResolver.TryParsePublicAddress(savedAddress, out ulong target))
        {
            await Task.Delay(delay, token);
            return;
        }

        // Even during the long offline backoff, listen for this slot's wake
        // beacon. No connection is attempted unless this address is heard.
        long started = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(delay);
        try
        {
            var advertisement = await ListenForWakeAdvertisementAsync(slot.Index, target, deadline.Token);
            token.ThrowIfCancellationRequested();
            if (advertisement != null)
            {
                AutoSleepState(slot.Index).WakeAdvertisement = advertisement;
                AppendLog("[PRO2_BLE_RECOVERY] slot=" + slot.Index + " action=offline_backoff_interrupted_by_wake address=" +
                    advertisement.Candidate.AddressText + " connectable=" + advertisement.Connectable +
                    " manufacturer_flag=" + advertisement.Candidate.NintendoManufacturer + " identity_gate=exact_pro2_gatt required=true");
                return;
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested) { }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            AppendLog("[PRO2_BLE_RECOVERY] slot=" + slot.Index + " offline_listener_error=" + ex.Message);
        }
        TimeSpan remaining = delay - Stopwatch.GetElapsedTime(started);
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token);
        token.ThrowIfCancellationRequested();
    }

    // Consume under the connection gate. A delayed observation falls back to a
    // fresh scan, still restricted to the same controller for this wake attempt.
    private Pro2WakeAdvertisement? TakeWakeAdvertisement(Pro2ControllerSlot slot)
    {
        var state = AutoSleepState(slot.Index);
        var advertisement = state.WakeAdvertisement;
        state.WakeAdvertisement = null;
        return advertisement;
    }

    private void RecordWakeRateOutcome(Pro2ControllerSlot slot)
    {
        var state = AutoSleepState(slot.Index);
        if (state.WakeObservedTicks == 0 || state.WakeRateReported && !state.WakeRateWasLow ||
            Stopwatch.GetElapsedTime(state.WakeObservedTicks).TotalSeconds < 15) return;
        var rate = slot.InputSource.GetRateEvidence();
        if (!rate.Connected || !rate.Running || !rate.RecentWindow || rate.LastInputAgeMs >= 500) return;
        bool high = rate.Fd2Hz >= 128 && rate.ParsedHz >= 128;
        if (state.WakeRateReported && !high) return;
        bool recovered = state.WakeRateReported && state.WakeRateWasLow && high;
        state.WakeRateReported = true;
        state.WakeRateWasLow = !high;
        AppendLog("[PRO2_WAKE_RATE] slot=" + slot.Index + " address=" + slot.InputSource.ConnectedAddress +
            " before_sleep_fd2_hz=" + state.BeforeSleepFd2Hz.ToString("F2") +
            " before_sleep_parsed_hz=" + state.BeforeSleepParsedHz.ToString("F2") +
            " after_wake_fd2_hz=" + rate.Fd2Hz.ToString("F2") + " after_wake_parsed_hz=" + rate.ParsedHz.ToString("F2") +
            " p50_ms=" + rate.Gaps.P50Ms.ToString("F2") + " p95_ms=" + rate.Gaps.P95Ms.ToString("F2") +
            " high_rate=" + high + " recovered=" + recovered +
            " source=cached_notify_window system_changes=false cause_proven=false");
    }
}
