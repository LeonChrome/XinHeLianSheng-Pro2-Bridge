using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Input;

namespace Y700Switch2V60Viiper;

// Presentation-only sampling. No input/rumble work depends on this refresh.
public sealed partial class MainViewModel
{
    private uint compactRaw, compactFd2, compactParsed;
    private long compactSampleTicks;
    private string compactInputRate = "—";
    private string compactBattery = "电量未知";
    private BatteryVisual compactBatteryVisual = BatteryVisual.Create(GamepadState.Neutral(), false, false, false);
    private string compactRawRate = "—";
    private string compactParsedRate = "—";
    private string compactInputAge = "—";
    private bool showDiagnostics;
    private ICommand? compactModeCommand, cancelCommand, compactStopCommand;

    public ICommand SelectCompactModeCommand => compactModeCommand ??=
        new RelayCommand(async parameter =>
        {
            if (Busy || previewOnly && parameter == null) return;
            ViiperVirtualMode mode = parameter?.ToString() switch
            {
                "Xbox" => ViiperVirtualMode.Xbox,
                "PS5" => ViiperVirtualMode.DualSenseLike,
                "Pro1" => ViiperVirtualMode.Pro1,
                _ => ViiperVirtualMode.Pro2
            };
            if (IsBluetoothOutput && mode == ViiperVirtualMode.Pro2) return;
            if (Running)
                await RunExclusiveAsync("切换兼容模式", token => SwitchModeAsync(ProfileFor(mode), token));
            else SelectMode(mode);
            RefreshCompactPresentation();
        });

    public ICommand CancelConnectionCommand => cancelCommand ??=
        new RelayCommand(_ => currentOperationCts?.Cancel());
    public ICommand CompactStopCommand => compactStopCommand ??=
        new RelayCommand(_ => RunExclusiveAsync("停止输出与自动重连", _ => StopAsync(), allowWirelessOperation: true));
    public bool CompactCanStop => !Busy &&
        (Running || AutoReconnectEnabled || pro2Slots.Any(slot => slot.AutoReconnectEnabled || slot.PhysicalInput != null));

