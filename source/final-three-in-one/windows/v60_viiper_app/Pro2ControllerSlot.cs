using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Y700Switch2V60Viiper;

public sealed partial class Pro2ControllerSlot : INotifyPropertyChanged
{
    private bool enabled;
    private bool autoReconnectEnabled;
    private bool virtualDeviceRunning;
    private bool isSleeping;
    private string sleepStatus = "";
    private ViiperVirtualMode selectedMode = ViiperVirtualMode.Pro2;
    private string status;
    private string connectedAddress = "";
    private string stickCalibrationStatus = "摇杆校准：连接手柄后可执行零位或完整行程校准。";
    private string gyroCalibrationStatus = "陀螺仪：静置手柄三秒后应用零偏校准。";

    public Pro2ControllerSlot(int index, bool enabled)
    {
        Index = index;
        Name = "手柄 " + index;
        this.enabled = enabled;
        status = enabled
            ? "已启用，等待进入游戏。"
            : "未启用。";
        InputSource = new Pro2BleInputSource { StartOnFirstInput = true };
        ActiveInput = new SlotInputRouter(InputSource);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Index { get; }
    public string Name { get; }
    public bool CanRemove => Index != 1;
    public bool NeedsConfigurationRepair=>Session?.OutputHealth is {Problem:19,InstanceId.Length:>0};
    public bool CanRepairConfiguration=>NeedsConfigurationRepair&&Session?.ConfigurationRepairNeedsReboot!=true;
    public IReadOnlyList<Pro2SlotModeOption> ModeOptions => Pro2SlotModes.Options;
    public ViiperVirtualMode SelectedMode
    {
        get => selectedMode;
        set { value = Pro2SlotModes.FromMode(value).Mode; if (selectedMode == value) return;
            selectedMode = value; OnPropertyChanged(); OnPropertyChanged(nameof(ModeSummary)); }
    }
    public string ModeSummary => VirtualDeviceRunning && Session != null
        ? "当前输出：" + Pro2SlotModes.FromMode(Session.Profile.Mode).Label +
            (Session.Profile.Mode == SelectedMode ? "" : " · 点击应用模式生效")
        : "待用模式：" + Pro2SlotModes.FromMode(SelectedMode).Label;
    public string SleepStatus
    {
        get => sleepStatus;
        set { if (sleepStatus == value) return; sleepStatus = value; OnPropertyChanged(); }
    }
    public bool IsSleeping
    {
        get => isSleeping;
        set { if (isSleeping == value) return; isSleeping = value;
            OnPropertyChanged(); OnPropertyChanged(nameof(RateSummary)); OnPropertyChanged(nameof(DisplayStatus)); }
    }
    public Pro2BleInputSource InputSource { get; }
    public SlotInputRouter ActiveInput { get; }
    private NintendoPhysicalInputSource? physicalInput;
    private string lastReservation="";
    public NintendoPhysicalInputSource? PhysicalInput
    {
        get => physicalInput;
        set { physicalInput = value; ActiveInput.Switch((IGamepadInputSource?)value ?? InputSource); OnPropertyChanged(); }
    }
    public CancellationTokenSource? PhysicalReconnectCts { get; set; }
    public Task? PhysicalReconnectTask { get; set; }
    internal string ReservedPhysicalId => PhysicalInput is { } source &&
        (source.IsRunning || source.IsReadingNfc || PhysicalReconnectTask is { IsCompleted:false })
        ? source.Device.PhysicalId : "";
    public ViiperBridgeSession? Session { get; set; }
    public CancellationTokenSource? AutoReconnectCts { get; set; }
    public Task? AutoReconnectTask { get; set; }
    public string AppliedStickCalibrationKey { get; set; } = "";

    public bool Enabled
    {
        get => enabled;
        set
        {
            if (enabled == value)
            {
                return;
            }

            enabled = value;
            Status = enabled
                ? "已启用，等待进入游戏。"
                : "未启用。";
            OnPropertyChanged();
            OnPropertyChanged(nameof(Headline));
            OnPropertyChanged(nameof(ModeSummary));
        }
    }

    public bool AutoReconnectEnabled
    {
        get => autoReconnectEnabled;
        set
        {
            if (autoReconnectEnabled == value)
            {
                return;
            }

            autoReconnectEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Headline));
        }
    }

    public bool VirtualDeviceRunning
    {
        get => virtualDeviceRunning;
        set
        {
            if (virtualDeviceRunning == value)
            {
                return;
            }

            virtualDeviceRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayStatus));
            OnPropertyChanged(nameof(Headline));
            OnPropertyChanged(nameof(ModeSummary));
        }
    }

    public string ConnectedAddress
    {
        get => connectedAddress;
        set
        {
            string normalized = value ?? "";
            if (connectedAddress == normalized)
            {
                return;
            }

            connectedAddress = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Headline));
        }
    }

    public string Status
    {
        get => status;
        set
        {
            string normalized = value ?? "";
            if (status == normalized)
            {
                return;
            }

            status = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayStatus));
        }
    }

    public string StickCalibrationStatus
    {
        get => stickCalibrationStatus;
        set
        {
            string normalized = value ?? "";
            if (stickCalibrationStatus == normalized)
            {
                return;
            }

            stickCalibrationStatus = normalized;
            OnPropertyChanged();
        }
    }

    public string GyroCalibrationStatus
    {
        get => gyroCalibrationStatus;
        set { if (gyroCalibrationStatus == value) return; gyroCalibrationStatus = value; OnPropertyChanged(); }
    }

    public string Headline =>
        Name +
        (Enabled ? " · ON" : " · OFF") +
        (VirtualDeviceRunning ? " · USB" : "") +
        (PhysicalInput != null ? " · " + PhysicalInput.Device.Kind : InputSource.IsTransportConnected ? " · BLE" : "") +
        (AutoReconnectEnabled ? " · AUTO" : "") +
        (string.IsNullOrWhiteSpace(ConnectedAddress) ? "" : " · " + ConnectedAddress);

    public string RateSummary
    {
        get
        {
            if (PhysicalInput is { } physical) { var s = physical.Snapshot(); return s.Running ? $"真实 HID {s.Hz:F1} Hz · P95 {s.GapP95:F2}ms" : physical.Status; }
            var r = InputSource.GetRateEvidence();
            if (IsSleeping) return "已休眠 · 按任意键唤醒";
            if (!r.Connected) return "未连接";
            if (!r.GameplayReady) return r.ParsedCount == 0 ? "等待手柄输入" : "输入停顿，等待恢复";
            if (InputSource.IsVerifyingInputRate) return "已收到手柄输入 · 后台测速中";
            if (!r.RecentWindow) return "手柄输入可用 · 等待新的测速结果";
            return $"FD2 {r.Fd2Hz:F1} Hz / 解析 {r.ParsedHz:F1} Hz · " +
                (r.IntervalUnits > 0 ? $"间隔 {r.IntervalUnits * 1.25:F2}ms · " : "") +
                (r.HighRate ? "高速" : "建议优化蓝牙");
        }
    }
    public string OptimizationSummary => PhysicalInput != null ? "使用实体 HID 原生报告频率" : InputSource.CompatibilityOptimizationSummary;
    public string DisplayStatus
    {
        get
        {
            if (IsSleeping) return Status;
            if (Session?.OutputHealth is { State: not VirtualOutputState.Ready and not VirtualOutputState.Stopped } health)
                return health.Summary;
            if (PhysicalInput is { } physical)
            {
                if (physical.IsReadingNfc) return "正在读取 NFC";
                if (!physical.IsRunning && PhysicalReconnectTask is { IsCompleted:false })
                    return "实体输入离线，等待原手柄重新连接";
                if (physical.IsRunning && !VirtualDeviceRunning) return "实体输入已连接，游戏输出未启动";
                return physical.Status;
            }
            if (InputSource.IsTransportConnected && !InputSource.IsGameplayReady) return "蓝牙已连接，等待手柄输入";
            if (!InputSource.IsRunning)
                return Status.StartsWith("真实 Pro2 BLE", StringComparison.Ordinal)
                    ? AutoReconnectEnabled ? "未连接 · 等待重连" : "未连接" : Status;
            if (!InputSource.IsTransportConnected) return AutoReconnectEnabled ? "未连接 · 等待重连" : "未连接";
            if (!VirtualDeviceRunning || Session?.OutputHealth.State != VirtualOutputState.Ready)
                return "已收到手柄输入，游戏输出未就绪";
            if (InputSource.IsVerifyingInputRate) return "游戏就绪 · 后台测速中";
            if (InputSource.IsCompatibilityOptimizationRunning) return OptimizationSummary;
            return AutoReconnectEnabled ? "已连接 · 自动重连已启用" : "已连接";
        }
    }
    public string DiagnosticSummary
    {
        get
        {
            if (PhysicalInput is { } physical) return physical.MetricsSummary + "\n虚拟输出：" + (Session?.OutputHealth.Summary ?? "未启动");
            var r = InputSource.GetRateEvidence();
            return $"系统 {Environment.OSVersion.Version} · 请求 {r.DescriptorStatus} · 参数 {r.ParameterStatus}" +
                $"\nNotify P50 / P95：{r.Gaps.P50Ms:F2} / {r.Gaps.P95Ms:F2}ms · 解析失败 {r.ParseFailures}" +
                "\n虚拟输出：" + (Session?.OutputHealth is { } h ? h.Summary + " · " + h.Detail : "未启动") +
                "\n" + OptimizationSummary + "\n" + (IsSleeping ? "休眠中；此槽位按地址独立监听唤醒" :
                    InputSource.ConnectionDiagnosis.Title + "\n" + InputSource.ConnectionDiagnosis.Advice);
        }
    }

    public void RefreshFromSource()
    {
        string reservation=ReservedPhysicalId;
        if (!string.Equals(lastReservation,reservation,StringComparison.OrdinalIgnoreCase))
        {
            lastReservation=reservation;
            OnPropertyChanged(nameof(ReservedPhysicalId));
        }
        ConnectedAddress = PhysicalInput?.Device.PhysicalId ?? InputSource.ConnectedAddress;
        if (ActiveInput.IsRunning) Status = ActiveInput.Status;
        OnPropertyChanged(nameof(Headline));
        OnPropertyChanged(nameof(ModeSummary));
        OnPropertyChanged(nameof(RateSummary));
        OnPropertyChanged(nameof(OptimizationSummary));
        OnPropertyChanged(nameof(DisplayStatus));
        OnPropertyChanged(nameof(DiagnosticSummary));
        OnPropertyChanged(nameof(NeedsConfigurationRepair));
        OnPropertyChanged(nameof(CanRepairConfiguration));
        // Configuration setters already invalidate the selector. A telemetry tick
        // only needs to update it on source replacement or a change in NFC busy state.
        if (!ReferenceEquals(lastChoiceDevice,PhysicalInput?.Device) || lastChoiceCanChange!=CanChangeConnection)
            RefreshConnectionChoice();
    }

    public async Task StopAutoReconnectAsync()
    {
        CancellationTokenSource? cts = AutoReconnectCts;
        Task? task = AutoReconnectTask;
        AutoReconnectCts = null;
        AutoReconnectTask = null;
        AutoReconnectEnabled = false;
        if (cts != null)
        {
            cts.Cancel();
        }

        if (task != null)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts?.Dispose();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
