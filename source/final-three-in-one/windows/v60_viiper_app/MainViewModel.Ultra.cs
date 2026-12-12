using System.Windows.Input;
using Pro2WirelessExperiment;

namespace Y700Switch2V60Viiper;

public sealed partial class MainViewModel
{
    private ICommand? rumbleLevel;
    public ICommand SetRumbleLevelCommand => rumbleLevel ??= new RelayCommand(value =>
    {
        if (int.TryParse(value?.ToString(), out int level) && level is >= 0 and <= 300)
            RumblePercent = level;
    });

    public string FeedbackCountText
    {
        get
        {
            if (IsBluetoothOutput)
                return wirelessOutput is { RadioFinished: false } engine
                    ? $"转发反馈已入队 {engine.AcceptedFeedback:N0} 次 · 拒绝 {engine.RejectedFeedback:N0} 次"
                    : "转发未启动";
            return PrimaryOutputSession is { } output
                ? $"手柄 1 · 反馈已入队 {output.FeedbackQueued:N0} 次"
                : "手柄 1 未启动游戏输出";
        }
    }

    public bool ShowDashboardTelemetry => IsLocalOutput || HasWirelessOutput;
    public bool ShowManualConnection => IsLocalOutput && PrimaryBleControlsVisible;
    public bool ShowPairingCompatibility => IsPro1Selected && !UpstreamSelected;
    public string StopActionLabel => IsBluetoothOutput ? "停止转发" : "停止 / 暂停重连";
    public string StatusLight => IsBluetoothOutput
        ? wirelessOutput is { ReceiverConnected: true, RadioFinished: false, ReceiverRecovering: false } ? "#12805E" : "#798E86"
        : HasVirtualOutputWarning || HasConnectionWarning || HasLowRateWarning ? "#A2680D"
        : pro2Slots[0].ActiveInput.IsRunning ? "#12805E" : "#798E86";

    // The chooser can be edited without disturbing a live radio. Keep the active
    // configuration separate until the replacement session has actually started.
    private sealed record RelaySelection(ControllerInputConfiguration Input, ViiperVirtualMode Mode,
        string RadioId, bool Switch, bool Deferred, double Cap);
    private RelaySelection? activeRelay;
    private RelaySelection CurrentRelayChoice => new(pro2Slots[0].InputConfiguration, pro2Slots[0].SelectedMode,
        SelectedWirelessRadio?.InstanceId ?? "", UpstreamSelected, ShowPairingCompatibility && UseSwitchPairingCompatibility,
        IsPro1Selected ? 60 : SelectedWirelessRate);
    private static string InputLabel(ControllerInputKind kind) => ControllerInputConfiguration.Options.First(x => x.Kind == kind).Label;
    public string OutputRouteText
    {
        get
        {
            var slot = pro2Slots[0];
            if (IsBluetoothOutput && activeRelay is { } live && wirelessOutput is { RadioStarted: true, RadioFinished: false })
                return "当前转发  " + InputLabel(live.Input.Kind) + "  →  " + Pro2SlotModes.FromMode(live.Mode).Label +
                    (CurrentRelayChoice == live ? "" : "   ·   新选择待应用");
            if (IsLocalOutput && PrimaryOutputSession is { } output && slot.VirtualDeviceRunning)
                return "手柄 1  ·  " + (HasVirtualOutputWarning ? "等待输出" : slot.ActiveInput.IsRunning ? "当前输出" : "等待输入") +
                    "  →  " + Pro2SlotModes.FromMode(output.Profile.Mode).Label + (slot.InputChoicePending ? "   ·   新输入待应用" : "");
            return "已选  " + slot.InputChoiceLabel + "  →  " + Pro2SlotModes.FromMode(slot.SelectedMode).Label;
        }
    }

    public string WirelessSetupAdvice
    {
        get
        {
            if (!IsBluetoothOutput || SelectedWirelessRadio == null) return "";
            if (activeRelay != null && wirelessOutput is { RadioFinished:false } && activeRelay == CurrentRelayChoice) return "";
            var slot = pro2Slots[0];
            if (slot.IsPhysicalInputSelected && slot.SelectedPhysicalDevice == null) return "";
            return MissingReceiver(slot.SelectedInputKind, SelectedWirelessRadio, WirelessRadios)
                ? "无线输入需另一只系统蓝牙适配器。只有一只时，请改用 USB 有线输入。" : "";
        }
    }
    public bool HasWirelessSetupAdvice => WirelessSetupAdvice.Length > 0;
    private static bool MissingReceiver(ControllerInputKind kind, WirelessRelayRadio radio, IEnumerable<WirelessRelayRadio> radios) =>
        kind is ControllerInputKind.Pro2Ble or ControllerInputKind.Pro1Bluetooth &&
        !radios.Any(other => other.SystemBluetoothReady && !radio.InstanceId.Equals(other.InstanceId, StringComparison.OrdinalIgnoreCase));

    private void NotifyRoute()
    {
        OnPropertyChanged(nameof(OutputRouteText));
        OnPropertyChanged(nameof(ShowPairingCompatibility));
        OnPropertyChanged(nameof(ShowDashboardTelemetry));
        OnPropertyChanged(nameof(ShowManualConnection));
        OnPropertyChanged(nameof(StopActionLabel));
        OnPropertyChanged(nameof(StatusLight));
        OnPropertyChanged(nameof(WirelessSetupAdvice));
        OnPropertyChanged(nameof(HasWirelessSetupAdvice));
        OnPropertyChanged(nameof(FeedbackCountText));
    }

    internal IGamepadInputSource? MonitorSource(int index) => IsBluetoothOutput
        ? index == 0 ? wirelessOutput?.LiveInput : null
        : index >= 0 && index < pro2Slots.Length ? pro2Slots[index].ActiveInput.Current : null;
}