    public bool CompactPs5Selected => IsDualSenseSelected;
    public double RumblePercent
    {
        get => RumbleMultiplier * 100;
        set { RumbleMultiplier = value / 100; OnPropertyChanged(); OnPropertyChanged(nameof(RumblePercentText)); }
    }
    public string RumblePercentText => RumblePercent.ToString("0") + "%";
    public string CompactInputRate => compactInputRate;
    public string BleStabilitySummary
    {
        get
        {
            if (IsBluetoothOutput) return compactInputRate != "—" ? "实体输入 · 接收端速率未测" : "等待实体输入";
            if (PrimaryPhysical is { } physical) return physical.IsRunning ? "原生 HID 输入 · 不补帧" : physical.Status;
            Pro2RateEvidence rate = inputSource.GetRateEvidence();
            if (!rate.Connected || !rate.Running) return "连接后持续测量真实输入";
            if (!rate.GameplayReady) return rate.ParsedCount == 0 ? "等待手柄输入" : "输入停顿 · 查看连接状态";
            if (inputSource.IsVerifyingInputRate) return "后台测速中 · 首次测量约 5 秒";
            BleRateStabilitySnapshot? health = rate.Stability;
            if (health == null || !health.HasValidWindow) return "正在建立约 5 秒监测窗口";
            if (!health.IsRecent) return "测量已过期，等待新输入窗口";
            if (health.IsStableHighRate) return "高速稳定 · 已测 " + TimeSpan.FromSeconds(health.ValidMeasuredSeconds).ToString(@"hh\:mm\:ss");
            if (health.State == BleRateStabilityState.Recovering) return "速率恢复中 · " + health.ConsecutiveGoodWindows + "/3 个高速窗口";
            return health.ShouldWarnLowRate ? "持续低速 · 查看下方诊断" : "持续观察 · 最新窗口 " +
                health.LastWindow!.EffectiveHz.ToString("F1") + " Hz";
        }
    }
    public string CompactBattery => compactBattery;
    public BatteryVisual CompactBatteryVisual => compactBatteryVisual;
    public string CompactBatteryHint
    {
        get
        {
            if (IsBluetoothOutput) return "转发中显示实体手柄最近上报的电量档位。";
            if (PrimaryPhysical != null) return "读取实体 HID 报告；档位不是精确容量，未知时不按电压推算。";
            var battery = inputSource.GetBatterySnapshot();
            string unavailable = inputSource.BatteryLevelReadStatus == "read_not_permitted"
                ? " 手柄拒绝直接读取档位（ATT 0x02）；定时更新使用新的通知报告，不重复 Read。"
                : " 尚未取得原生档位；不按电压猜测百分比。";
            return "显示手柄原生 0–9 档位，不是精确容量百分比。" +
                (battery.State.BatteryVoltageMillivolts > 0
                    ? " 电池电压 " + (battery.State.BatteryVoltageMillivolts / 1000.0).ToString("F3") + " V。" : "") +
                (battery.HasConnectionLevel ? " 档位采集于 " + battery.LevelAgeSeconds.ToString("0") + " 秒前。" : unavailable) +
                (inputSource.RuntimeBatterySuspensionReason.Length > 0
                    ? inputSource.RuntimeBatteryRefreshStatus == "cooldown"
                        ? " 更新已暂停；输入稳定10分钟后尝试恢复一次，保留上次读取值。"
                        : " 自动更新已暂停以保护输入：" + inputSource.RuntimeBatterySuspensionReason + "；保留上次读取值。"
                    : RuntimeBatteryRefreshEnabled ? " 约每 10 分钟短暂采集一次新档位，结束后核验通知已关闭。"
                    : " 自动更新已关闭；保留上次读取值。") +
                " 电压和充电状态随 FD2 原包更新。";
        }
    }
    public string CompactRawRate => compactRawRate;
    public string CompactParsedRate => compactParsedRate;
    public string CompactInputAge => compactInputAge;
    public string CompactFirmware => IsBluetoothOutput ? WirelessFirmware : PrimaryPhysical != null ? "未读取" : Pro2DevicePresentation.Firmware(inputSource.FirmwareInfo, inputSource.IsTransportConnected);
    public string CompactFirmwareHint => IsBluetoothOutput ? "转发输入的固件版本，未取得时不推算" : PrimaryPhysical != null ? "当前输入：" + PrimaryPhysical.Device.Kind : inputSource.FirmwareInfo is { } info
        ? "蓝牙补丁 " + info.BluetoothPatchVersion + " · DSP " + (info.DspVersion ?? "未报告")
        : "连接时读取手柄的实际固件版本";
    public string CompactHeadset
    {
        get
        {
            if (IsBluetoothOutput) return WirelessHeadset;
            if (PrimaryPhysical is { } physical) return physical.Device.IsPro1 ? "无耳机孔" : physical.TryGetLatest(out var physicalState, out var physicalAge) && physicalAge.TotalSeconds < 2 && physicalState.HeadsetPresenceKnown ? physicalState.HeadsetPresent ? "已插入" : "未插入" : "未知";
            bool fresh = inputSource.TryGetLatest(out var state, out var age) && age.TotalMilliseconds < 2000;
            return Pro2DevicePresentation.Headset(state, fresh, inputSource.IsTransportConnected);
        }
    }
    public string CompactHapticSource => IsBluetoothOutput
        ? wirelessOutput is { RadioFinished: false, AcceptedFeedback: > 0 } relay
            ? relay.OutputMode == WirelessPadMode.Pro1 ? "Pro1 · HD 震动" : "蓝牙 · 普通震动"
            : "等待接收端反馈"
        : PrimaryOutputSession?.FeedbackSource ?? "等待游戏反馈";
    public string CompactActualMode => IsBluetoothOutput ? OutputRouteText : pro2Slots[0].Session?.Profile.Label ??
        (session?.Profile.Label ?? (Running ? "手柄 1 输出未启动；其他槽位独立运行" : "尚未创建虚拟手柄"));
    public string CompatibilityTitle => BleCompatibilityInspector.Current.Plan.Title;
    public string CompatibilityGuidance => BleCompatibilityInspector.Current.Plan.Guidance;
    public bool CanConfigureWin10Stack => BleCompatibilityInspector.Current.Plan.CanConfigureWin10Stack;
    private ViiperBridgeSession? PrimaryOutputSession => session ?? pro2Slots[0].Session;
    private bool PrimaryOutputStarted => session != null ? Running : pro2Slots[0].VirtualDeviceRunning;
    private bool PrimaryOutputReady => PrimaryOutputStarted && PrimaryOutputSession?.OutputHealth.State == VirtualOutputState.Ready;
    public bool HasVirtualOutputWarning => PrimaryOutputSession?.OutputHealth is { State: not VirtualOutputState.Ready and not VirtualOutputState.Stopped };
    public string VirtualOutputSummary => PrimaryOutputSession?.OutputHealth.Summary ?? "";
    public string VirtualOutputDetail => ShowVirtualOutputRepair ? FirstLine(PrimaryOutputSession?.OutputHealth.Detail??"") : PrimaryOutputSession?.OutputHealth.Detail ?? "";
    public string VirtualOutputConfigurationEvidence => (PrimaryOutputSession?.OutputHealth.Detail??"")+"\n"+(PrimaryOutputSession?.ConfigurationRepairDiagnostic??"");
    public bool CanRepairVirtualOutput => CanOperate&&PrimaryOutputSession?.ConfigurationRepairNeedsReboot!=true&&PrimaryOutputSession?.OutputHealth is {Problem:19,InstanceId.Length:>0};
    public bool ShowVirtualOutputRepair => PrimaryOutputSession?.OutputHealth is {Problem:19,InstanceId.Length:>0};
    private string VirtualOutputStateText=>ShowVirtualOutputRepair?"虚拟配置异常":"虚拟输出待就绪";
    public Task RepairVirtualOutputAsync(Pro2ControllerSlot? slot=null)=>RunExclusiveAsync("修复当前虚拟手柄",async token=>
    {
        if(previewOnly){Status="界面预览：未修复系统设备。";return;}
        var target=(slot==null?PrimaryOutputSession:slot.Session)??throw new InvalidOperationException("没有正在运行的虚拟输出。");
        await target.RepairConfigurationAsync(token);
        Status=target.OutputHealth.Summary;
        RefreshCompactTelemetry();
    });
    private Pro2ConnectionPresentation ConnectionPresentation =>
        PrimaryPhysical is { } physical
            ? physical.IsRunning && HasVirtualOutputWarning
                ? new(VirtualOutputStateText, VirtualOutputSummary, "实体输入保持连接。" + VirtualOutputDetail)
                : new(physical.IsRunning ? "已连接" : "输入离线", physical.IsRunning ? "手柄已连接 · " + physical.Device.Kind : "实体输入已断开 · " + physical.Device.Kind,
                    physical.IsRunning ? "按实体 HID 输入转发；USB 与传统蓝牙不使用 Pro2 BLE 参数。" : "点击重新连接，保留之前的实体输入方式。")
            : (IsPrimarySleeping || WaitingForHostWake(pro2Slots[0])) && AutoSleepState(1).ListenerUnavailable
            ? new("正在重试", "蓝牙监听暂不可用", "请确认 Windows 蓝牙已打开，助手会自动重试。")
            : WaitingForHostWake(pro2Slots[0]) && !inputSource.IsTransportConnected
            ? new("等待唤醒", "主机模式 · 等待上次手柄", "按任意键唤醒。若这只手柄从未在本机自动休眠，请按配对键开启广播。")
            : IsPrimarySleeping && !inputSource.IsTransportConnected
            ? new("已休眠", "手柄已休眠，按任意键唤醒", "闲置达到设定时间后已让手柄关灯省电；按手柄任意键会自动重连，虚拟手柄保持在线。")
            : inputSource.IsTransportConnected && HasVirtualOutputWarning
            ? new(VirtualOutputStateText, VirtualOutputSummary, "实体蓝牙保持连接。" + VirtualOutputDetail)
            : Pro2ConnectionPresentation.Create(inputSource.ConnectionPhase,
                inputSource.IsTransportConnected, PrimaryOutputReady, Busy, AutoReconnectEnabled || pro2Slots[0].AutoReconnectEnabled,
                inputSource.IsGameplayReady, inputSource.IsVerifyingInputRate);
    public string CompactConnectionTitle => ConnectionPresentation.Title;
    public string CompactConnectionHint => ConnectionPresentation.Hint;
    private bool ResumePausedPrimary => PrimaryPhysical == null && pro2Slots[0].VirtualDeviceRunning && !inputSource.IsRunning && !pro2Slots[0].AutoReconnectEnabled && !AutoReconnectEnabled && !IsPrimarySleeping && !HasVirtualOutputWarning;
    public string CompactConnectText
    {
        get
        {
            if (ResumePausedPrimary) return "重新连接手柄";
            if (pro2Slots[0].InputChoicePending) return "连接所选手柄";
            if (ShowVirtualOutputRepair) return "虚拟输出待修复";
            if (PrimaryPhysical is { IsRunning: false }) return "重新连接手柄";
            if (HasVirtualOutputWarning) return VirtualOutputStateText;
            if (PrimaryPhysical != null || inputSource.IsGameplayReady)
                return PrimaryOutputReady ? "游戏输出已启动" : PrimaryOutputStarted ? "虚拟输出待就绪" : "进入游戏";
            return inputSource.ConnectionPhase switch
            {
                Pro2ConnectionPhase.Scanning => "正在搜索…",
                Pro2ConnectionPhase.Connecting => "正在连接…",
                Pro2ConnectionPhase.Initializing => "正在初始化…",
                _ => inputSource.IsTransportConnected ? "等待手柄输入" : "连接 Pro2"
            };
        }
    }
    public bool CompactCanConnect
    {
        get
        {
            if (!CanOperate) return false;
            if (ResumePausedPrimary || pro2Slots[0].InputChoicePending) return true;
            if (PrimaryPhysical is { IsRunning: false }) return true;
            if (PrimaryOutputStarted || HasVirtualOutputWarning) return false;
            if (PrimaryPhysical != null) return true;
            if (inputSource.IsTransportConnected || inputSource.IsRunning) return inputSource.IsGameplayReady;
            return inputSource.ConnectionPhase is not (Pro2ConnectionPhase.Scanning or Pro2ConnectionPhase.Connecting or
                Pro2ConnectionPhase.Initializing or Pro2ConnectionPhase.Measuring);
        }
    }
    public string CompactStateText => ConnectionPresentation.Badge;
    public string CompactSystemText => SystemBluetoothDiagnostics.Footer;
    public bool ShowDiagnostics
    {
        get => showDiagnostics;
        set { showDiagnostics = value; OnPropertyChanged(); FlushCompactLog(); }
    }

    public void ResetCompactTelemetrySample()
    {
        compactSampleTicks = 0;
        Pro2RateEvidence rate = inputSource.GetRateEvidence();
        bool fresh = rate.GameplayReady && rate.RecentWindow && !inputSource.IsVerifyingInputRate;
        compactInputRate = fresh ? rate.Fd2Hz.ToString("0.0") : "—";
        compactRawRate = fresh ? rate.Fd2Hz.ToString("0.0") + " Hz" : "—";
        compactParsedRate = fresh ? rate.ParsedHz.ToString("0.0") + " Hz" : "—";
    }

    public void RefreshCompactTelemetry()
    {
        if (IsBluetoothOutput) { RefreshWirelessTelemetry(); RefreshWirelessPresentation(); OnPropertyChanged(nameof(EnvironmentReportText)); FlushCompactLog(); return; }
        if (PrimaryPhysical is { } physical) { compactSampleTicks = 0; RefreshPhysicalCompactTelemetry(physical); return; }
        var counters = inputSource.GetCompactCounters();
        long now = Stopwatch.GetTimestamp();
        if (compactSampleTicks != 0)
        {
            double seconds = Stopwatch.GetElapsedTime(compactSampleTicks, now).TotalSeconds;
            bool monotonic = counters.Raw >= compactRaw && counters.Fd2 >= compactFd2 &&
                             counters.Parsed >= compactParsed;
            bool live = inputSource.IsRunning && inputSource.IsTransportConnected && counters.Fd2 > 1 &&
                counters.LastTicks > 0 && monotonic &&
                Stopwatch.GetElapsedTime(counters.LastTicks, now).TotalMilliseconds is >= 0 and < 500 &&
                double.IsFinite(seconds) && seconds > 0;
            compactInputRate = live ? ((counters.Fd2 - compactFd2) / seconds).ToString("0.0") : "—";
            compactRawRate = live ? ((counters.Raw - compactRaw) / seconds).ToString("0.0") + " Hz" : "—";
            compactParsedRate = live ? ((counters.Parsed - compactParsed) / seconds).ToString("0.0") + " Hz" : "—";
        }
        compactSampleTicks = now;
        compactRaw = counters.Raw;
        compactFd2 = counters.Fd2;
        compactParsed = counters.Parsed;
        var battery = inputSource.GetBatterySnapshot();
        compactBattery = Pro2BatteryStatus.Display(battery.State, battery.Fresh || battery.HasConnectionLevel,
            levelAtConnection: battery.HasConnectionLevel && !battery.RuntimeLevel);
        if (battery.RuntimeLevel && !battery.LevelFresh) compactBattery += "（上次读取）";
        compactBatteryVisual = BatteryVisual.Create(battery.State, inputSource.IsRunning,
            battery.HasConnectionLevel, battery.Fresh,
            inputSource.RuntimeBatterySuspensionReason.Length > 0
                ? inputSource.RuntimeBatteryRefreshStatus == "cooldown" ? "等待恢复" : "更新已暂停" :
                battery.RuntimeLevel ? battery.LevelFresh && RuntimeBatteryRefreshEnabled ? "定时更新" : "上次读取" : "连接时档位");
        compactInputAge = inputSource.IsRunning && counters.LastTicks > 0
            ? Stopwatch.GetElapsedTime(counters.LastTicks, now).TotalMilliseconds.ToString("0") + " ms" : "—";
        foreach (string property in new[] { nameof(CompactInputRate), nameof(CompactRawRate),
                     nameof(CompactParsedRate), nameof(CompactBattery), nameof(CompactInputAge),
                     nameof(CompactHapticSource), nameof(CompactActualMode), nameof(RumblePercentText), nameof(CompactBatteryHint), nameof(CompactBatteryVisual),
                     nameof(CompactFirmware), nameof(CompactFirmwareHint), nameof(CompactHeadset), nameof(EnvironmentReportText) })
            OnPropertyChanged(property);
        RefreshCompactPresentation();
        FlushCompactLog();
    }

    private void RefreshCompactPresentation()
    {
        RefreshDiscoveryOutput();
        foreach (var slot in pro2Slots) slot.RefreshFromSource();
        OnPropertyChanged(nameof(MultiControllerSummary));
        RefreshBleCompatibilityPresentation();
        RefreshLowRateDiagnosis();
        RefreshConnectionDiagnosis();
        QueueLowRateAutomaticOptimization();
        foreach (string property in new[] { nameof(CompactPs5Selected),
                     nameof(HasVirtualOutputWarning), nameof(VirtualOutputSummary), nameof(VirtualOutputDetail), nameof(CanRepairVirtualOutput),nameof(ShowVirtualOutputRepair),nameof(VirtualOutputConfigurationEvidence),
                     nameof(BleStabilitySummary), nameof(ShowWin11CompatibilityAction), nameof(CanTryWin11Compatibility),
                     nameof(PrimaryInputLabel), nameof(CompactConnectionTitle), nameof(CompactConnectionHint),
                     nameof(CalibrationStatusText), nameof(CanCalibrateSelectedInput),
                     nameof(PrimaryBleControlsVisible),
                     nameof(CompactConnectText), nameof(CompactCanConnect), nameof(CompactStateText), nameof(CompactFirmware), nameof(CompactFirmwareHint), nameof(CompactHeadset), nameof(EnvironmentReportText) })
            OnPropertyChanged(property);
        OnPropertyChanged(nameof(CompactCanStop));
        RefreshWirelessPresentation();
    }

    private void OnInputConnectionStateChanged()
    {
        void Refresh()
        {
            if (shuttingDown) return;
            RefreshCompactPresentation();
            OnPropertyChanged(nameof(CompactActualMode));
        }
        if (uiContext != null) uiContext.Post(_ => Refresh(), null);
        else Refresh();
    }

    private void QueuePendingGameResume()
    {
        if (Interlocked.Exchange(ref resumeGameQueued, 1) != 0) return;
        async System.Threading.Tasks.Task Resume()
        {
            try
            {
                if (!enterGamePending || shuttingDown) return;
                AppendLog("[PRO2_AUTO_RESUME] real input gameplay-ready; scheduling pending game mode without requiring 133Hz.");
                await RunExclusiveAsync("已收到手柄输入，继续进入游戏", EnterGameAsync);
            }
            finally { Interlocked.Exchange(ref resumeGameQueued, 0); }
        }
        // Never await a mode switch from the reconnect loop itself:
        // SwitchMode pauses/joins that loop, which would otherwise self-deadlock.
        if (uiContext != null) uiContext.Post(async _ => await Resume(), null);
        else _ = System.Threading.Tasks.Task.Run(Resume);
    }

    private void FlushCompactLog()
    {
        lock (logGate)
        {
            if (!ShowDiagnostics || !logDirty) return;
            logDirty = false;
        }
        OnPropertyChanged(nameof(LogText));
    }
}
