using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Storage.Streams;

namespace Y700Switch2V60Viiper;

public sealed record Pro2BleDisconnectSignal(
    DateTimeOffset ObservedAtUtc,
    long ConnectionSequence,
    string Detector,
    string ConnectedAddress,
    string WindowsConnectionStatus,
    string BluetoothErrorCode,
    double LastInputAgeMs,
    byte LastBatteryPercent,
    bool LastBatteryCharging,
    bool IsAbnormal)
{
    public static bool IsAbnormalBluetoothError(BluetoothError? error) =>
        error.HasValue &&
        error.Value is not BluetoothError.Success and
            not BluetoothError.DeviceNotConnected;

    public string TelemetryValue =>
        "connection_seq=" + ConnectionSequence +
        " detector=" + Detector +
        " address=" + (string.IsNullOrWhiteSpace(ConnectedAddress) ? "unknown" : ConnectedAddress) +
        " windows_status=" + WindowsConnectionStatus +
        " bluetooth_error=" + BluetoothErrorCode +
        " last_input_age_ms=" +
        (double.IsFinite(LastInputAgeMs) ? LastInputAgeMs.ToString("F0") : "unknown") +
        " battery=" +
        (LastBatteryPercent == GamepadState.BatteryUnknown
            ? "unknown"
            : LastBatteryPercent + "%") +
        " charging=" + LastBatteryCharging.ToString().ToLowerInvariant() +
        " abnormal=" + IsAbnormal.ToString().ToLowerInvariant();
}

public sealed partial class Pro2BleInputSource :
    IGamepadInputSource,
    IGamepadInputMetricsSource,
    IGamepadInputRateSource,
    IGamepadSequentialInputSource,
    IGamepadSessionInputSource,
    IGamepadFreshSequentialInputSource,
    IGamepadRealtimeInputSource,
    IGamepadSignaledInputSource,
    IGamepadRuntimeTelemetrySink,
    IGamepadOutputSink
{
    private readonly InputFrameSignal inputSignal = new();
    private volatile Pro2ConnectionPhase connectionPhase;
    private volatile bool transportConnected;
    private volatile bool rateAccepted;
    // Interactive slots and isolated measurement tools have different start contracts.
    internal bool StartOnFirstInput { get; init; }
    private volatile bool initialRateVerificationPending;
    private TaskCompletionSource<bool>? firstCommittedFd2;
    private Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs>? fd2Handler;
    private Win10BleDiagnosticCapture? startupRateCapture;
    private bool checkInitialPreference;
    public bool IsVerifyingInputRate => initialRateVerificationPending && IsRunning && transportConnected;
    private long liveRateProbeTicks;
    private uint liveRateProbeRaw, liveRateProbeParsed;
    private double liveParsedRateHz;
    private long liveRateMeasuredTicks;
    private readonly NotifyGapWindow liveNotifyGaps = new();
    public Pro2ConnectionPhase ConnectionPhase => connectionPhase;
    public bool IsTransportConnected => transportConnected;
    public bool IsHighRateReady => IsRunning && transportConnected && rateAccepted;
    public event Action? ConnectionStateChanged;

    private void SetConnectionPhase(Pro2ConnectionPhase phase)
    {
        connectionPhase = phase;
        ConnectionStateChanged?.Invoke();
    }

    public void RecheckLiveRate()
    {
        bool recovered = false;
        bool downgraded = false;
        string windowMessage = "";
        Win10BleDiagnosticSamples? initialSamples = null;
        bool completingInitial = false;
        // Run once from the live guard, after returning control to the caller.
        if (initialRateVerificationPending && checkInitialPreference && !IsReadingNfc &&
            device is { } owner && connectionProgress is { } progress)
        {
            checkInitialPreference = false;
            try { ReassertInitialPreferenceIfNeeded(owner, progress); }
            catch (Exception error) { progress.Report("[BLE_INPUT] preference_check=" + error.GetType().Name); }
        }
        lock (gate)
        {
            if (!IsRunning || !transportConnected) return;
            long now = Stopwatch.GetTimestamp();
            if (liveRateProbeTicks == 0 || fd2InputNotifyCount < liveRateProbeRaw ||
                fd2InputParsedCount < liveRateProbeParsed)
            {
                liveRateProbeTicks = now;
                liveRateProbeRaw = fd2InputNotifyCount;
                liveRateProbeParsed = fd2InputParsedCount;
                liveNotifyGaps.Reset();
                rateStability.Reset();
                return;
            }
            double seconds = Stopwatch.GetElapsedTime(liveRateProbeTicks, now).TotalSeconds;
            if (seconds < 5) return;
            double rawHz = (fd2InputNotifyCount - liveRateProbeRaw) / seconds;
            double parsedHz = (fd2InputParsedCount - liveRateProbeParsed) / seconds;
            liveParsedRateHz = parsedHz;
            liveFd2RateHz = rawHz;
            liveRateMeasuredTicks = now;
            windowMessage = "[PRO2_BLE_RATE_WINDOW] seconds=" + seconds.ToString("F2") +
                " fd2_hz=" + rawHz.ToString("F2") + " parsed_hz=" + parsedHz.ToString("F2") +
                " " + liveNotifyGaps.SummarizeAndReset(out lastLiveGapSummary);
            rateStability.ObserveWindow(new(liveRateProbeTicks, now,
                fd2InputNotifyCount - liveRateProbeRaw, fd2InputParsedCount - liveRateProbeParsed, lastLiveGapSummary));
            BleRateStabilitySnapshot health = rateStability.Snapshot(now);
            windowMessage += " health=" + health.State + " health_threshold_hz=" + health.HighRateThresholdHz +
                " good_windows=" + health.ConsecutiveGoodWindows + " low_windows=" + health.ConsecutiveLowWindows +
                " measured_seconds=" + health.ValidMeasuredSeconds.ToString("F1");
            liveRateProbeTicks = now;
            liveRateProbeRaw = fd2InputNotifyCount;
            liveRateProbeParsed = fd2InputParsedCount;
            if (fastMinimumIntervalAdmitted)
            {
                fastMinimumIntervalLowWindows = rawHz < BleFastConnectionPolicy.WarmHighCandidateMinimumHz ||
                    parsedHz < BleFastConnectionPolicy.WarmHighCandidateMinimumHz ? Math.Min(2, fastMinimumIntervalLowWindows + 1) : 0;
                windowMessage += " minimum_interval_retained=true below120_windows=" + fastMinimumIntervalLowWindows;
            }
            completingInitial = initialRateVerificationPending;
            double minimum = Pro2GameplayRatePolicy.HighRateAcceptanceHz;
            if (rawHz >= minimum && parsedHz >= minimum &&
                Stopwatch.GetElapsedTime(lastParsedNotifyTicks, now).TotalMilliseconds < 500)
            {
                recovered = !rateAccepted;
                rateAccepted = true;
                lastPerformanceWarning = "";
                lastPerformanceFailure = "";
                linkRateClass = "133hz";
                if (fastMinimumIntervalAdmitted) compatibilityOptimizationSummary = "真实输入已达 133Hz 级 · 保持 7.5ms";
            }
            else
            {
                downgraded = rateAccepted;
                rateAccepted = false;
                linkRateClass = "rate_limited";
                lastPerformanceWarning = "真实输入速率未达标：" + windowMessage;
                if (fastMinimumIntervalAdmitted && rawHz >= 120 && parsedHz >= 120)
                    compatibilityOptimizationSummary = "当前输入可游玩 · 保持 7.5ms，继续观察，不重复轮测";
            }
            if (completingInitial)
            {
                initialSamples = startupRateCapture?.Snapshot(now, true, transportConnected);
                startupRateCapture = null;
                compatibilityOptimizationSummary = rateAccepted ? "已确认高速输入" :
                    Math.Min(rawHz, parsedHz) >= Pro2GameplayRatePolicy.RecommendedMinimumHz
                    ? "按实际速率转发，可优化蓝牙" : "输入速率偏低，建议优化蓝牙";
                windowMessage += " first_passive_window=true high=" + rateAccepted;
            }
        }
        if (completingInitial)
        {
            try { FinishPassiveInputCheck(initialSamples); }
            catch (Exception error)
            {
                connectionProgress?.Report("[BLE_INPUT] passive_check_error=" + error.GetType().Name + " input_retained=true");
            }
            finally { initialRateVerificationPending = false; }
        }
        connectionProgress?.Report(windowMessage);
        connectionProgress?.Report(protocolAudit.Summary(Stopwatch.GetTimestamp()));
        if (rumbleTransportMetrics.TrySnapshot(Stopwatch.GetTimestamp(), out string rumbleWindow))
        {
            connectionProgress?.Report("[PRO2_RUMBLE_TRANSPORT] " + rumbleWindow +
                " pacer=" + rumblePacerBackend +
                " fd2_hz=" + liveFd2RateHz.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            connectionProgress?.Report("[PRO2_RUMBLE_QUEUE] " + rumbleQueue.Telemetry);
            lock (writeGate)
                connectionProgress?.Report("[PRO2_RUMBLE_HOLD] " + ordinaryRumbleHold.Telemetry);
        }
        if (downgraded || (completingInitial && !rateAccepted)) SetConnectionPhase(Pro2ConnectionPhase.RateLimited);
        if (recovered)
        {
            SetConnectionPhase(Pro2ConnectionPhase.Ready);
            connectionProgress?.Report("[PRO2_BLE_LINK] live rate recovered; virtual output may start without reconnect.");
        }
        if (!downgraded && !recovered) ConnectionStateChanged?.Invoke();
    }

    public Task<bool> WaitForInputAsync(TimeSpan timeout, CancellationToken token) =>
        inputSignal.WaitAsync(timeout, token);
    private static readonly Guid NotifyFd2Uuid = Guid.Parse("ab7de9be-89fe-49ad-828f-118f09df7fd2");
    private static readonly Guid NotifyLegacyUuid = Guid.Parse("7492866c-ec3e-4619-8258-32755ffcc0f8");
    private static readonly Guid AckUuid = Guid.Parse("c765a961-d9d8-4d36-a20a-5315b111836a");
    private static readonly Guid CmdUuid = Guid.Parse("649d4ac9-8eb7-4e6c-af44-1ea54fe5f005");
    private static readonly Guid RumbleUuid = Guid.Parse("cc483f51-9258-427d-a939-630c31f72b05");
    private static readonly Guid ClientConfigurationDescriptorUuid =
        Guid.Parse("00002902-0000-1000-8000-00805f9b34fb");
    private const ushort NintendoCompanyId = 0x0553;
    private const ushort RequestedFd2ReportRateHz = 133;
    private const ushort FastestLegacyConnectionIntervalUnits = 6;
    private const ushort MinimumAcceptedConnectionIntervalUnits = 12;
    private const double MinimumTargetNotifyRateHz = 62.0;
    private const double MinimumUsableNotifyRateHz = 10.0;
    private const uint MinimumUsableNotifications = 8;
    private const double FastNotifyRateHz = 115.0;

    private static readonly byte[][] InitCommands =
    [
        [0x03, 0x91, 0x01, 0x0d, 0x00, 0x08, 0x00, 0x00, 0x01, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff],
        [0x07, 0x91, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00],
        [0x16, 0x91, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00],
        [0x15, 0x91, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00],
        [0x0c, 0x91, 0x01, 0x02, 0x00, 0x04, 0x00, 0x00, 0xff, 0x00, 0x00, 0x00],
        [0x11, 0x91, 0x01, 0x03, 0x00, 0x00, 0x00, 0x00],
        [0x0a, 0x91, 0x01, 0x08, 0x00, 0x14, 0x00, 0x00, 0x01, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x35, 0x00, 0x46, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00],
        [0x0c, 0x91, 0x01, 0x04, 0x00, 0x04, 0x00, 0x00, 0xff, 0x00, 0x00, 0x00],
        [0x03, 0x91, 0x01, 0x0a, 0x00, 0x04, 0x00, 0x00, 0x09, 0x00, 0x00, 0x00],
        [0x10, 0x91, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00],
        [0x01, 0x91, 0x01, 0x0c, 0x00, 0x00, 0x00, 0x00],
        [0x01, 0x91, 0x01, 0x01, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00],
        [0x09, 0x91, 0x01, 0x07, 0x00, 0x08, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00],
        [0x02, 0x91, 0x01, 0x04, 0x00, 0x08, 0x00, 0x00, 0x09, 0x7e, 0x00, 0x00, 0xa8, 0x30, 0x01, 0x00],
        [0x02, 0x91, 0x01, 0x04, 0x00, 0x08, 0x00, 0x00, 0x09, 0x7e, 0x00, 0x00, 0xe8, 0x30, 0x01, 0x00],
    ];

    // BLE flash reads return nine data bytes per ACK, so multi-byte factory
    // calibration structures must be read in consecutive chunks.
    private static readonly (uint BaseAddress, int Length)[] ImuCalibrationBlocks =
    [
        (0x00013040, 16),
        (0x00013100, 24),
    ];

    private readonly object gate = new();
    private Pro2FirmwareInfo? firmwareInfo;
    public Pro2FirmwareInfo? FirmwareInfo { get { lock (gate) return firmwareInfo; } }
    private readonly object writeGate = new();
    private readonly Pro2HidReportParser parser = new();
    private readonly Pro2InputStabilityOptions inputStabilityOptions =
        Pro2InputStabilityOptions.Default;
    private readonly Pro2InputStabilityFilter inputStability;
    private readonly Pro2Fd2SpikeRecorder spikeRecorder;
    private readonly Pro2Fd2ResearchRecorder researchRecorder;
    private readonly Pro2SequentialInputQueue sequentialInput = new();
    private readonly List<BleCandidate> lastCandidates = [];
    private BluetoothLEAdvertisementWatcher? watcher;
    private BluetoothLEDevice? device;
    private readonly List<GattDeviceService> ownedGattServices = [];
    private GattSession? gattSession;
    private BluetoothLEPreferredConnectionParametersRequest? connectionParametersRequest;
    private Win11CustomConnectionParameters? customConnectionParameters;
    private readonly bool customConnectionParameterExperiment =
        Win11CustomConnectionParameters.IsCliRequested(Environment.GetCommandLineArgs());
    private GattCharacteristic? commandCharacteristic;
    private GattCharacteristic? fd2Characteristic;
    private GattCharacteristic? legacyCharacteristic;
    private GattCharacteristic? ackCharacteristic;
    private GattCharacteristic? rumbleCharacteristic;
    private Pro2CommandAckWaiter? pendingCommandAck;
    private GamepadState latest = GamepadState.Neutral();
    private DateTimeOffset latestAt;
    private uint updates;
    private uint rawNotifyCount;
    private uint primaryInputNotifyCount;
    private uint fd2InputNotifyCount;
    private uint primaryInputParsedCount;
    private uint fd2InputParsedCount;
    private uint parseFailCount;
    private uint axisSpikeRejectCount;
    private long firstRawNotifyTicks;
    private long lastRawNotifyTicks;
    private long lastRawNotifyGapTicks;
    private long maxRawNotifyGapTicks;
    private long firstPrimaryInputTicks;
    private long lastPrimaryInputTicks;
    private long lastPrimaryInputGapTicks;
    private long maxPrimaryInputGapTicks;
    private long firstFd2InputTicks;
    private long lastFd2InputTicks;
    private long lastFd2InputGapTicks;
    private long maxFd2InputGapTicks;
    private long firstParsedNotifyTicks;
    private long lastParsedNotifyTicks;
    private long lastParsedNotifyGapTicks;
    private long maxParsedNotifyGapTicks;
    private byte rumblePacketId;
    private CancellationTokenSource? rumbleWriterCts;
    private SemaphoreSlim? rumbleSignal;
    private Task? rumbleWriterTask;
    private Pro2BatteryStatus? batteryStatus;
    private long batteryStatusTicks;
    private volatile string batteryLevelReadStatus = "not_attempted";
    public string BatteryLevelReadStatus => batteryLevelReadStatus;
    private readonly bool initialBatterySnapshotTest =
        Pro2InitialBatterySnapshot.IsRequested(Environment.GetCommandLineArgs());
    private Pro2ChargeStatus? chargeStatus;
    private long chargeStatusTicks;
    private readonly Pro2RumbleOutputQueue rumbleQueue = new();
    private readonly NativeRumbleTransportMetrics rumbleTransportMetrics = new();
    private readonly OrdinaryRumbleHoldState ordinaryRumbleHold = new();
    private volatile string rumblePacerBackend = "not_started";
    private uint rumbleNativeQueuedCount;
    private uint rumbleNativeWrittenCount;
    private uint rumbleNativeMismatchCount;
    private uint rumbleNativeScaledCount;
    private GamepadState rawState = GamepadState.Neutral();
    private GamepadState filteredState = GamepadState.Neutral();
    private DateTimeOffset rawStateAt;
    private DateTimeOffset filteredStateAt;
    private uint rumbleQueuedCount;
    private uint rumbleWrittenCount;
    private uint rumbleCoalescedCount;
    private uint rumbleFailureCount;
    private uint inputGap45Count;
    private uint inputGap250Count;
    private uint inputGap750Count;
    private ulong notifyHandlerCount;
    private long notifyHandlerTotalTicks;
    private long notifyHandlerMaxTicks;
    private uint notifyHandlerOver1MsCount;
    private uint notifyHandlerOver4MsCount;
    private uint notifyHandlerOver8MsCount;
    private RumbleGainProfile rumbleGain = RumbleGainProfile.Unity;
    private StickProcessingMode stickProcessingMode = StickProcessingOption.Default.Mode;
    private string status = "未连接真实 Pro2 BLE。";
    private string lastScanDiagnostic = "";
    private string connectedLabel = "";
    private string connectedAddress = "";
    private BluetoothAddressType connectedAddressType;
    private string lastNotifySummary = "";
    private string lastParseSource = "";
    private long lastNotifySummaryTicks;
    private int primaryInputLastLength;
    private int fd2InputLastLength;
    private bool primaryInputFirstPacketLogged;
    private bool fd2FirstParseFailureLogged;
    private GamepadState latestPrimaryControls = GamepadState.Neutral();
    private GamepadState latestFd2Motion = GamepadState.Neutral();
    private long latestPrimaryControlsTicks;
    private long latestFd2MotionTicks;
    private string connectionPreferenceStatus = "not_requested";
    private ushort connectionIntervalUnits;
    private ushort connectionLatency;
    private ushort connectionLinkTimeout;
    private string lastConnectionParametersSummary = "";
    private string gattSelectionMode = "not_scanned";
    private string gattDiscoverySummary = "";
    private string fd2ReportRateStatus = "not_requested";
    private ushort fd2ReportRateDescriptorHandle;
    private string fd2ReportRateDescriptorUuid = "";
    private string fd2ReportRateValueBefore = "not_read";
    private string fd2ReportRateValueAfter = "not_read";
    private Win10BleDiagnosticCapture? activeBleDiagnosticCapture;
#if PRO2_OUTPUT_ISOLATION_EXPERIMENT
    private BleNotifyLayerProbe? notifyLayerProbe;

    internal void BeginNotifyLayerProbe(BleNotifyLayerProbe probe)
    {
        if (Interlocked.CompareExchange(ref notifyLayerProbe, probe, null) != null)
            throw new InvalidOperationException("A notify layer capture is already active.");
    }

    internal void EndNotifyLayerProbe(BleNotifyLayerProbe probe)
    {
        Interlocked.CompareExchange(ref notifyLayerProbe, null, probe);
        probe.Stop(Stopwatch.GetTimestamp());
    }
#endif
    private BleTrialMeasurement? win11BeforeParameters;
    private BleTrialMeasurement? win11AfterCustomParameters;
    private string win11ParameterRouteStatus = "not_evaluated";
    private IProgress<string>? connectionProgress;
    private string linkRateClass = "unknown";
    private string lastPerformanceFailure = "";
    private string lastPerformanceWarning = "";
    private double lastViiperPushHz;
    private ulong axisSpikeLogCount;
    private long asyncProgressDroppedCount;
    private bool researchCaptureLogged;
    private bool disconnectSignalCaptured;
    private Pro2BleDisconnectSignal? pendingDisconnectSignal;
    private long connectionSequence;

    public Pro2BleInputSource()
    {
        inputStability = new Pro2InputStabilityFilter(inputStabilityOptions);
        spikeRecorder = new Pro2Fd2SpikeRecorder(inputStabilityOptions);
        researchRecorder = new Pro2Fd2ResearchRecorder();
    }

    public event Action<Pro2BleDisconnectSignal>? DisconnectDetected;

    public bool IsRunning { get; private set; }
    public bool IsOutputReady =>
        IsRunning && !IsReadingNfc &&
        rumbleCharacteristic != null &&
        rumbleWriterTask is { IsCompleted: false };
    public bool IsPerformanceDegraded
    {
        get { lock (gate) return !string.IsNullOrWhiteSpace(lastPerformanceWarning); }
    }
    public string LinkRateClass
    {
        get { lock (gate) return linkRateClass; }
    }

    public string Status
    {
        get
        {
            lock (gate)
            {
                if (IsRunning && latestAt != default && updates > 0)
                {
                    return "真实 Pro2 BLE live，updates=" + updates +
                           " source=" + lastParseSource +
                           " raw_notify=" + rawNotifyCount + " " +
                           BuildMetricsSummaryNoLock();
                }

                return status;
            }
        }
        private set { lock (gate) status = value; }
    }

    public string LastScanDiagnostic
    {
        get { lock (gate) return lastScanDiagnostic; }
        private set { lock (gate) lastScanDiagnostic = value; }
    }

    public string ConnectedAddress
    {
        get { lock (gate) return connectedAddress; }
    }
    public BluetoothAddressType ConnectedAddressType
    {
        get { lock (gate) return connectedAddressType; }
    }

    public bool TryConsumeDisconnectSignal(out Pro2BleDisconnectSignal signal)
    {
        lock (gate)
        {
            if (pendingDisconnectSignal == null)
            {
                signal = default!;
                return false;
            }

            signal = pendingDisconnectSignal;
            pendingDisconnectSignal = null;
            return true;
        }
    }

    public Pro2BleDisconnectSignal CreateInputTimeoutDisconnectSignal(TimeSpan age)
    {
        AuditSessionEnd("fd2_input_timeout");
        lock (gate)
        {
            return CreateDisconnectSignalNoLock(
                detector: "fd2_input_timeout",
                bluetoothError: null,
                ageOverride: age,
                forceAbnormal: true);
        }
    }

    public string MetricsSummary
    {
        get
        {
            lock (gate)
            {
                return BuildMetricsSummaryNoLock();
            }
        }
    }

    public double CurrentParsedRateHz
    {
        get
        {
            lock (gate)
            {
                if (lastParsedNotifyTicks == 0 ||
                    Stopwatch.GetElapsedTime(lastParsedNotifyTicks).TotalMilliseconds >= 500) return 0;
                if (liveRateMeasuredTicks != 0 &&
                    Stopwatch.GetElapsedTime(liveRateMeasuredTicks).TotalSeconds <= 15)
                    return liveParsedRateHz;
                double primaryRate = SampleRate(
                    primaryInputParsedCount,
                    firstPrimaryInputTicks,
                    lastPrimaryInputTicks);
                double fd2Rate = SampleRate(
                    fd2InputParsedCount,
                    firstFd2InputTicks,
                    lastFd2InputTicks);
                return Math.Max(primaryRate, fd2Rate);
            }
        }
    }

    public double RumbleGain => RumbleProfile.Master;
    public RumbleGainProfile RumbleProfile
    {
        get
        {
            lock (writeGate)
            {
                return rumbleGain;
            }
        }
    }

    public void SetRumbleGain(double value) => SetRumbleGain(new RumbleGainProfile(value));

    public void SetRumbleGain(RumbleGainProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (writeGate)
        {
            var old = rumbleGain;
            rumbleGain = profile;
            if (old.SameOutput(profile)) return;
            ordinaryRumbleHold.Invalidate();
            if (rumbleWriterTask is { IsCompleted: false } && rumbleSignal != null &&
                rumbleQueue.StopForGainChange(Stopwatch.GetTimestamp(), ordinaryRumbleHold.Revision))
            {
                rumbleQueuedCount++;
                try { rumbleSignal.Release(); } catch (SemaphoreFullException) { }
            }
        }
    }

    private StickDeadzoneSettings outputSticks = new();

    public void SetStickDeadzones(StickDeadzoneSettings settings)
    {
        lock (gate)
        {
            outputSticks = settings.Normalize();
            parser.SetStickDeadzones(outputSticks);
        }
    }

    public void SetStickProcessingMode(StickProcessingMode mode)
    {
        lock (gate)
        {
            if (stickProcessingMode == mode)
            {
                return;
            }

            stickProcessingMode = mode;
            inputStability.Reset();
            rawState = GamepadState.Neutral();
            filteredState = GamepadState.Neutral();
        }
    }

    public IReadOnlyList<string> DescribeCandidates()
    {
        lock (lastCandidates)
        {
            return lastCandidates.Select(DescribeCandidate).ToList();
        }
    }

    public async Task<IReadOnlyList<string>> ScanAsync(
        IProgress<string> progress,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        List<BleCandidate> found = await ScanCandidatesAsync(progress, duration, cancellationToken);
        lock (lastCandidates)
        {
            lastCandidates.Clear();
            lastCandidates.AddRange(found);
        }

        return found.Select(DescribeCandidate).ToList();
    }

    public async Task<IReadOnlyList<Pro2ManualCandidate>> ScanManualAsync(IProgress<string> progress,
        IProgress<Pro2ManualCandidate> candidates, CancellationToken cancellationToken)
    {
        // This path lists unmatched BLE advertisements too; the automatic path is unchanged.
        await ReportBluetoothAdapterDiagnosticsAsync(progress);
        var found = await ScanCandidatesCoreAsync(progress, TimeSpan.FromSeconds(8),
            BluetoothLEScanningMode.Active, "manual_active", cancellationToken, true, candidates);
        cancellationToken.ThrowIfCancellationRequested();
        if (!found.Any(c => c.Score >= 30))
        {
            var passive = await ScanCandidatesCoreAsync(progress, TimeSpan.FromSeconds(3),
                BluetoothLEScanningMode.Passive, "manual_passive", cancellationToken, true, candidates);
            found.AddRange(passive);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Pro2ManualCandidate.Sort(found.GroupBy(c => (c.Address, c.AddressType))
            .Select(g => g.OrderByDescending(c => c.Score).ThenByDescending(c => c.Rssi).First())
            .Select(ToManualCandidate));
    }

    private static Pro2ManualCandidate ToManualCandidate(BleCandidate candidate) =>
        new(candidate.Address, candidate.AddressType, candidate.Name, candidate.Rssi,
            candidate.NintendoManufacturer, candidate.Score);

    public Task StartManualAsync(Pro2ManualCandidate candidate, IReadOnlySet<string> excludedAddresses,
        Func<string, Pro2StickCalibrationProfile?>? calibrationResolver, IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!candidate.IsValid || excludedAddresses.Contains(candidate.AddressText))
            throw new InvalidOperationException("此地址无效或已被其他手柄通道占用。");
        if (IsRunning && (!string.Equals(ConnectedAddress, candidate.AddressText, StringComparison.OrdinalIgnoreCase) ||
            ConnectedAddressType != candidate.AddressType))
            throw new InvalidOperationException("请先释放当前 Pro2 连接再尝试另一个地址。");
        return StartAsync(progress, excludedAddresses, null, false, calibrationResolver,
            cancellationToken, candidate);
    }

    public Task StartAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        return StartAsync(
            progress,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            preferredAddresses: null,
            onlyPreferredAddresses: false,
            cancellationToken);
    }

    public Task StartAsync(
        IProgress<string> progress,
        IReadOnlySet<string> excludedAddresses,
        CancellationToken cancellationToken)
    {
        return StartAsync(
            progress,
            excludedAddresses,
            preferredAddresses: null,
            onlyPreferredAddresses: false,
            cancellationToken);
    }

    public Task StartAsync(
        IProgress<string> progress,
        IReadOnlySet<string> excludedAddresses,
        IReadOnlySet<string>? preferredAddresses,
        bool onlyPreferredAddresses,
        CancellationToken cancellationToken)
    {
        return StartAsync(
            progress,
            excludedAddresses,
            preferredAddresses,
            onlyPreferredAddresses,
            stickCalibrationResolver: null,
            cancellationToken);
    }

    public (uint Raw, uint Fd2, uint Parsed, byte Battery, bool Charging, long LastTicks)
        GetCompactCounters()
    {
        lock (gate)
            return (rawNotifyCount, fd2InputNotifyCount, updates,
                latest.BatteryPercent, latest.BatteryCharging, lastParsedNotifyTicks);
    }

    public (GamepadState State, bool Fresh, string Transport, bool HasConnectionLevel, double LevelAgeSeconds,
        bool RuntimeLevel, bool LevelFresh) GetBatterySnapshot()
    {
        lock (gate)
        {
            bool fresh = IsRunning && batteryStatusTicks != 0 &&
                Stopwatch.GetElapsedTime(batteryStatusTicks).TotalSeconds <= 95;
            var state = latest.Clone();
            bool hasConnectionLevel = IsRunning && batteryStatus.HasValue && batteryStatus.Value.HasLevel;
            bool runtimeLevel = hasConnectionLevel && batteryLevelSource == "runtime_notify";
            double age = batteryStatusTicks == 0 ? double.PositiveInfinity :
                Stopwatch.GetElapsedTime(batteryStatusTicks).TotalSeconds;
            bool levelFresh = Pro2RuntimeBatteryPolicy.IsFreshRuntimeLevel(runtimeLevel, age);
            if (hasConnectionLevel) batteryStatus!.Value.ApplyTo(state);
            bool chargeFresh = IsRunning && chargeStatusTicks != 0 &&
                Stopwatch.GetElapsedTime(chargeStatusTicks).TotalSeconds <= 95;
            if (chargeFresh) chargeStatus!.Value.ApplyTo(state);
            else if (!fresh) state.BatteryPowerKnown = false;
            return (state, fresh || chargeFresh,
                runtimeLevel ? "runtime_primary_notify+passive_fd2_voltage_and_charge" :
                initialBatterySnapshotTest ? "initial_only_snapshot+passive_fd2_voltage_and_charge" :
                    "connection_read+passive_fd2_voltage_and_charge",
                hasConnectionLevel, age, runtimeLevel, levelFresh);
        }
    }

    public async Task<Win10BleDiagnosticReport> RunWin10BleDiagnosticAsync(
        TimeSpan duration,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        if (duration < TimeSpan.FromSeconds(10) ||
            duration > TimeSpan.FromSeconds(60))
        {
            throw new ArgumentOutOfRangeException(
                nameof(duration),
                "BLE diagnostic duration must be between 10 and 60 seconds.");
        }

        BluetoothAdapterDiagnosticInfo adapter =
            await Win10BleDiagnostic.CaptureAdapterAsync();
        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
        var capture = new Win10BleDiagnosticCapture(
            Stopwatch.GetTimestamp(),
            startedAtUtc);
        string address;
        ushort descriptorHandle;
        string descriptorUuid;
        string descriptorBefore;
        string descriptorStatus;
        string descriptorAfter;
        BluetoothLEDevice? measuredDevice;
        long measuredConnectionSequence;
        lock (gate)
        {
            if (!IsRunning || !transportConnected || disconnectSignalCaptured || fd2Characteristic == null)
            {
                throw new InvalidOperationException(
                    "真实 Pro2 FD2 Notify 尚未连接，先连接手柄后再运行 BLE Turbo 诊断。");
            }
            if (activeBleDiagnosticCapture != null)
            {
                throw new InvalidOperationException("已有 BLE Turbo 诊断正在运行。");
            }

            activeBleDiagnosticCapture = capture;
            measuredDevice = device;
            measuredConnectionSequence = connectionSequence;
            address = connectedAddress;
            descriptorHandle = fd2ReportRateDescriptorHandle;
            descriptorUuid = fd2ReportRateDescriptorUuid;
            descriptorBefore = fd2ReportRateValueBefore;
            descriptorStatus = fd2ReportRateStatus;
            descriptorAfter = fd2ReportRateValueAfter;
        }

        progress.Report(
            "[BLE_TURBO_TEST] capture_started duration_s=" +
            duration.TotalSeconds.ToString("F0") +
            " move_sticks=optional keep_controller_awake=true");
        try
        {
            await BleMeasurementWindow.WaitUntilElapsedAsync(capture.StartedTicks, duration, cancellationToken);
        }
        catch
        {
            lock (gate)
            {
                if (ReferenceEquals(activeBleDiagnosticCapture, capture))
                {
                    activeBleDiagnosticCapture = null;
                }
            }
            throw;
        }

        Win10BleDiagnosticSamples samples;
        DateTimeOffset completedAtUtc = DateTimeOffset.UtcNow;
        lock (gate)
        {
            bool sameSession = ReferenceEquals(activeBleDiagnosticCapture, capture) &&
                ReferenceEquals(device, measuredDevice) && connectionSequence == measuredConnectionSequence;
            if (!sameSession) capture.MarkInterrupted("connection_replaced_or_stopped");
            bool connectedAtEnd = sameSession && IsRunning && transportConnected && !disconnectSignalCaptured &&
                device?.ConnectionStatus == BluetoothConnectionStatus.Connected;
            samples = capture.Snapshot(Stopwatch.GetTimestamp(), measurementCompleted: true, connectedAtEnd);
            if (ReferenceEquals(activeBleDiagnosticCapture, capture))
            {
                activeBleDiagnosticCapture = null;
            }
        }

        Win10BleDiagnosticReport report = Win10BleDiagnostic.BuildReport(
            samples,
            startedAtUtc,
            completedAtUtc,
            adapter,
            address,
            descriptorHandle,
            descriptorUuid,
            RequestedFd2ReportRateHz,
            descriptorBefore,
            descriptorStatus,
            descriptorAfter);
        var battery = GetBatterySnapshot();
        report = report with
        {
            BatteryLevelAtConnection = batteryLevelAtConnection,
            BatteryLastReadLevel = battery.HasConnectionLevel ? battery.State.BatteryLevel : GamepadState.BatteryUnknown,
            RuntimeBatteryRefreshEnabled = RuntimeBatteryRefreshEnabled,
            RuntimeBatteryRefreshStatus = RuntimeBatteryRefreshStatus,
            RuntimeBatterySuspensionReason = RuntimeBatterySuspensionReason,
            BatteryLevelAgeSeconds = double.IsFinite(battery.LevelAgeSeconds) ? battery.LevelAgeSeconds : -1,
            BatteryVoltageMillivolts = battery.State.BatteryVoltageMillivolts,
            BatteryChargeStateKnown = battery.State.BatteryPowerKnown,
            BatteryCharging = battery.State.BatteryCharging,
            BatteryExternalPower = battery.State.BatteryExternalPower,
            BatteryTransport = battery.Transport,
            ActualConnectionIntervalUnits = connectionIntervalUnits,
            ActualConnectionLatency = connectionLatency,
            ActualLinkTimeoutUnits = connectionLinkTimeout,
            ConnectionPreferenceStatus = connectionPreferenceStatus,
            Custom7p5ExperimentEnabled = customConnectionParameterExperiment,
            Win11ParameterRoute = win11ParameterRouteStatus,
            BeforeParameters = win11BeforeParameters,
            AfterCustomParameters = win11AfterCustomParameters
        };
        foreach (string line in report.ToLogLines())
        {
            progress.Report(line);
        }
        return report;
    }

    private readonly Pro2BleConnectionRecovery connectionRecovery = new();
    private readonly object connectionAttemptCancellationGate=new();
    private CancellationTokenSource? activeConnectionAttempt;
    public void CancelConnectionAttemptForHostSuspend()
    {
        lock(connectionAttemptCancellationGate)activeConnectionAttempt?.Cancel();
    }

    public async Task StartAsync(
        IProgress<string> progress,
        IReadOnlySet<string> excludedAddresses,
        IReadOnlySet<string>? preferredAddresses,
        bool onlyPreferredAddresses,
        Func<string, Pro2StickCalibrationProfile?>? stickCalibrationResolver,
        CancellationToken cancellationToken,
        Pro2ManualCandidate? manualCandidate = null,
        Pro2WakeAdvertisement? wakeAdvertisement = null)
    {
        if (IsRunning)
        {
            progress.Report("[PRO2_BLE] already running: " + Status);
            return;
        }

        CancellationToken callerToken=cancellationToken;
        using var connectionAttempt=CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        lock(connectionAttemptCancellationGate)activeConnectionAttempt=connectionAttempt;
        cancellationToken=connectionAttempt.Token;
        long connectionAttemptStarted = Stopwatch.GetTimestamp();
        BleConnectionAttemptEvidence? previousFailure;
        lock (connectionEvidenceGate)
        {
            previousFailure = lastConnectionFailure;
            connectionEvidence = new();
        }
        try
        {
        cancellationToken.ThrowIfCancellationRequested();
        await StopAsync();
        if (connectionRecovery.IsDraining)
        {
            ConnectionStage("GATT 等待释放", previousFailure?.Address);
            RecordConnectionFailure(connectionRecovery.IsStalled?"gatt_stalled":"gatt_draining", connectionRecovery.PendingDiagnostic);
            Status = connectionRecovery.IsStalled?"旧蓝牙请求长时间未释放，可在首页恢复蓝牙连接。":"正在等待上一轮 Windows 蓝牙连接请求结束，随后自动重试。";
            progress.Report("[PRO2_BLE_RECOVERY] action=wait_for_previous_windows_request "+connectionRecovery.PendingDiagnostic);
            return;
        }
        win11BeforeParameters = null;
        win11AfterCustomParameters = null;
        win11ParameterRouteStatus = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? "native_observation" : "not_applicable_win10";
        rateAccepted = false;
        SetConnectionPhase(manualCandidate == null ? Pro2ConnectionPhase.Scanning : Pro2ConnectionPhase.Connecting);
        lock (gate)
        {
            lastPerformanceFailure = "";
            lastPerformanceWarning = "";
        }
        progress.Report(manualCandidate == null
            ? "[PRO2_BLE] scanning without Windows HID pairing. Wake the Pro2 and keep it near the PC."
            : "[BLE_MANUAL] connecting selected BLE address/type directly; no rescan or Windows HID pairing.");
        progress.Report("[PRO2_STICK] mode=" + StickProcessingModeLabel(stickProcessingMode) +
                        (stickProcessingMode == StickProcessingMode.RawDirect
                            ? " raw direct, no axis hold/ramp/filter on gameplay path."
                            : " stability guard enabled. " + inputStabilityOptions.Summary));
        var preferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (preferredAddresses != null)
        {
            foreach (string address in preferredAddresses) preferred.Add(address);
        }
        bool useWakeAdvertisement = manualCandidate == null && wakeAdvertisement is not null &&
            wakeAdvertisement.IsUsable(excludedAddresses, preferred, onlyPreferredAddresses);
        if (manualCandidate == null && wakeAdvertisement != null &&
            !excludedAddresses.Contains(wakeAdvertisement.Candidate.AddressText) &&
            (!onlyPreferredAddresses || preferred.Count == 0 || preferred.Contains(wakeAdvertisement.Candidate.AddressText)))
        {
            preferred = new(StringComparer.OrdinalIgnoreCase) { wakeAdvertisement.Candidate.AddressText };
            onlyPreferredAddresses = true;
        }
        TimeSpan scanDuration = TimeSpan.FromSeconds(customConnectionParameterExperiment ? 20 : 8);
        long discoveryStarted = Stopwatch.GetTimestamp();
        List<BleCandidate> candidates;
        if (manualCandidate != null)
        {
            await ReportBluetoothAdapterDiagnosticsAsync(progress);
            // Exactly one selected address/type; do not rescan or fall through to another controller.
            candidates = [new(manualCandidate.Address, manualCandidate.AddressType, manualCandidate.Name,
                manualCandidate.Rssi, manualCandidate.NintendoManufacturer, manualCandidate.Score)
                { IsKnownAddressProbe = true, IsManualSelection = true }];
            progress.Report("[BLE_MANUAL] selected=" + manualCandidate.AddressDetail +
                " score=" + manualCandidate.Score + " exclusive=true exact_uuid_gate=true");
        }
        else if (useWakeAdvertisement)
        {
            var wake = wakeAdvertisement!.Candidate;
            candidates = [new(wake.Address, wake.AddressType, wake.Name, wake.Rssi, wake.NintendoManufacturer, wake.Score)
                { IsKnownAddressProbe = true, IsWakeAdvertisement = true }];
            UpdateConnectionEvidence(e => e with { Advertisements = 1, Candidates = 1, ScanModes = "wake_passive",
                ScanTrace = "wake_passive fresh advertisement; reusing observed address/type\n" });
            progress.Report("[PRO2_BLE_RECOVERY] action=use_fresh_wake_advertisement address=" + wake.AddressText +
                " age_ms=" + Stopwatch.GetElapsedTime(wakeAdvertisement.ObservedTicks).TotalMilliseconds.ToString("F0"));
        }
        else candidates = await ScanCandidatesAsync(progress, scanDuration, cancellationToken,
            Pro2DiscoveryPolicy.AllowsEarlyCompletion(Environment.GetCommandLineArgs(), customConnectionParameterExperiment)
                ? new Pro2DiscoveryPolicy(preferred, excludedAddresses, onlyPreferredAddresses) : null);
        progress.Report("[PRO2_CONNECT_TIMING] stage=discovery discovery_ms=" +
            Stopwatch.GetElapsedTime(discoveryStarted).TotalMilliseconds.ToString("F0") +
            " total_ms=" + Stopwatch.GetElapsedTime(connectionAttemptStarted).TotalMilliseconds.ToString("F0") +
            " candidates=" + candidates.Count + " manual=" + (manualCandidate != null));
        if (customConnectionParameterExperiment && candidates.Count == 0)
        {
            foreach (string address in preferred)
            {
                if (excludedAddresses.Contains(address) ||
                    !BleDiagnosticTargetResolver.TryParsePublicAddress(address, out ulong knownAddress)) continue;
                candidates.Add(new BleCandidate(knownAddress, BluetoothAddressType.Public, "<saved-address-unverified>",
                    0, false, 0) { IsKnownAddressProbe = true });
                progress.Report("[BLE_KNOWN_PROBE] no matched advertisement; trying saved public address=" + address +
                    " discovery_timeout_s=10 identity_verified=false init_requires_exact_pro2_uuids=true");
                break; // Diagnostic tests one saved target, not every stale slot.
            }
        }
        if (candidates.Count == 0)
        {
            RecordConnectionFailure("no_candidate");
            Status = "未发现 Pro2。请确认 PRO2 模式并开启配对广播；原因见首页连接诊断。";
            progress.Report("[PRO2_BLE] scan none");
            progress.Report("[PRO2_CONNECT_TIMING] stage=complete result=no_candidate total_ms=" +
                Stopwatch.GetElapsedTime(connectionAttemptStarted).TotalMilliseconds.ToString("F0"));
            return;
        }

        lock (lastCandidates)
        {
            lastCandidates.Clear();
            lastCandidates.AddRange(candidates);
        }

        if (preferred.Count > 0)
        {
            progress.Report("[PRO2_BLE] preferred addresses=" + string.Join(",", preferred) +
                            " only_preferred=" + onlyPreferredAddresses);
        }

        var orderedCandidates = candidates
            .Select(candidate => new
            {
                Candidate = candidate,
                Address = FormatAddress(candidate.Address)
            })
            .OrderByDescending(item => preferred.Contains(item.Address))
            .ThenByDescending(item => item.Candidate.Score)
            .ThenByDescending(item => item.Candidate.Rssi)
            .ToList();

        int skippedNonPreferred = 0;
        int skippedReserved = 0;
        int attemptedCandidates = 0;
        bool retriedServiceDiscovery = false;
        foreach (var item in orderedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BleCandidate candidate = item.Candidate;
            string candidateAddress = item.Address;
            if (onlyPreferredAddresses && preferred.Count > 0 && !preferred.Contains(candidateAddress))
            {
                skippedNonPreferred++;
                continue;
            }
            if (excludedAddresses.Contains(candidateAddress))
            {
                skippedReserved++;
                progress.Report("[PRO2_BLE] skip occupied candidate " + DescribeCandidate(candidate));
                continue;
            }

            progress.Report("[PRO2_BLE] trying " + DescribeCandidate(candidate));
            attemptedCandidates++;
            long candidateStarted = Stopwatch.GetTimestamp();
            try
            {
                Pro2StickCalibrationProfile? stickCalibration =
                    stickCalibrationResolver?.Invoke(candidateAddress);
                string calibrationSummary = parser.SetStickCalibration(stickCalibration);
                progress.Report("[PRO2_STICK_CAL] address=" + candidateAddress +
                                " source=" +
                                (stickCalibration?.CenterCalibrated == true
                                    ? "saved_profile"
                                    : "fixed_1600_fallback") +
                                " " + calibrationSummary);
                bool knownTarget = candidate.IsWakeAdvertisement || preferred.Contains(candidateAddress);
                bool serviceFirst = candidate.IsWakeAdvertisement ||
                    (!candidate.IsManualSelection && knownTarget &&
                    Pro2BleConnectionRecovery.IsServiceFailure(previousFailure, candidateAddress));
                bool connected = await ConnectCandidateAsync(candidate, progress, cancellationToken, serviceFirst);
                BleConnectionAttemptEvidence? failure;
                lock (connectionEvidenceGate) failure = connectionEvidence;
                if (!connected && !retriedServiceDiscovery && !serviceFirst && !candidate.IsManualSelection &&
                    knownTarget && !connectionRecovery.IsDraining &&
                    Stopwatch.GetElapsedTime(candidateStarted) < TimeSpan.FromSeconds(5) &&
                    Pro2BleConnectionRecovery.IsServiceFailure(failure, candidateAddress))
                {
                    retriedServiceDiscovery = true;
                    progress.Report("[PRO2_BLE_RECOVERY] action=retry_same_target trigger=" + failure!.Outcome +
                        " route=service_first address=" + candidateAddress);
                    await CloseCurrentAsync("释放失败连接，重新打开本只 Pro2。");
                    await Task.Delay(750, cancellationToken);
                    connected = await ConnectCandidateAsync(candidate, progress, cancellationToken, serviceFirst: true);
                }
                if (connected)
                {
                    connectedLabel = DescribeCandidate(candidate);
                    lock (gate)
                    {
                        connectedAddress = candidateAddress;
                        connectedAddressType = candidate.AddressType;
                    }
                    Status = "真实 Pro2 BLE 已连接并 live：" + connectedLabel +
                             " / " + MetricsSummary +
                             (string.IsNullOrWhiteSpace(lastPerformanceWarning)
                                 ? ""
                                 : " / 警告：" + lastPerformanceWarning);
                    IsRunning = true;
                    progress.Report("[PRO2_CONNECT_TIMING] stage=complete result=live candidate_ms=" +
                        Stopwatch.GetElapsedTime(candidateStarted).TotalMilliseconds.ToString("F0") +
                        " total_ms=" + Stopwatch.GetElapsedTime(connectionAttemptStarted).TotalMilliseconds.ToString("F0") +
                        " rate_accepted=" + rateAccepted + " address=" + candidateAddress);
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                progress.Report("[PRO2_CONNECT_TIMING] stage=candidate result=cancelled candidate_ms=" +
                    Stopwatch.GetElapsedTime(candidateStarted).TotalMilliseconds.ToString("F0") +
                    " total_ms=" + Stopwatch.GetElapsedTime(connectionAttemptStarted).TotalMilliseconds.ToString("F0"));
                await CloseCurrentAsync("已取消 Pro2 连接。");
                throw;
            }
            catch (TimeoutException ex)
            {
                RecordConnectionFailure("timeout", ex.Message);
                progress.Report("[PRO2_BLE_RECOVERY] timeout=" + ex.Message +
                    " pending_windows_request=" + connectionRecovery.IsDraining);
            }
            catch (Exception ex)
            {
                RecordConnectionFailure(ex is UnauthorizedAccessException ? "AccessDenied" : "exception",
                    ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + " " + ex.Message);
                progress.Report("[PRO2_BLE] connect failed " + DescribeCandidate(candidate) + " / " + ex.Message);
            }

            progress.Report("[PRO2_CONNECT_TIMING] stage=candidate result=not_live candidate_ms=" +
                Stopwatch.GetElapsedTime(candidateStarted).TotalMilliseconds.ToString("F0") +
                " total_ms=" + Stopwatch.GetElapsedTime(connectionAttemptStarted).TotalMilliseconds.ToString("F0") +
                " address=" + candidateAddress);
            UpdateConnectionEvidence(e => e with { CandidateTrace = e.CandidateTrace +
                $"目标 {candidateAddress} · {e.Stage} · {e.Outcome} · {e.Error}\n" });
            await CloseCurrentAsync("候选 BLE 未确认 live，继续尝试下一项。");
            if (connectionRecovery.IsDraining) break;
        }

        if (skippedNonPreferred > 0)
        {
            progress.Report("[PRO2_BLE] skipped non-preferred candidates=" + skippedNonPreferred);
        }
        UpdateConnectionEvidence(e => e with { Excluded = skippedReserved, NonPreferred = skippedNonPreferred });
        if (attemptedCandidates == 0)
            RecordConnectionFailure(skippedReserved > 0 ? "reserved" : "saved_not_seen");
        Status = onlyPreferredAddresses && preferred.Count > 0
            ? "未连接到上次保存的 Pro2 BLE 地址。请唤醒上次那只手柄；如需换新手柄，请手动点击连接。"
            : string.IsNullOrWhiteSpace(lastPerformanceFailure)
                ? "Pro2 连接未完成；失败阶段与系统返回状态见首页连接诊断。"
                : lastPerformanceFailure;
        progress.Report("[PRO2_CONNECT_TIMING] stage=complete result=no_live_candidate total_ms=" +
            Stopwatch.GetElapsedTime(connectionAttemptStarted).TotalMilliseconds.ToString("F0"));
        }
        catch (OperationCanceledException) when (connectionAttempt.IsCancellationRequested&&!callerToken.IsCancellationRequested)
        {
            await CloseCurrentAsync("系统待机：释放本轮连接对象，保留未完成的 Windows 请求追踪。");
            Status="Windows 正在待机，恢复后继续连接。";
            progress.Report("[PRO2_BLE_RECOVERY] action=host_suspend attempt_cancelled=true native_request_cancelled=false "+connectionRecovery.PendingDiagnostic);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            RecordConnectionFailure(ex is UnauthorizedAccessException ? "AccessDenied" : "exception",
                ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + " " + ex.Message);
            throw;
        }
        finally
        {
            lock(connectionAttemptCancellationGate)if(ReferenceEquals(activeConnectionAttempt,connectionAttempt))activeConnectionAttempt=null;
            FinishConnectionEvidence(cancellationToken.IsCancellationRequested, progress);
            progress.Report("[PRO2_CONNECT_TIMING] stage=finished result=" + (IsRunning ? "live" : "not_live") +
                " cancelled=" + cancellationToken.IsCancellationRequested +
                " total_ms=" + Stopwatch.GetElapsedTime(connectionAttemptStarted).TotalMilliseconds.ToString("F0"));
        }
    }

    public bool TryGetLatest(out GamepadState state, out TimeSpan age)
    {
        lock (gate)
        {
            if (!IsRunning || latestAt == default)
            {
                state = GamepadState.Neutral();
                age = TimeSpan.MaxValue;
                return false;
            }

            state = latest.Clone();
            // Only transform owned copies. The idle detector, filter, bias
            // learner and diagnostics continue to use the physical values.
            outputSticks.ApplyOutput(state);
            age = DateTimeOffset.UtcNow - latestAt;
            return true;
        }
    }

    public bool TryGetNext(out GamepadState state, out TimeSpan age)
    {
        lock (gate)
        {
            if (!IsRunning || latestAt == default)
            {
                state = GamepadState.Neutral();
                age = TimeSpan.MaxValue;
                return false;
            }

            if (sequentialInput.TryDequeue(out state, out long arrivalTicks))
            {
                outputSticks.ApplyOutput(state);
                long elapsedTicks = Math.Max(0, Stopwatch.GetTimestamp() - arrivalTicks);
                age = TimeSpan.FromSeconds(elapsedTicks / (double)Stopwatch.Frequency);
                return true;
            }

            state = latest.Clone();
            outputSticks.ApplyOutput(state);
            age = DateTimeOffset.UtcNow - latestAt;
            return true;
        }
    }

    public int PrepareForConsumerSession()
    {
        lock (gate)
        {
            int discardedFrames = sequentialInput.Count;
            sequentialInput.Reset();
            inputSignal.Notify();
            return discardedFrames;
        }
    }

    public bool TryGetNextFresh(out GamepadState state, out TimeSpan age)
    {
        lock (gate)
        {
            if (!IsRunning || latestAt == default ||
                !sequentialInput.TryDequeue(out state, out long arrivalTicks))
            {
                state = GamepadState.Neutral();
                age = TimeSpan.MaxValue;
                return false;
            }

            outputSticks.ApplyOutput(state);
            long elapsedTicks = Math.Max(0, Stopwatch.GetTimestamp() - arrivalTicks);
            age = TimeSpan.FromSeconds(elapsedTicks / (double)Stopwatch.Frequency);
            return true;
        }
    }

    public bool TryGetNewest(
        out GamepadState state,
        out TimeSpan age,
        out int supersededCount)
    {
        lock (gate)
        {
            if (!IsRunning || latestAt == default)
            {
                state = GamepadState.Neutral();
                age = TimeSpan.MaxValue;
                supersededCount = 0;
                return false;
            }

            if (!sequentialInput.TryDequeueRealtimeEdges(
                    out state,
                    out long arrivalTicks,
                    out supersededCount))
            {
                age = TimeSpan.MaxValue;
                return false;
            }

            outputSticks.ApplyOutput(state);
            long elapsedTicks = Math.Max(0, Stopwatch.GetTimestamp() - arrivalTicks);
            age = TimeSpan.FromSeconds(elapsedTicks / (double)Stopwatch.Frequency);
            if (sequentialInput.Count > 0)
            {
                inputSignal.Notify();
            }
            return true;
        }
    }

    public bool TryWriteOutputReport(ReadOnlySpan<byte> report, out string error)
        => QueueOutputReport(report, native: false, out error, "raw02");

    public bool TryWriteOutputPacket(Pro2OutputPacket packet, out string error)
    {
        if (IsOutputReady && Pro2NativeRumbleEncoder.IsEmptyPro1Update(packet)) { error = ""; return true; }
        return QueueOutputReport(packet.Report, packet.PreserveNativePayload, out error, packet.Source, packet.FrequencyClamps);
    }

    private bool QueueOutputReport(ReadOnlySpan<byte> report, bool native, out string error, string source,
        int frequencyClamps = 0)
    {
        error = "";
        if (!IsOutputReady || rumbleCharacteristic == null)
        {
            error = "真实 Pro2 BLE rumble 特征未就绪";
            return false;
        }

        if (report.Length < 33 || report[0] != 0x02)
        {
            error = "不是 Pro2/Switch2 raw02 HID 输出报告";
            return false;
        }

        try
        {
            lock (writeGate)
            {
                if (IsReadingNfc || rumbleWriterTask is not { IsCompleted: false } ||
                    rumbleSignal == null)
                {
                    error = "BLE rumble writer is not running";
                    return false;
                }

                byte[] packet;
                bool encoded;
                long received = Stopwatch.GetTimestamp();
                rumbleTransportMetrics.ObserveSource(report, received, source, native, frequencyClamps);
                if (native)
                {
                    encoded = rumbleQueue.TryEnqueueNative(report, rumbleGain,
                        received, out packet, out error, source);
                    ordinaryRumbleHold.Invalidate();
                }
                else
                {
                    packet = new byte[Pro2BleRumblePacketEncoder.BlePacketSize];
                    encoded = Pro2BleRumblePacketEncoder.TryEncodeRaw02(report,
                        (byte)(rumblePacketId++ & 0x0f), packet, out _, out error, rumbleGain);
                    if (!encoded)
                    {
                        packet = Pro2NativeRumbleEncoder.Neutralize(report);
                        rumbleFailureCount++;
                        error += "; safety_stop_queued=true";
                    }
                    ordinaryRumbleHold.Observe(packet, source, native, encoded);
                    rumbleQueue.Enqueue(packet, false, received, source, safetyStop: !encoded,
                        stateRevision: ordinaryRumbleHold.Revision);
                }
                rumbleQueuedCount++;
                rumbleCoalescedCount = (uint)(rumbleQueue.Replaced + rumbleQueue.AdaptiveDropped);
                if (native)
                {
                    rumbleNativeQueuedCount++;
                    if (!encoded) rumbleFailureCount++;
                    else if (!rumbleGain.IsUnity) rumbleNativeScaledCount++;
                    else if (!report.Slice(1, 32).SequenceEqual(packet.AsSpan(1, 32)))
                        rumbleNativeMismatchCount++;
                }
                try
                {
                    rumbleSignal.Release();
                }
                catch (SemaphoreFullException)
                {
                }
                return encoded;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public async Task StopAsync()
    {
        await CloseCurrentAsync("真实 Pro2 BLE 已停止。");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await spikeRecorder.DisposeAsync();
        await researchRecorder.DisposeAsync();
    }

    public void ReportViiperPushRate(double actualHz)
    {
        if (double.IsNaN(actualHz) || double.IsInfinity(actualHz) || actualHz < 0)
        {
            return;
        }

        lock (gate)
        {
            lastViiperPushHz = actualHz;
        }
    }

    private async Task<bool> ConnectCandidateAsync(
        BleCandidate candidate,
        IProgress<string> progress,
        CancellationToken cancellationToken,
        bool serviceFirst)
    {
        ResetLiveState();
        long connectionStarted = Stopwatch.GetTimestamp();
        BeginProtocolAudit(progress);
        ConnectionStage("打开设备", FormatAddress(candidate.Address));
        SetConnectionPhase(Pro2ConnectionPhase.Connecting);
        BluetoothLEDevice? opened = await connectionRecovery.AwaitAsync(
            BluetoothLEDevice.FromBluetoothAddressAsync(candidate.Address, candidate.AddressType).AsTask(),
            TimeSpan.FromSeconds(10), result => result?.Dispose(), cancellationToken,"open_device");
        if (opened == null)
        {
            RecordConnectionFailure("device_null", "FromBluetoothAddressAsync=null");
            progress.Report("[PRO2_BLE] FromBluetoothAddressAsync returned null.");
            return false;
        }

        device = opened;
        connectionProgress = progress;
        Task<BleAdaptiveEnvironmentKey?>? fastEnvironmentTask = AutoOptimizeBleEnabled &&
            !customConnectionParameterExperiment && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? CaptureFastConnectionEnvironmentAsync(opened, cancellationToken) : null;
        progress.Report("[BLE_COMPATIBILITY] " + BleCompatibilityInspector.Current.Telemetry);
        opened.ConnectionStatusChanged += OnBluetoothConnectionStatusChanged;
        progress.Report("[PRO2_BLE] opened address=" + FormatAddress(candidate.Address) +
                        " name=" + (opened.Name ?? candidate.Name ?? "<unnamed>"));
        if (opened.ConnectionStatus == BluetoothConnectionStatus.Connected) AuditConnectionActive("windows");

        if (!serviceFirst)
        {
            ConnectionStage("打开 GATT 会话");
            await ObserveGattSessionAsync(opened, progress, cancellationToken);
            ObserveWindowsConnectionParameters(opened, progress);
            // Session/GATT operations already await their own completion. Keep
            // the historical pause for isolated diagnostics only.
            if (!StartOnFirstInput && !AutoOptimizeBleEnabled) await Task.Delay(500, cancellationToken);
            if (!candidate.IsManualSelection && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
                BleCompatibilityInspector.Current.Plan.CanRequestPreferredParameters)
                TryRequestWindows11ThroughputPreference(opened, "initial", progress);
        }

        ConnectionStage("GATT 服务发现");
        if (serviceFirst)
            progress.Report("[PRO2_BLE_RECOVERY] route=service_first maintain_after_identity=true address=" +
                FormatAddress(candidate.Address));
        GattDeviceServicesResult services = await connectionRecovery.AwaitAsync(
            opened.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(),
            TimeSpan.FromSeconds(candidate.IsKnownAddressProbe || serviceFirst ? 10 : 20),
            DisposeLateServices, cancellationToken,"service_discovery");
        if (services.Status != GattCommunicationStatus.Success)
        {
            RecordConnectionFailure(services.Status.ToString(), "ATT=" + (services.ProtocolError?.ToString("X2") ?? "none"));
            progress.Report("[PRO2_BLE] service discovery failed status=" + services.Status);
            return false;
        }

        ownedGattServices.AddRange(services.Services);
        ConnectionStage("GATT 特征发现");
        await DiscoverGattChannelsAsync(services.Services, progress, cancellationToken);
        if (candidate.IsKnownAddressProbe || serviceFirst)
        {
            bool exactPro2 = commandCharacteristic?.Uuid == CmdUuid && ackCharacteristic?.Uuid == AckUuid &&
                fd2Characteristic?.Uuid == NotifyFd2Uuid;
            if (!BleDiagnosticTargetResolver.CanInitializeUnadvertisedTarget(exactPro2))
            {
                progress.Report("[BLE_KNOWN_PROBE] rejected: exact Pro2 cmd/ack/FD2 UUIDs not verified; init_commands_sent=false");
                RecordConnectionFailure("channels_missing", "exact UUID verification failed");
                return false;
            }
            progress.Report("[BLE_KNOWN_PROBE] identity_verified=true via exact Pro2 cmd/ack/FD2 UUIDs; starting normal initialization.");
        }
        if (serviceFirst)
        {
            ConnectionStage("打开 GATT 会话");
            await ObserveGattSessionAsync(opened, progress, cancellationToken);
            ObserveWindowsConnectionParameters(opened, progress);
        }
        if ((candidate.IsManualSelection || serviceFirst) && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
            BleCompatibilityInspector.Current.Plan.CanRequestPreferredParameters)
            TryRequestWindows11ThroughputPreference(opened, "initial", progress);
        transportConnected = true;
        SetConnectionPhase(Pro2ConnectionPhase.Initializing);

        progress.Report("[PRO2_BLE] gatt chars cmd=" + DescribeCharacteristic(commandCharacteristic) +
                        " ack=" + DescribeCharacteristic(ackCharacteristic) +
                        " fd2=" + DescribeCharacteristic(fd2Characteristic) +
                        " legacy=" + DescribeCharacteristic(legacyCharacteristic) +
                        " rumble=" + DescribeCharacteristic(rumbleCharacteristic) +
                        " mode=" + gattSelectionMode);

        if (commandCharacteristic == null || ackCharacteristic == null ||
            (fd2Characteristic == null && legacyCharacteristic == null))
        {
            RecordConnectionFailure("channels_missing", "cmd=" + (commandCharacteristic != null) + " ack=" + (ackCharacteristic != null) +
                " fd2=" + (fd2Characteristic != null));
            progress.Report("[PRO2_BLE] required GATT chars missing cmd=" + (commandCharacteristic != null) +
                            " ack=" + (ackCharacteristic != null) +
                            " fd2=" + (fd2Characteristic != null) +
                            " legacy=" + (legacyCharacteristic != null) +
                            " rumble=" + (rumbleCharacteristic != null));
            return false;
        }

        if (commandCharacteristic.Uuid == CmdUuid && ackCharacteristic.Uuid == AckUuid &&
            fd2Characteristic?.Uuid == NotifyFd2Uuid)
            await PrepareFastConnectionAsync(opened, fastEnvironmentTask, progress, cancellationToken);

#if PRO2_WIRELESS_AUDIO_EXPERIMENT
        // Opt-in, independently compiled diagnostic only. The production build
        // does not compile this hook or the experimental partial implementing it.
        await ApplyLegacyServiceBeforeInitializationAsync(progress, cancellationToken);
#endif
        ackCharacteristic.ValueChanged += OnAckValueChanged;
        ConnectionStage("ACK 通知订阅");

        if (!await SubscribeAsync(ackCharacteristic, "ack", progress, cancellationToken))
        {
            return false;
        }

        for (int i = 0; i < InitCommands.Length; i++)
        {
            ConnectionStage("初始化命令 " + i);
            byte[] initCommand = InitCommands[i];
            if (!BleInitAuditPolicy.ShouldSend(initCommand, sessionSkipUsbInitialization))
            {
                AuditControl("init_skipped index=" + i + " " + BleInitAuditPolicy.CommandIdentity(initCommand) +
                    " reason=" + (initCommand[0] == 0x15 ? "no_pairing_commit_on_ble" : "usb_init_comparison") + " sent=false");
                continue;
            }
            long initStarted = Stopwatch.GetTimestamp();
            var currentAck = new Pro2CommandAckWaiter(ackCharacteristic!, initCommand);
            System.Threading.Volatile.Write(ref pendingCommandAck, currentAck);
            GattCommunicationStatus write = await WriteCharacteristicWithRetryAsync(
                commandCharacteristic,
                InitCommands[i],
                "init-" + i,
                progress,
                cancellationToken);
            if (write != GattCommunicationStatus.Success)
            {
                RecordConnectionFailure(write.ToString(), "init=" + i);
                progress.Report("[PRO2_BLE] init write failed index=" + i + " status=" + write);
                return false;
            }

            Task completed = await Task.WhenAny(currentAck.Task, Task.Delay(1500, cancellationToken));
            System.Threading.Interlocked.CompareExchange(ref pendingCommandAck, null, currentAck);
            cancellationToken.ThrowIfCancellationRequested();
            if (completed != currentAck.Task)
            {
                AuditControl("init_ack_timeout index=" + i + " " + BleInitAuditPolicy.CommandIdentity(initCommand) +
                    " elapsed_ms=" + Stopwatch.GetElapsedTime(initStarted).TotalMilliseconds.ToString("F1") + " continuing=true");
                progress.Report("[PRO2_BLE] init ACK timeout index=" + i + "; continuing cautiously.");
            }
            else
            {
                byte[] reply = currentAck.Task.Result;
                AuditControl("init_ack index=" + i + " expected_" + BleInitAuditPolicy.CommandIdentity(initCommand) +
                    " reply_" + BleInitAuditPolicy.CommandIdentity(reply) +
                    " identity_match=" + BleInitAuditPolicy.AckMatches(initCommand, reply) +
                    " ack=" + (reply.Length >= 8 ? "0x" + reply[5].ToString("X2") : "short") +
                    " elapsed_ms=" + Stopwatch.GetElapsedTime(initStarted).TotalMilliseconds.ToString("F1") +
                    " legacy_waiter_behavior_unchanged=true");
                if (i == 0 || i == InitCommands.Length - 1)
                    progress.Report("[PRO2_BLE] init ACK index=" + i + " len=" + reply.Length);
            }
        }

        foreach ((uint baseAddress, int length) in ImuCalibrationBlocks)
        {
            await ReadAndLogImuCalibrationBlockAsync(
                commandCharacteristic,
                baseAddress,
                length,
                progress,
                cancellationToken);
        }

        if (fd2Characteristic != null)
        {
            if (!await CaptureInitialBatteryAsync(progress, cancellationToken)) return false;
            await ConfigureFd2ReportRateAsync(
                fd2Characteristic,
                progress,
                cancellationToken);
        }

        System.Threading.Volatile.Write(ref pendingCommandAck, null);
        if (fd2Characteristic == null)
        {
            RecordConnectionFailure("channels_missing", "FD2 absent");
            progress.Report("[PRO2_FD2_INPUT] required FD2 characteristic is missing; refusing a controls-only connection without IMU.");
            return false;
        }

        // Each subscription owns its completion signal. An in-flight callback from a
        // previous connection must not publish a frame into the new session.
        var firstFrame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) firstCommittedFd2 = firstFrame;
        fd2Handler = (sender, args) => OnNotifyValueChanged(sender, args, firstFrame);
        fd2Characteristic.ValueChanged += fd2Handler;
        ConnectionStage("FD2 通知订阅");
        if (!await SubscribeAsync(fd2Characteristic, "fd2-exclusive", progress, cancellationToken))
        {
            fd2Characteristic.ValueChanged -= fd2Handler;
            fd2Handler = null;
            return false;
        }

        progress.Report("[PRO2_FD2_INPUT] exclusive FD2 enabled; waiting for a parsed report with live IMU.");
        ConnectionStage("FD2 输入验收");
        if (await WaitForFd2MotionAsync(firstFrame.Task, TimeSpan.FromSeconds(6), cancellationToken))
        {
            progress.Report("[BLE_CONNECT_TIMING] first_fd2_ms=" +
                Stopwatch.GetElapsedTime(connectionStarted).TotalMilliseconds.ToString("F0") +
                " scope=opened_candidate_to_live_fd2 scan_excluded=true");
            bool interactive = StartOnFirstInput && !customConnectionParameterExperiment;
            if (!interactive) SetConnectionPhase(Pro2ConnectionPhase.Measuring);
            if (!interactive && !await EnsureUsableBlePerformanceAsync(progress, cancellationToken))
            {
                RecordConnectionFailure(transportConnected?"input_rate_below_live":"link_disconnected",MetricsSummary);
                progress.Report("[FD2_ACCEPTANCE] result=rejected transport_connected="+transportConnected+" "+MetricsSummary);
                return false;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!transportConnected || !ReferenceEquals(device, opened))
            {
                RecordConnectionFailure("link_disconnected","Windows reported disconnection after FD2 measurement.");
                return false;
            }

            if (!CommitFirstLiveFrame(firstFrame, interactive)) return false;
            if (interactive)
            {
                progress.Report("[BLE_INPUT] first_frame=true wake=" + candidate.IsWakeAdvertisement +
                    " rate_wait_skipped=true passive_check=true high_verified=false synthetic_reports=0");
            }
            SetConnectionPhase(rateAccepted ? Pro2ConnectionPhase.Ready : Pro2ConnectionPhase.RateLimited);
            progress.Report("[BLE_CONNECT_TIMING] usable_input_ms=" +
                Stopwatch.GetElapsedTime(connectionStarted).TotalMilliseconds.ToString("F0") +
                " scope=opened_candidate_to_usable_input scan_excluded=true");
            StartRumbleWriter(progress);
            StartRuntimeBatteryRefresh(progress);
            LogBatteryTransport(progress);
            progress.Report("[PRO2_BLE_REPORT_RATE] requested_hz=" + RequestedFd2ReportRateHz +
                            " negotiation=" + fd2ReportRateStatus +
                            " effective_rate_class=" + LinkRateClass +
                            " parsed_hz=" + CurrentParsedRateHz.ToString("F1"));
            progress.Report("[PRO2_BLE] FD2 live input confirmed updates=" + updates +
                            " fd2_notify=" + fd2InputNotifyCount +
                            " gyro_valid=" + latestFd2Motion.GyroValid +
                            " accel_valid=" + latestFd2Motion.AccelValid +
                            " rumble=" + (rumbleCharacteristic != null) +
                            " " + MetricsSummary);
            return true;
        }

        RecordConnectionFailure("notify_timeout", "raw=" + rawNotifyCount + " parsed=" + fd2InputParsedCount);
        progress.Report("[PRO2_FD2_INPUT] no parsed FD2 IMU within timeout; connection rejected instead of exposing a gyro-less virtual controller. raw_notify=" + rawNotifyCount +
                        " parse_fail=" + parseFailCount +
                        " last=" + lastNotifySummary);
        if (rawNotifyCount == 0)
        {
            progress.Report("[PRO2_BLE] notify subscription succeeded but Windows did not deliver any input notification. Try waking the controller again or power-cycling Bluetooth.");
        }
        else if (parseFailCount > 0)
        {
            progress.Report("[PRO2_BLE] notifications arrived but parser rejected them; keep this log for protocol mapping.");
            return false;
        }

        return false;
    }

    private void LogBatteryTransport(IProgress<string> progress)
    {
        progress.Report("[PRO2_BATTERY] transport=" + (initialBatterySnapshotTest ? "initial_only_snapshot" : "connection_read") +
            "+passive_fd2; runtime_refresh=" + RuntimeBatteryRefreshEnabled +
            "; runtime_interval_s=120; runtime_primary=fresh_first_notify_then_verified_none; voltage_and_charge=FD2.");
    }

    private async Task<bool> CaptureInitialBatteryAsync(IProgress<string> progress, CancellationToken token)
    {
        if (Environment.GetCommandLineArgs().Contains("--battery-snapshot-off-test", StringComparer.OrdinalIgnoreCase))
        {
            batteryLevelReadStatus = "disabled";
            progress.Report("[PRO2_BATTERY] diagnostic_snapshot_disabled=true; no primary subscription.");
            return true;
        }
        if (initialBatterySnapshotTest)
            return await CaptureInitialBatterySnapshotTestAsync(progress, token);
        if (legacyCharacteristic == null ||
            (legacyCharacteristic.CharacteristicProperties & GattCharacteristicProperties.Read) == 0)
        {
            batteryLevelReadStatus = "read_unsupported";
            progress.Report("[PRO2_BATTERY] connection read unsupported; level unknown; no Notify fallback.");
            return true;
        }

        // Exactly one read before exclusive FD2. Never select the other report
        // stream for a battery icon, even when the read fails or is unsupported.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var result = await legacyCharacteristic.ReadValueAsync(BluetoothCacheMode.Uncached)
                .AsTask(deadline.Token);
            batteryLevelReadStatus = result.ProtocolError == 2 ? "read_not_permitted" : "read_" + result.Status;
            progress.Report("[PRO2_BATTERY] connection_read_status=" + result.Status +
                " protocol_error=" + result.ProtocolError + "; primary_notify_subscriptions=0.");
            if (result.Status != GattCommunicationStatus.Success) return true;
            byte[] payload = ReadBuffer(result.Value);
            if (payload.Length == 0 || payload.All(value => value == 0) ||
                !Pro2BatteryStatus.TryDecodePrimary(payload, out var battery) || !battery.HasLevel)
            {
                batteryLevelReadStatus = "invalid_report";
                progress.Report("[PRO2_BATTERY] connection read has no valid level; length=" + payload.Length);
                return true;
            }
            UpdateBatteryStatus(payload, "connection_read", progress);
            batteryLevelReadStatus = "captured";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            batteryLevelReadStatus = "read_error_" + ex.GetType().Name;
            progress.Report("[PRO2_BATTERY] connection read unavailable: " + ex.GetType().Name +
                " / " + ex.Message + "; keeping FD2 initialization unchanged.");
        }
        return true;
    }

    private async Task<bool> CaptureInitialBatterySnapshotTestAsync(IProgress<string> progress, CancellationToken token)
    {
        var characteristic = legacyCharacteristic;
        if (characteristic == null ||
            (characteristic.CharacteristicProperties & GattCharacteristicProperties.Notify) == 0)
        {
            batteryLevelReadStatus = "snapshot_unsupported";
            progress.Report("[PRO2_BATTERY_INIT] primary Notify unavailable; level unknown; no runtime fallback.");
            return true;
        }
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSnapshot(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            try
            {
                byte[] payload = ReadBuffer(args.CharacteristicValue);
                if (Pro2InitialBatterySnapshot.IsValid(payload)) received.TrySetResult(payload);
            }
            catch (Exception) { /* A malformed snapshot cannot stop input initialization. */ }
        }
        progress.Report("[PRO2_BATTERY_INIT] enabled=true phase=before_fd2; maximum_seconds=2; runtime_queries=0.");
        characteristic.ValueChanged += OnSnapshot;
        try
        {
            var result = await Pro2InitialBatterySnapshot.CaptureAsync(
                async ct => await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct) == GattCommunicationStatus.Success,
                ct => received.Task.WaitAsync(ct),
                async ct =>
                {
                    var disabled = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.None).AsTask(ct);
                    if (disabled != GattCommunicationStatus.Success) return false;
                    var verified = await characteristic.ReadClientCharacteristicConfigurationDescriptorAsync().AsTask(ct);
                    progress.Report("[PRO2_BATTERY_INIT] cleanup_write=" + disabled +
                        " cleanup_read=" + verified.Status + " cccd=" + verified.ClientCharacteristicConfigurationDescriptor);
                    return verified.Status == GattCommunicationStatus.Success &&
                        verified.ClientCharacteristicConfigurationDescriptor == GattClientCharacteristicConfigurationDescriptorValue.None;
                }, token);
            progress.Report("[PRO2_BATTERY_INIT] snapshot=" + result.Status + " cleanup=" + result.CleanupStatus);
            batteryLevelReadStatus = result.Status;
            if (!result.SubscriptionReleased)
            {
                batteryLevelReadStatus = "cleanup_not_verified";
                // Never start gameplay with an unconfirmed second report stream.
                progress.Report("[PRO2_BATTERY_INIT] FD2 initialization refused; primary CCCD release not verified.");
                return false;
            }
            if (result.Payload != null) UpdateBatteryStatus(result.Payload, "initial_only_snapshot", progress);
            return true;
        }
        finally { characteristic.ValueChanged -= OnSnapshot; }
    }

    private bool UpdateBatteryStatus(ReadOnlySpan<byte> payload, string source, IProgress<string> progress)
    {
        if (!Pro2BatteryStatus.TryDecodePrimary(payload, out var value)) return false;
        bool changed;
        ushort voltage;
        lock (gate)
        {
            changed = !batteryStatus.HasValue || batteryStatus.Value != value;
            batteryStatus = value;
            batteryStatusTicks = Stopwatch.GetTimestamp();
            batteryLevelAtConnection = value.HasLevel ? value.Level : GamepadState.BatteryUnknown;
            value.ApplyTo(latest);
            value.ApplyTo(rawState);
            value.ApplyTo(filteredState);
            voltage = latest.BatteryVoltageMillivolts;
        }
        if (changed)
            progress.Report("[PRO2_BATTERY] source=" + source + " " + value.Telemetry +
                " voltage_mv=" + voltage + " len=" + payload.Length);
        return true;
    }

    private async Task DiscoverGattChannelsAsync(
        IReadOnlyList<GattDeviceService> services,
        IProgress<string> progress,
        CancellationToken cancellationToken = default)
    {
        var serviceSummaries = new List<string>();
        var probes = new List<GattServiceProbe>();

        foreach (GattDeviceService service in services)
        {
            GattCharacteristicsResult chars = await connectionRecovery.AwaitAsync(
                service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(),
                TimeSpan.FromSeconds(10), null, cancellationToken,"characteristic_discovery");
            if (chars.Status != GattCommunicationStatus.Success)
            {
                serviceSummaries.Add(service.Uuid + ":status=" + chars.Status);
                continue;
            }

            List<GattCharacteristic> characteristics = chars.Characteristics
                .OrderBy(c => c.AttributeHandle)
                .ToList();
            List<GattCharacteristic> writeCandidates = characteristics
                .Where(HasWriteProperty)
                .ToList();
            List<GattCharacteristic> notifyCandidates = characteristics
                .Where(HasNotifyProperty)
                .ToList();

            bool exactMatch = false;
            foreach (GattCharacteristic characteristic in characteristics)
            {
                if (characteristic.Uuid == CmdUuid)
                {
                    commandCharacteristic = characteristic;
                    exactMatch = true;
                }
                else if (characteristic.Uuid == AckUuid)
                {
                    ackCharacteristic = characteristic;
                    exactMatch = true;
                }
                else if (characteristic.Uuid == NotifyFd2Uuid)
                {
                    fd2Characteristic = characteristic;
                    exactMatch = true;
                }
                else if (characteristic.Uuid == NotifyLegacyUuid)
                {
                    legacyCharacteristic = characteristic;
                    exactMatch = true;
                }
                else if (characteristic.Uuid == RumbleUuid)
                {
                    rumbleCharacteristic = characteristic;
                    exactMatch = true;
                }
                else if(characteristic.Uuid==Pro2NfcProtocol.ExtendedWriteUuid) nfcWriteCharacteristic=characteristic;
                else if(characteristic.Uuid==Pro2NfcProtocol.SecondaryReplyUuid) nfcSecondaryCharacteristic=characteristic;
            }

            bool hasInput = characteristics.Any(c =>
                c.Uuid == NotifyFd2Uuid || c.Uuid == NotifyLegacyUuid);
            if (exactMatch || hasInput)
            {
                probes.Add(new GattServiceProbe(
                    service.Uuid,
                    writeCandidates,
                    notifyCandidates,
                    hasInput,
                    exactMatch));
            }

            serviceSummaries.Add(
                ShortGuid(service.Uuid) +
                ":chars=" + characteristics.Count +
                ",write=" + writeCandidates.Count +
                ",notify=" + notifyCandidates.Count +
                (exactMatch ? ",exact" : ""));
        }

        string mode = "uuid_exact";
        if ((commandCharacteristic == null || ackCharacteristic == null) &&
            probes.Count > 0)
        {
            GattServiceProbe best = probes
                .OrderByDescending(p => p.HasInputCharacteristic ? 2 : 0)
                .ThenByDescending(p => p.HasExactKnownCharacteristic ? 1 : 0)
                .ThenByDescending(p => p.NotifyCandidates.Count)
                .ThenByDescending(p => p.WriteCandidates.Count)
                .First();

            if (commandCharacteristic == null)
            {
                commandCharacteristic = SelectDynamicCommandCharacteristic(best.WriteCandidates);
            }
            if (ackCharacteristic == null)
            {
                ackCharacteristic = SelectDynamicAckCharacteristic(
                    best.NotifyCandidates,
                    fd2Characteristic,
                    legacyCharacteristic);
            }
            mode = "dynamic_service_handle";
            progress.Report("[PRO2_BLE_GATT] dynamic fallback service=" + best.ServiceUuid +
                            " cmd=" + DescribeCharacteristic(commandCharacteristic) +
                            " ack=" + DescribeCharacteristic(ackCharacteristic));
        }

        if (commandCharacteristic == null && probes.Count == 0)
        {
            mode = "missing_no_switch_service";
        }
        else if (commandCharacteristic == null || ackCharacteristic == null ||
                 (fd2Characteristic == null && legacyCharacteristic == null))
        {
            mode = "missing_required";
        }

        string summary = string.Join(" | ", serviceSummaries);
        if (summary.Length > 950)
        {
            summary = summary[..950] + "...";
        }

        lock (gate)
        {
            gattSelectionMode = mode;
            gattDiscoverySummary = summary;
        }
        progress.Report("[PRO2_BLE_GATT] services=" + services.Count +
                        " selection=" + mode +
                        " summary=" + summary);
    }

    private static void DisposeLateServices(GattDeviceServicesResult result)
    {
        if (result.Status != GattCommunicationStatus.Success) return;
        foreach (var service in result.Services)
        {
            try { service.Dispose(); }
            catch (Exception) { }
        }
    }

    private async Task ConfigureFd2ReportRateAsync(
        GattCharacteristic characteristic,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            GattDescriptorsResult result =
                await characteristic.GetDescriptorsAsync(BluetoothCacheMode.Uncached);
            if (result.Status != GattCommunicationStatus.Success)
            {
                lock (gate)
                {
                    fd2ReportRateStatus = "descriptor_discovery_" + result.Status;
                    fd2ReportRateValueBefore = "not_read";
                    fd2ReportRateValueAfter = "not_read";
                }
                progress.Report("[PRO2_BLE_REPORT_RATE] descriptor discovery failed status=" +
                                result.Status);
                return;
            }

            List<GattDescriptor> descriptors = result.Descriptors
                .OrderBy(d => d.AttributeHandle)
                .ToList();
            string descriptorSummary = descriptors.Count == 0
                ? "none"
                : string.Join(",", descriptors.Select(d =>
                    "0x" + d.AttributeHandle.ToString("X4") + "/" + ShortGuid(d.Uuid)));
            progress.Report("[PRO2_BLE_REPORT_RATE] fd2_handle=0x" +
                            characteristic.AttributeHandle.ToString("X4") +
                            " descriptors=" + descriptorSummary);

            int preferredHandle = characteristic.AttributeHandle + 3;
            int alternateHandle = characteristic.AttributeHandle + 2;
            List<GattDescriptor> writableCandidates = descriptors
                .Where(d => d.Uuid != ClientConfigurationDescriptorUuid)
                .ToList();
            GattDescriptor? target = writableCandidates.FirstOrDefault(
                                         d => d.AttributeHandle == preferredHandle) ??
                                     writableCandidates.FirstOrDefault(
                                         d => d.AttributeHandle == alternateHandle) ??
                                     (writableCandidates.Count == 1
                                         ? writableCandidates[0]
                                         : null);
            if (target == null)
            {
                lock (gate)
                {
                    fd2ReportRateStatus = "descriptor_not_found";
                    fd2ReportRateValueBefore = "not_read";
                    fd2ReportRateValueAfter = "not_read";
                }
                progress.Report("[PRO2_BLE_REPORT_RATE] custom report-rate descriptor not found; " +
                                "continuing with measured Windows BLE rate.");
                return;
            }

            byte[] requested = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(requested, RequestedFd2ReportRateHz);
            string before = await TryReadDescriptorValueAsync(target);
            cancellationToken.ThrowIfCancellationRequested();
            GattCommunicationStatus writeStatus =
                await target.WriteValueAsync(ToBuffer(requested));
            string after = writeStatus == GattCommunicationStatus.Success
                ? await TryReadDescriptorValueAsync(target)
                : "not_read_after_failed_write";

            lock (gate)
            {
                fd2ReportRateDescriptorHandle = target.AttributeHandle;
                fd2ReportRateDescriptorUuid = ShortGuid(target.Uuid);
                fd2ReportRateStatus = writeStatus == GattCommunicationStatus.Success
                    ? "write_success"
                    : "write_" + writeStatus;
                fd2ReportRateValueBefore = before;
                fd2ReportRateValueAfter = after;
            }
            progress.Report("[PRO2_BLE_REPORT_RATE] requested_hz=" + RequestedFd2ReportRateHz +
                            " descriptor=0x" + target.AttributeHandle.ToString("X4") +
                            "/" + ShortGuid(target.Uuid) +
                            " value=" + Convert.ToHexString(requested) +
                            " before=" + before +
                            " write_status=" + writeStatus +
                            " after=" + after +
                            "; live notification telemetry decides the effective rate.");
            if (writeStatus == GattCommunicationStatus.Success &&
                device != null &&
                OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                TryRequestWindows11ThroughputPreference(
                    device,
                    "fd2_report_rate",
                    progress);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                fd2ReportRateStatus = "error_0x" + ex.HResult.ToString("X8");
                fd2ReportRateValueAfter = "error_0x" + ex.HResult.ToString("X8");
            }
            progress.Report("[PRO2_BLE_REPORT_RATE] negotiation unavailable; continuing with " +
                            "measured Windows BLE rate. " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static async Task<string> TryReadDescriptorValueAsync(GattDescriptor descriptor)
    {
        try
        {
            GattReadResult read = await descriptor.ReadValueAsync(BluetoothCacheMode.Uncached);
            return read.Status == GattCommunicationStatus.Success
                ? ShortHex(ReadBuffer(read.Value), 8)
                : "status_" + read.Status;
        }
        catch (Exception ex)
        {
            return "unreadable_0x" + ex.HResult.ToString("X8");
        }
    }

    private static GattCharacteristic? SelectDynamicCommandCharacteristic(
        IReadOnlyList<GattCharacteristic> writeCandidates)
    {
        if (writeCandidates.Count >= 2)
        {
            return writeCandidates[1];
        }

        return writeCandidates.Count == 1 ? writeCandidates[0] : null;
    }

    private static GattCharacteristic? SelectDynamicAckCharacteristic(
        IReadOnlyList<GattCharacteristic> notifyCandidates,
        GattCharacteristic? fd2,
        GattCharacteristic? legacy)
    {
        List<GattCharacteristic> nonInput = notifyCandidates
            .Where(c => !ReferenceEquals(c, fd2) && !ReferenceEquals(c, legacy))
            .ToList();
        if (nonInput.Count >= 3)
        {
            return nonInput[2];
        }
        if (notifyCandidates.Count >= 3)
        {
            return notifyCandidates[2];
        }
        if (nonInput.Count > 0)
        {
            return nonInput[^1];
        }

        return notifyCandidates.Count > 0 ? notifyCandidates[^1] : null;
    }

    private static bool HasWriteProperty(GattCharacteristic characteristic)
    {
        GattCharacteristicProperties properties = characteristic.CharacteristicProperties;
        return (properties & GattCharacteristicProperties.Write) != 0 ||
               (properties & GattCharacteristicProperties.WriteWithoutResponse) != 0;
    }

    private static bool HasNotifyProperty(GattCharacteristic characteristic)
    {
        return (characteristic.CharacteristicProperties & GattCharacteristicProperties.Notify) != 0;
    }

    private async Task<List<BleCandidate>> ScanCandidatesAsync(
        IProgress<string> progress,
        TimeSpan duration,
        CancellationToken cancellationToken,
        Pro2DiscoveryPolicy? discoveryPolicy = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await ReportBluetoothAdapterDiagnosticsAsync(progress);
        List<BleCandidate> active = await ScanCandidatesCoreAsync(
            progress,
            duration,
            BluetoothLEScanningMode.Active,
            "active",
            cancellationToken, discoveryPolicy: discoveryPolicy);
        if (active.Count > 0 || cancellationToken.IsCancellationRequested)
        {
            return active;
        }

        progress.Report("[PRO2_BLE] active scan found no Pro2 candidate; retrying passive scan for USB Bluetooth adapter compatibility.");
        TimeSpan passiveDuration = TimeSpan.FromSeconds(Math.Min(5.0, Math.Max(3.0, duration.TotalSeconds * 0.65)));
        return await ScanCandidatesCoreAsync(
            progress,
            passiveDuration,
            BluetoothLEScanningMode.Passive,
            "passive",
            cancellationToken, discoveryPolicy: discoveryPolicy);
    }

    private async Task<List<BleCandidate>> ScanCandidatesCoreAsync(
        IProgress<string> progress,
        TimeSpan duration,
        BluetoothLEScanningMode scanningMode,
        string scanLabel,
        CancellationToken cancellationToken,
        bool includeUnmatched = false,
        IProgress<Pro2ManualCandidate>? manualProgress = null,
        Pro2DiscoveryPolicy? discoveryPolicy = null,
        Action<string>? scanFailure = null,
        Action<int>? observedCount = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Dictionary<(ulong Address, BluetoothAddressType Type), BleCandidate> found = new();
        HashSet<ulong> seenAdvertisements = [];
        List<string> rejectedSamples = [];
        int rawAdvertisementCount = 0;
        int emptyNameAdvertisementCount = 0;
        int nintendoAdvertisementCount = 0;
        int nameMatchAdvertisementCount = 0;
        int rejectedAdvertisementCount = 0;
        TaskCompletionSource scanDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string> earlyCandidate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        long scanStarted = Stopwatch.GetTimestamp();
        string scanStopReason = "full_window";
        BluetoothError stopError = BluetoothError.Success;
        BluetoothLEAdvertisementWatcher localWatcher = new()
        {
            ScanningMode = scanningMode
        };
        watcher = localWatcher;
        LastScanDiagnostic = scanLabel + " scan started.";

        Windows.Foundation.TypedEventHandler<BluetoothLEAdvertisementWatcher, BluetoothLEAdvertisementReceivedEventArgs> receivedHandler = (_, args) =>
        {
            string name = args.Advertisement.LocalName ?? "";
            bool nintendo = args.Advertisement.ManufacturerData.Any(m => m.CompanyId == NintendoCompanyId);
            bool nameMatch = NameLooksLikeSwitchController(name);
            lock (found)
            {
                rawAdvertisementCount++;
                seenAdvertisements.Add(args.BluetoothAddress);
                if (string.IsNullOrWhiteSpace(name))
                {
                    emptyNameAdvertisementCount++;
                }
                if (nintendo)
                {
                    nintendoAdvertisementCount++;
                }
                if (nameMatch)
                {
                    nameMatchAdvertisementCount++;
                }
            }

            BleCandidate? candidate = CandidateFromAdvertisement(args);
            string addressText = FormatAddress(args.BluetoothAddress);
            if (candidate == null && discoveryPolicy?.IsFreshSavedTarget(addressText) == true)
                candidate = new(args.BluetoothAddress, args.BluetoothAddressType, name,
                    args.RawSignalStrengthInDBm, nintendo, 0) { IsKnownAddressProbe = true };
            if (candidate == null && includeUnmatched)
                candidate = new(args.BluetoothAddress, args.BluetoothAddressType, name,
                    args.RawSignalStrengthInDBm, nintendo, 0);
            if (candidate == null)
            {
                lock (found)
                {
                    rejectedAdvertisementCount++;
                    if (observedCount == null && rejectedSamples.Count < 10 && !rejectedSamples.Any(s => s.StartsWith("addr=" + addressText + " ", StringComparison.Ordinal)))
                    {
                        rejectedSamples.Add(DescribeRejectedAdvertisement(args, nintendo, nameMatch));
                    }
                }
                return;
            }

            lock (found)
            {
                var key = (candidate.Address, candidate.AddressType);
                if (!found.TryGetValue(key, out BleCandidate? previous) ||
                    candidate.Score > previous.Score ||
                    candidate.Rssi > previous.Rssi || includeUnmatched &&
                    (!string.IsNullOrWhiteSpace(candidate.Name) && candidate.Name != previous.Name ||
                     Math.Abs(candidate.Rssi - previous.Rssi) >= 4))
                {
                    if (includeUnmatched && previous != null)
                        candidate = candidate with { Score = Math.Max(previous.Score, candidate.Score),
                            Name = string.IsNullOrWhiteSpace(candidate.Name) ? previous.Name : candidate.Name,
                            NintendoManufacturer = candidate.NintendoManufacturer || previous.NintendoManufacturer };
                    found[key] = candidate;
                    progress.Report("[PRO2_BLE] candidate " + DescribeCandidate(candidate));
                    manualProgress?.Report(ToManualCandidate(candidate));
                }
            }
            string? earlyReason = discoveryPolicy?.EarlyCompletionReason(addressText, name, nintendo);
            if (earlyReason != null) earlyCandidate.TrySetResult(earlyReason);
        };
        Windows.Foundation.TypedEventHandler<BluetoothLEAdvertisementWatcher, BluetoothLEAdvertisementWatcherStoppedEventArgs> stoppedHandler = (_, args) =>
        {
            stopError = args.Error;
            progress.Report("[PRO2_BLE] " + scanLabel + " watcher stopped status=" +
                            localWatcher.Status + " error=" + args.Error);
            scanDone.TrySetResult();
        };
        localWatcher.Received += receivedHandler;
        localWatcher.Stopped += stoppedHandler;

        progress.Report("[PRO2_BLE] " + scanLabel + " scan start duration_ms=" +
                        duration.TotalMilliseconds.ToString("F0"));
        try
        {
            localWatcher.Start();
        }
        catch (Exception ex)
        {
            scanFailure?.Invoke(ex.GetType().Name + " 0x" + ex.HResult.ToString("X8"));
            progress.Report("[PRO2_BLE] " + scanLabel + " scan start failed: " + ex.GetType().Name + ": " + ex.Message);
            UpdateConnectionEvidence(e => e with { ScanError = ex.GetType().Name + " 0x" + ex.HResult.ToString("X8"),
                ScanModes = e.ScanModes + scanLabel + " ", Error = ex.Message,
                ScanTrace = e.ScanTrace + scanLabel + " start_failed=" + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + "\n" });
            localWatcher.Received -= receivedHandler;
            localWatcher.Stopped -= stoppedHandler;
            if (ReferenceEquals(watcher, localWatcher)) watcher = null;
            progress.Report("[PRO2_DISCOVERY_TIMING] scan=" + scanLabel +
                " elapsed_ms=" + Stopwatch.GetElapsedTime(scanStarted).TotalMilliseconds.ToString("F0") +
                " full_window_ms=" + duration.TotalMilliseconds.ToString("F0") + " stop_reason=start_failed" +
                " fast_discovery=" + (discoveryPolicy != null) + " unseen_address_probe=false");
            return [];
        }
        progress.Report("[PRO2_BLE] " + scanLabel + " watcher status=" + localWatcher.Status);
        try
        {
            scanStopReason = await Pro2DiscoveryPolicy.WaitForScanCompletionAsync(
                duration, earlyCandidate.Task, scanDone.Task, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            scanStopReason = "cancelled";
            throw;
        }
        finally
        {
            localWatcher.Received -= receivedHandler;
            try
            {
                if (localWatcher.Status == BluetoothLEAdvertisementWatcherStatus.Started ||
                    localWatcher.Status == BluetoothLEAdvertisementWatcherStatus.Created)
                    localWatcher.Stop();
                if (localWatcher.Status == BluetoothLEAdvertisementWatcherStatus.Stopping)
                {
                    try { await scanDone.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
                    catch (TimeoutException)
                    {
                        stopError = BluetoothError.OtherError;
                        progress.Report("[PRO2_DISCOVERY_TIMING] scan=" + scanLabel + " stop_confirmed=false");
                    }
                }
            }
            finally
            {
                localWatcher.Stopped -= stoppedHandler;
                if (ReferenceEquals(watcher, localWatcher)) watcher = null;
                progress.Report("[PRO2_DISCOVERY_TIMING] scan=" + scanLabel +
                    " elapsed_ms=" + Stopwatch.GetElapsedTime(scanStarted).TotalMilliseconds.ToString("F0") +
                    " full_window_ms=" + duration.TotalMilliseconds.ToString("F0") +
                    " stop_reason=" + scanStopReason + " fast_discovery=" + (discoveryPolicy != null) +
                    " unseen_address_probe=false");
            }
        }

        if (discoveryPolicy == null) await Task.Delay(150, CancellationToken.None);
        cancellationToken.ThrowIfCancellationRequested();
        lock (found)
        {
            observedCount?.Invoke(rawAdvertisementCount);
            if (stopError != BluetoothError.Success) scanFailure?.Invoke(stopError.ToString());
            else if (localWatcher.Status is BluetoothLEAdvertisementWatcherStatus.Stopping or BluetoothLEAdvertisementWatcherStatus.Aborted)
                scanFailure?.Invoke(localWatcher.Status.ToString());
            List<BleCandidate> result = localWatcher.Status == BluetoothLEAdvertisementWatcherStatus.Stopping && scanFailure == null ? [] : found.Values
                .OrderByDescending(c => c.Score)
                .ThenByDescending(c => c.Rssi)
                .ToList();
            UpdateConnectionEvidence(e => e with { Advertisements = e.Advertisements + rawAdvertisementCount,
                Candidates = e.Candidates + result.Count, ScanError = stopError.ToString(), ScanModes = e.ScanModes + scanLabel + " ",
                ScanTrace = e.ScanTrace + scanLabel + " status=" + stopError + " ads=" + rawAdvertisementCount + " candidates=" + result.Count +
                    " unnamed=" + emptyNameAdvertisementCount + " nintendo=" + nintendoAdvertisementCount + " name_match=" + nameMatchAdvertisementCount + "\n" +
                    (result.Count == 0 ? "未匹配广播样本（可在手动模式核对，未主动连接）：\n" + string.Join("\n", rejectedSamples) + "\n" : "") });
            progress.Report("[PRO2_BLE] " + scanLabel + " scan result count=" + result.Count +
                            " stop_error=" + stopError);
            progress.Report("[PRO2_BLE_DIAG] " + scanLabel +
                            " raw_ads=" + rawAdvertisementCount +
                            " unique_addr=" + seenAdvertisements.Count +
                            " empty_name=" + emptyNameAdvertisementCount +
                            " nintendo_mfg=" + nintendoAdvertisementCount +
                            " name_match=" + nameMatchAdvertisementCount +
                            " rejected=" + rejectedAdvertisementCount +
                            " candidates=" + result.Count);
            if (rawAdvertisementCount == 0)
            {
                LastScanDiagnostic = scanLabel +
                                     " 扫描没有收到任何 BLE 广播。优先检查蓝牙接收器/驱动/蓝牙开关/Windows 蓝牙服务。";
                progress.Report("[PRO2_BLE_DIAG] " + scanLabel +
                                " saw zero BLE advertisements. If this repeats, suspect Bluetooth adapter/driver/radio or Windows privacy/service state before suspecting the Pro2 protocol.");
            }
            else if (result.Count == 0)
            {
                LastScanDiagnostic = scanLabel +
                                     " 收到 " + rawAdvertisementCount +
                                     " 个 BLE 广播，但没有匹配到 Pro2。优先确认手柄正在配对广播且未被其他主机占用。";
                progress.Report("[PRO2_BLE_DIAG] " + scanLabel +
                                " saw BLE traffic but no Pro2 candidate. Suspect the controller is not advertising, is captured by another host, or the identifying name/manufacturer differs from our filter.");
                foreach (string sample in rejectedSamples)
                {
                    progress.Report("[PRO2_BLE_DIAG] rejected_sample " + sample);
                }
            }
            else
            {
                LastScanDiagnostic = scanLabel +
                                     " 扫描发现 " + result.Count + " 个 Pro2 候选。";
            }
            return result;
        }
    }

    private async Task ReportBluetoothAdapterDiagnosticsAsync(IProgress<string> progress)
    {
        try
        {
            await ReportAllBluetoothAdaptersAsync(progress);

            BluetoothAdapter? adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter == null)
            {
                progress.Report("[BLE_ADAPTER] default=none. Windows did not expose a BLE adapter. " +
                                "A USB dongle must support Bluetooth LE Central and use a working Windows driver.");
                await ReportBluetoothRadiosAsync(progress);
                return;
            }

            progress.Report("[BLE_ADAPTER] default address=" + FormatAddress(adapter.BluetoothAddress) +
                            " central=" + adapter.IsCentralRoleSupported +
                            " peripheral=" + adapter.IsPeripheralRoleSupported +
                            " low_energy=" + adapter.IsLowEnergySupported +
                            " classic=" + adapter.IsClassicSupported +
                            " device_id=\"" + SanitizeDeviceId(adapter.DeviceId) + "\"");

            if (!adapter.IsCentralRoleSupported || !adapter.IsLowEnergySupported)
            {
                progress.Report("[BLE_ADAPTER] warning: this adapter does not report BLE Central support. " +
                                "It may install successfully but still cannot scan/connect Pro2 BLE.");
            }

            try
            {
                Radio? radio = await adapter.GetRadioAsync();
                if (radio == null)
                {
                    progress.Report("[BLE_RADIO] default adapter radio unavailable.");
                }
                else
                {
                    progress.Report("[BLE_RADIO] default name=\"" + radio.Name +
                                    "\" state=" + radio.State +
                                    " kind=" + radio.Kind);
                    UpdateConnectionEvidence(e => e with { DefaultRadioState = radio.State.ToString() });
                    if (radio.State != RadioState.On)
                    {
                        progress.Report("[BLE_RADIO] warning: Bluetooth radio is not On. Turn on Bluetooth in Windows settings.");
                    }
                }
            }
            catch (Exception ex)
            {
                progress.Report("[BLE_RADIO] default query failed: " + ex.GetType().Name + ": " + ex.Message);
            }

            await ReportBluetoothRadiosAsync(progress);
        }
        catch (Exception ex)
        {
            progress.Report("[BLE_ADAPTER] diagnostics failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private async Task ReportAllBluetoothAdaptersAsync(IProgress<string> progress)
    {
        try
        {
            string selector = BluetoothAdapter.GetDeviceSelector();
            DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(selector);
            int count = 0;
            int capable = 0;

            foreach (DeviceInformation device in devices)
            {
                BluetoothAdapter? adapter = await BluetoothAdapter.FromIdAsync(device.Id);
                if (adapter?.IsLowEnergySupported == true && adapter.IsCentralRoleSupported) capable++;
                if (adapter == null)
                {
                    continue;
                }

                count++;
                progress.Report("[BLE_ADAPTER_LIST] adapter[" + count + "] name=\"" + device.Name +
                                "\" address=" + FormatAddress(adapter.BluetoothAddress) +
                                " central=" + adapter.IsCentralRoleSupported +
                                " peripheral=" + adapter.IsPeripheralRoleSupported +
                                " low_energy=" + adapter.IsLowEnergySupported +
                                " classic=" + adapter.IsClassicSupported +
                                " device_id=\"" + SanitizeDeviceId(adapter.DeviceId) + "\"");
            }

            UpdateConnectionEvidence(e => e with { Adapters = count, CapableAdapters = capable });
            progress.Report("[BLE_ADAPTER_LIST] total=" + count +
                            " dual_adapter_candidate=" + (count >= 2));
        }
        catch (Exception ex)
        {
            progress.Report("[BLE_ADAPTER_LIST] enumeration failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static async Task ReportBluetoothRadiosAsync(IProgress<string> progress)
    {
        try
        {
            IReadOnlyList<Radio> radios = await Radio.GetRadiosAsync();
            IEnumerable<Radio> bluetoothRadios = radios.Where(r => r.Kind == RadioKind.Bluetooth);
            int count = 0;
            foreach (Radio radio in bluetoothRadios)
            {
                count++;
                progress.Report("[BLE_RADIO] radio[" + count + "] name=\"" + radio.Name +
                                "\" state=" + radio.State +
                                " kind=" + radio.Kind);
            }

            if (count == 0)
            {
                progress.Report("[BLE_RADIO] no Bluetooth radio listed by Windows.");
            }
        }
        catch (Exception ex)
        {
            progress.Report("[BLE_RADIO] list failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static string SanitizeDeviceId(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        return value.Replace("\r", " ").Replace("\n", " ");
    }

    private static string DescribeRejectedAdvertisement(
        BluetoothLEAdvertisementReceivedEventArgs args,
        bool nintendo,
        bool nameMatch)
    {
        string name = args.Advertisement.LocalName ?? "";
        string companyIds = string.Join(
            ",",
            args.Advertisement.ManufacturerData
                .Take(4)
                .Select(m => "0x" + m.CompanyId.ToString("x4")));
        if (string.IsNullOrWhiteSpace(companyIds))
        {
            companyIds = "none";
        }

        return "addr=" + FormatAddress(args.BluetoothAddress) +
               " type=" + args.BluetoothAddressType +
               " rssi=" + args.RawSignalStrengthInDBm +
               " name=\"" + SanitizeDeviceId(name) + "\"" +
               " nintendo_mfg=" + nintendo +
               " name_match=" + nameMatch +
               " mfg=" + companyIds +
               " services=" + string.Join(",", args.Advertisement.ServiceUuids.Take(4)) +
               " packet=" + args.AdvertisementType;
    }

    private static BleCandidate? CandidateFromAdvertisement(BluetoothLEAdvertisementReceivedEventArgs args)
    {
        string name = args.Advertisement.LocalName ?? "";
        bool nintendo = args.Advertisement.ManufacturerData.Any(m => m.CompanyId == NintendoCompanyId);
        int score = Pro2AdvertisementIdentity.Score(name, nintendo, args.Advertisement.ServiceUuids);
        if (score == 0)
        {
            return null;
        }

        return new BleCandidate(
            args.BluetoothAddress,
            args.BluetoothAddressType,
            name,
            args.RawSignalStrengthInDBm,
            nintendo,
            score);
    }

    private static bool NameLooksLikeSwitchController(string name)
    {
        return Pro2AdvertisementIdentity.NameMatches(name);
    }

    private async Task<bool> SubscribeAsync(
        GattCharacteristic characteristic,
        string label,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        GattCommunicationStatus status = GattCommunicationStatus.Unreachable;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            status = await connectionRecovery.AwaitAsync(
                characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(),
                TimeSpan.FromSeconds(10), null, cancellationToken,"subscribe_"+label);
            progress.Report("[PRO2_BLE] subscribe " + label +
                            " attempt=" + attempt +
                            " status=" + status +
                            " " + DescribeCharacteristic(characteristic));
            protocolAudit.Note("cccd label=" + label + " value=Notify attempt=" + attempt + " status=" + status,
                Stopwatch.GetTimestamp());
            if (status == GattCommunicationStatus.Success)
            {
                return true;
            }

            await Task.Delay(350 * attempt, cancellationToken);
        }

        RecordConnectionFailure(status.ToString(), "CCCD Notify " + label + " attempts=3");
        return false;
    }

    private async Task ReadAndLogImuCalibrationBlockAsync(
        GattCharacteristic command,
        uint baseAddress,
        int length,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        byte[] block = new byte[length];
        for (int offset = 0; offset < length; offset += 9)
        {
            uint address = baseAddress + (uint)offset;
            int expectedLength = Math.Min(9, length - offset);
            byte[] request = BuildBleFlashReadCommand(address);
            var currentAck = new Pro2CommandAckWaiter(ackCharacteristic!, request);
            System.Threading.Volatile.Write(ref pendingCommandAck, currentAck);
            GattCommunicationStatus write = await WriteCharacteristicWithRetryAsync(
                command,
                request,
                "imu-flash-" + address.ToString("X8"),
                progress,
                cancellationToken);
            if (write != GattCommunicationStatus.Success)
            {
                progress.Report("[PRO2_IMU_FLASH] read write failed address=0x" +
                                address.ToString("X8") + " status=" + write);
                return;
            }

            Task completed = await Task.WhenAny(currentAck.Task, Task.Delay(1500, cancellationToken));
            System.Threading.Interlocked.CompareExchange(ref pendingCommandAck, null, currentAck);
            cancellationToken.ThrowIfCancellationRequested();
            if (completed != currentAck.Task)
            {
                progress.Report("[PRO2_IMU_FLASH] read ACK timeout address=0x" +
                                address.ToString("X8"));
                return;
            }

            byte[] response = currentAck.Task.Result;
            if (response.Length < 16 + expectedLength ||
                BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(12, 4)) != address)
            {
                progress.Report("[PRO2_IMU_FLASH] invalid ACK address=0x" +
                                address.ToString("X8") + " ack_len=" + response.Length +
                                " ack_hex=" + Convert.ToHexString(response));
                return;
            }

            response.AsSpan(16, expectedLength).CopyTo(block.AsSpan(offset));
            progress.Report("[PRO2_IMU_FLASH_CHUNK] address=0x" + address.ToString("X8") +
                            " data=" + Convert.ToHexString(response.AsSpan(16, expectedLength)));
        }

        progress.Report("[PRO2_IMU_FLASH_BLOCK] base=0x" + baseAddress.ToString("X8") +
                        " length=" + length + " data=" + Convert.ToHexString(block));
    }

    private static byte[] BuildBleFlashReadCommand(uint address)
    {
        byte[] command =
            [0x02, 0x91, 0x01, 0x04, 0x00, 0x08, 0x00, 0x00,
             0x09, 0x7e, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(12, 4), address);
        return command;
    }

    private void OnAckValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        byte[] data = ReadBuffer(args.CharacteristicValue);
        AuditControl("ack_notify " + BleInitAuditPolicy.CommandIdentity(data) +
            " sender_current=" + ReferenceEquals(sender, ackCharacteristic) +
            " direction=" + (data.Length >= 8 ? "0x" + data[1].ToString("X2") : "short") +
            " ack=" + (data.Length >= 8 ? "0x" + data[5].ToString("X2") : "short") + " payload_logged=false");
        if (!ReferenceEquals(sender, ackCharacteristic)) return;
        if(Pro2NfcProtocol.IsReaderResponse(IsReadingNfc,data))
        {
            bool matched=Volatile.Read(ref pendingNfcAck)?.TryComplete(sender,data)==true;
            NfcTrace("[PRO2_NFC_ACK] response_bytes="+data.Length+" header="+Convert.ToHexString(data.AsSpan(0,8))+
                " matched="+matched+" response_source=primary_ack payload_logged=false");
            return;
        }
        if (Pro2FirmwareInfo.TryDecode(data, out var firmware))
        {
            lock (gate) firmwareInfo = firmware;
            connectionProgress?.Report("[PRO2_FIRMWARE] controller=" + firmware!.ControllerVersion +
                " type=" + firmware.ControllerType + " bluetooth_patch=" + firmware.BluetoothPatchVersion +
                " dsp=" + (firmware.DspVersion ?? "not_reported") + " source=existing_init_ack");
        }
        ObserveExperimentalCommandResponse(data);
        // A delayed battery reply must not satisfy an initialization/flash ACK.
        if (data.Length >= 8 && data[0] == 0x0b) return;
        var pending = System.Threading.Volatile.Read(ref pendingCommandAck);
        if (pending != null && !pending.TryComplete(sender, data))
            AuditControl("ack_ignored_mismatch_or_stale " + BleInitAuditPolicy.CommandIdentity(data));
    }

    // No implementation in the formal app: the compiler removes these calls there.
    // The standalone audio probe passively captures the EXISTING firmware-info ACK.
    partial void ObserveExperimentalCommandResponse(byte[] data);
    partial void ResetExperimentalSession();

    public string StartManualGyroCalibration()
    {
        string message = parser.StartManualGyroCalibration();
        lock (gate)
        {
            lastNotifySummary = "gyro_calibration=" + parser.GyroCalibrationSummary;
        }
        return message;
    }

    public string GyroCalibrationSummary => parser.GyroCalibrationSummary;

    public string SetStickCalibration(Pro2StickCalibrationProfile? profile)
    {
        string summary = parser.SetStickCalibration(profile);
        lock (gate)
        {
            lastNotifySummary = "stick_calibration=" + summary;
        }
        return summary;
    }

    public string StartManualStickCenterCalibration()
    {
        return parser.StartManualStickCenterCalibration();
    }

    public Pro2StickCalibrationResult CompleteManualStickCenterCalibration()
    {
        Pro2StickCalibrationResult result =
            parser.CompleteManualStickCenterCalibration();
        lock (gate)
        {
            lastNotifySummary = "stick_center_calibration=" + result.Message;
        }
        return result;
    }

    public string StartManualStickRangeCalibration()
    {
        return parser.StartManualStickRangeCalibration();
    }

    public Pro2StickCalibrationResult CompleteManualStickRangeCalibration()
    {
        Pro2StickCalibrationResult result =
            parser.CompleteManualStickRangeCalibration();
        lock (gate)
        {
            lastNotifySummary = "stick_range_calibration=" + result.Message;
        }
        return result;
    }

    public Pro2StickCalibrationProfile StickCalibrationProfile =>
        parser.StickCalibrationProfile;

    public Pro2PhysicalStickAxes LastPhysicalStickAxes =>
        parser.LastPhysicalStickAxes;

    public string StickCalibrationSummary => parser.StickCalibrationSummary;

    public bool IsStickCalibrationCaptureActive =>
        parser.IsStickCalibrationCaptureActive;

    private void OnNotifyValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args,
        TaskCompletionSource<bool> subscription)
    {
        if (!ReferenceEquals(Volatile.Read(ref firstCommittedFd2), subscription)) return;
#if PRO2_OUTPUT_ISOLATION_EXPERIMENT
        // Not compiled into normal releases. The raw-only branch is a controlled
        // diagnostic, never a gameplay receiver: it deliberately does not parse
        // or publish state, change subscriptions, or write anything to the pad.
        long layerEntryTicks = Stopwatch.GetTimestamp();
        DateTimeOffset layerEntryUtc = DateTimeOffset.UtcNow;
        BleNotifyLayerProbe? layerProbe = Volatile.Read(ref notifyLayerProbe);
        if (layerProbe != null && sender.Uuid != NotifyFd2Uuid) layerProbe = null;
        int layerSlot = -2;
        if (layerProbe != null)
        {
            long systemTimestamp = 0;
            uint payloadLength = 0;
            try
            {
                systemTimestamp = args.Timestamp.UtcTicks;
                payloadLength = args.CharacteristicValue.Length;
            }
            catch { layerProbe.RecordMetadataError(); }
            layerSlot = layerProbe.RecordEntry(layerEntryTicks, layerEntryUtc.UtcTicks,
                systemTimestamp, payloadLength, Environment.CurrentManagedThreadId,
                Thread.CurrentThread.GetApartmentState(), Thread.CurrentThread.IsThreadPoolThread,
                SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext);
        }
        using var layerBody = new BleNotifyLayerProbe.BodyScope(layerProbe, layerSlot, layerEntryTicks);
        if (layerProbe?.MinimalReceive == true) return;
#endif
        using NotifyHandlerScope handlerScope = new(this, Stopwatch.GetTimestamp());
        byte[] data = ReadBuffer(args.CharacteristicValue);
        long nowTicks = Stopwatch.GetTimestamp();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid uuid = sender.Uuid;
        double callbackAgeMs = double.NaN;
        if (uuid == NotifyFd2Uuid)
        {
            try { callbackAgeMs = (now - args.Timestamp).TotalMilliseconds; }
            catch { /* optional delivery timestamp */ }
        }
        ConsumeNotification(subscription, uuid, uuid == NotifyLegacyUuid ? sender.AttributeHandle : (ushort)0,
            data, nowTicks, now, callbackAgeMs);
    }

    // Keep the WinRT boundary separate from parsing and queue publication so
    // synthetic notification tests exercise the same code as the radio.
    private void ConsumeNotification(TaskCompletionSource<bool> subscription, Guid uuid, ushort primaryHandle,
        byte[] data, long nowTicks, DateTimeOffset now, double callbackAgeMs)
    {
        if (!ReferenceEquals(Volatile.Read(ref firstCommittedFd2), subscription)) return;
        bool isFd2 = uuid == NotifyFd2Uuid;
        bool isPrimary = uuid == NotifyLegacyUuid;
        if (isFd2) protocolAudit.RecordFd2(data, nowTicks, callbackAgeMs);
        string reportType = isFd2
            ? "fd2"
            : isPrimary
                ? "primary_0x000e"
                : "unknown";
        ulong parseSeq;
        double rawGapMs = 0;
        double sourceAgeMs = 0;
        double bleHz;
        double viiperPushHz;
        bool logFirstPrimary = false;
        lock (gate)
        {
            if (!ReferenceEquals(firstCommittedFd2, subscription)) return;
            sourceAgeMs = latestAt == default
                ? 0
                : Math.Max(0, (now - latestAt).TotalMilliseconds);
            rawNotifyCount++;
            activeBleDiagnosticCapture?.RecordRawPayload(nowTicks, isFd2,data);
            startupRateCapture?.RecordRaw(nowTicks, isFd2);
            runtimeBatteryCapture?.RecordRaw(nowTicks, isFd2);
            parseSeq = rawNotifyCount;
            if (lastRawNotifyTicks != 0)
            {
                rawGapMs =
                    (nowTicks - lastRawNotifyTicks) * 1000.0 / Stopwatch.Frequency;
                if (rawGapMs >= 45)
                {
                    inputGap45Count++;
                }
                if (rawGapMs >= 250)
                {
                    inputGap250Count++;
                }
                if (rawGapMs >= 750)
                {
                    inputGap750Count++;
                }
            }
            NoteSample(
                nowTicks,
                ref firstRawNotifyTicks,
                ref lastRawNotifyTicks,
                ref lastRawNotifyGapTicks,
                ref maxRawNotifyGapTicks);
            if (isPrimary)
            {
                primaryInputNotifyCount++;
                NoteSample(
                    nowTicks,
                    ref firstPrimaryInputTicks,
                    ref lastPrimaryInputTicks,
                    ref lastPrimaryInputGapTicks,
                    ref maxPrimaryInputGapTicks);
                primaryInputLastLength = data.Length;
                logFirstPrimary = !primaryInputFirstPacketLogged;
                primaryInputFirstPacketLogged = true;
            }
            else if (isFd2)
            {
                fd2InputNotifyCount++;
                if (lastFd2InputTicks != 0)
                    liveNotifyGaps.Record((nowTicks - lastFd2InputTicks) * 1000.0 / Stopwatch.Frequency);
                fd2InputLastLength = data.Length;
                NoteSample(
                    nowTicks,
                    ref firstFd2InputTicks,
                    ref lastFd2InputTicks,
                    ref lastFd2InputGapTicks,
                    ref maxFd2InputGapTicks);
            }
            if (lastNotifySummaryTicks == 0 ||
                nowTicks - lastNotifySummaryTicks >= Stopwatch.Frequency)
            {
                lastNotifySummary = uuid + " len=" + data.Length +
                                    " head=" + ShortHex(data, 24);
                lastNotifySummaryTicks = nowTicks;
            }
            bleHz = SampleRate(rawNotifyCount, firstRawNotifyTicks, lastRawNotifyTicks);
            viiperPushHz = lastViiperPushHz;
        }

        if (logFirstPrimary)
        {
            connectionProgress?.Report(
                "[PRO2_PRIMARY_INPUT] first handle=0x" + primaryHandle.ToString("X4") +
                " uuid=" + uuid +
                " len=" + data.Length +
                " raw_hex=" + Convert.ToHexString(data));
        }

        if (isFd2 && researchRecorder.Enabled)
        {
            researchRecorder.TryRecord(parseSeq, now, rawGapMs, data);
            if (!researchCaptureLogged)
            {
                researchCaptureLogged = true;
                connectionProgress?.Report(
                    "[PRO2_FD2_RESEARCH] raw capture enabled path=" + researchRecorder.OutputPath);
            }
        }

        bool parsed = isFd2
            ? parser.TryParseFd2Payload(data, out GamepadState state, out string source)
            : isPrimary
                ? parser.TryParsePrimaryProPayload(data, out state, out source)
                : parser.TryParse(data, out state, out source);
        if (!parsed)
        {
            bool logFd2Failure = false;
            lock (gate)
            {
                if (!ReferenceEquals(firstCommittedFd2, subscription)) return;
                parseFailCount++;
                if (isFd2 && !fd2FirstParseFailureLogged)
                {
                    fd2FirstParseFailureLogged = true;
                    logFd2Failure = true;
                }
            }
            if (logFd2Failure)
            {
                connectionProgress?.Report(
                    "[PRO2_FD2_PARSE_FAIL] first len=" + data.Length +
                    " raw_hex=" + Convert.ToHexString(data));
            }
            if (isFd2)
            {
                spikeRecorder.AddFrame(new Pro2Fd2FrameSnapshot(
                    parseSeq,
                    now,
                    rawGapMs,
                    reportType,
                    data.Length,
                    Convert.ToHexString(data),
                    Pro2SpikeSnapshot.Axes(GamepadState.Neutral()),
                    Pro2SpikeSnapshot.Axes(GamepadState.Neutral()),
                    0,
                    Pro2SpikeSnapshot.Motion(GamepadState.Neutral()),
                    ParseOk: false,
                    ParseSource: "",
                    FilterResult: "parse_fail",
                    FilterEvents: Array.Empty<Pro2FrameFilterEventSnapshot>()));
            }
            return;
        }

        lock (gate)
        {
            if (!ReferenceEquals(firstCommittedFd2, subscription)) return;
            if (isPrimary) primaryInputParsedCount++;
            if (isFd2) fd2InputParsedCount++;
        }

        state.SourceTimestampTicks = nowTicks;
        state.RawNotificationSequence = parseSeq;
        if (state.SwitchRawImuSamples.Length > 0)
        {
            long imuSubSampleSpacingTicks = Stopwatch.Frequency / 200; // Switch-style IMU sub-samples are 5 ms apart.
            for (int i = 0; i < state.SwitchRawImuSamples.Length; i++)
            {
                int samplesAfterThis = state.SwitchRawImuSamples.Length - 1 - i;
                long sampleTicks = nowTicks - samplesAfterThis * imuSubSampleSpacingTicks;
                state.SwitchRawImuSamples[i] = ProfessionalImuConverter.Stamp(
                    state.SwitchRawImuSamples[i],
                    sampleTicks > 0 ? sampleTicks : nowTicks,
                    parseSeq);
            }
        }

        lock (gate)
        {
            if (!ReferenceEquals(firstCommittedFd2, subscription)) return;
            if (isFd2 && Pro2ChargeStatus.TryDecodeFd2(data, out var passiveCharge))
            {
                chargeStatus = passiveCharge;
                chargeStatusTicks = nowTicks;
            }
            if (batteryStatus.HasValue && batteryStatusTicks != 0 &&
                Stopwatch.GetElapsedTime(batteryStatusTicks, nowTicks).TotalSeconds <=
                    (batteryLevelSource == "runtime_notify" ? Pro2RuntimeBatteryPolicy.LevelFreshSeconds : 95))
                batteryStatus.Value.ApplyTo(state);
            if (chargeStatus.HasValue && chargeStatusTicks != 0 &&
                Stopwatch.GetElapsedTime(chargeStatusTicks, nowTicks).TotalSeconds <= 95)
                chargeStatus.Value.ApplyTo(state);
            if (isPrimary)
            {
                latestPrimaryControls = state.Clone();
                latestPrimaryControlsTicks = nowTicks;
                if (latestFd2MotionTicks != 0 &&
                    TicksToMilliseconds(nowTicks - latestFd2MotionTicks) <= 50)
                {
                    CopyMotion(latestFd2Motion, state);
                }
            }
            else if (isFd2)
            {
                latestFd2Motion = state.Clone();
                latestFd2MotionTicks = nowTicks;
                if (latestPrimaryControlsTicks != 0)
                {
                    CopyControls(latestPrimaryControls, state);
                }
            }
        }

        Pro2InputFilterResult filterResult;
        GamepadState stableState;
        GamepadState rawStateSnapshot;
        GamepadState filteredStateSnapshot;
        ulong stateSeq;
        double parsedBleHz;
        lock (gate)
        {
            if (!ReferenceEquals(firstCommittedFd2, subscription)) return;
            filterResult = stickProcessingMode == StickProcessingMode.RawDirect
                ? new Pro2InputFilterResult(state, state, Array.Empty<Pro2AxisFilterEvent>())
                : inputStability.Process(state, nowTicks);
            stableState = filterResult.AcceptedState;
            rawStateSnapshot = filterResult.RawState;
            filteredStateSnapshot = stableState;
            if (filterResult.HasAxisIntervention)
            {
                axisSpikeRejectCount += (uint)filterResult.InterventionCount;
                lastNotifySummary += " filtered=" + filterResult.PrimaryReason;
            }

            updates++;
            stateSeq = updates;
            activeBleDiagnosticCapture?.RecordParsed(nowTicks, isFd2);
            startupRateCapture?.RecordParsed(nowTicks, isFd2);
            runtimeBatteryCapture?.RecordParsed(nowTicks, isFd2);
            NoteSample(
                nowTicks,
                ref firstParsedNotifyTicks,
                ref lastParsedNotifyTicks,
                ref lastParsedNotifyGapTicks,
                ref maxParsedNotifyGapTicks);
            stableState.Updates = updates;
            rawStateSnapshot.Updates = updates;
            filteredStateSnapshot.Updates = updates;
            rawState = rawStateSnapshot;
            filteredState = filteredStateSnapshot;
            rawStateAt = now;
            filteredStateAt = now;
            latest = stableState;
            latestAt = DateTimeOffset.UtcNow;
            NoteUserActivityNoLock(stableState, nowTicks);
            if (!IsRunning && isFd2 && stableState.GyroValid && stableState.AccelValid)
                subscription.TrySetResult(true);
            if (IsRunning)
            {
                sequentialInput.Enqueue(stableState, nowTicks);
                inputSignal.Notify();
            }
            parsedBleHz = SampleRate(updates, firstParsedNotifyTicks, lastParsedNotifyTicks);
            bleHz = Math.Max(bleHz, parsedBleHz);
            lastParseSource = source;
        }

        if (isFd2 && spikeRecorder.CaptureEnabled)
        {
            Pro2Fd2FrameSnapshot frame = new(
                parseSeq,
                now,
                rawGapMs,
                reportType,
                    data.Length,
                    Convert.ToHexString(data),
                    Pro2SpikeSnapshot.Axes(rawStateSnapshot),
                    Pro2SpikeSnapshot.Axes(filteredStateSnapshot),
                    (ulong)state.Buttons,
                    Pro2SpikeSnapshot.Motion(state),
                ParseOk: true,
                ParseSource: source,
                FilterResult: filterResult.PrimaryReason,
                FilterEvents: Pro2SpikeSnapshot.Events(filterResult.Events));
            spikeRecorder.AddFrame(frame);
        }

        if (filterResult.HasAxisIntervention && inputStabilityOptions.AxisSpikeLogEnabled)
        {
            foreach (Pro2AxisFilterEvent axisEvent in filterResult.Events)
            {
                if (axisEvent.Decision == Pro2AxisFilterDecisionKind.Accept &&
                    axisEvent.RawToFilteredDelta == 0 &&
                    !axisEvent.InputSwallowed)
                {
                    continue;
                }

                Pro2AxisSpikeTelemetry telemetry = BuildSpikeTelemetry(
                    axisEvent,
                    now,
                    reportType,
                    data,
                    sourceAgeMs,
                    rawGapMs,
                    parseSeq,
                    stateSeq,
                    bleHz,
                    viiperPushHz);
                ReportAxisSpikeTelemetry(telemetry, parseSeq);
            }
        }
    }

    private void ObserveWindowsConnectionParameters(
        BluetoothLEDevice opened,
        IProgress<string> progress)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            !BleCompatibilityInspector.Current.Plan.CanReadConnectionParameters)
        {
            lock (gate)
            {
                connectionPreferenceStatus = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                    ? "read_api_unavailable" : "unsupported_pre_win11";
            }
            progress.Report("[PRO2_BLE_LINK] connection parameters cannot be read on this runtime; live FD2 notifications remain the acceptance criterion.");
            return;
        }

        try
        {
            ObserveWindows11ConnectionParameters(opened, progress);
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                connectionPreferenceStatus = "error_0x" + ex.HResult.ToString("X8");
            }
            progress.Report("[PRO2_BLE_LINK] connection parameter observation unavailable; live notification rate will be used. " +
                            ex.GetType().Name + ": " + ex.Message);
        }
    }

    private async Task ObserveGattSessionAsync(
        BluetoothLEDevice opened,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        try
        {
            GattSession? session = await connectionRecovery.AwaitAsync(
                GattSession.FromDeviceIdAsync(opened.BluetoothDeviceId).AsTask(),
                TimeSpan.FromSeconds(6), result => result?.Dispose(), cancellationToken,"open_session");
            if (session == null)
            {
                progress.Report("[PRO2_BLE_LINK] GATT session observation unavailable: null session.");
                return;
            }

            gattSession = session;
            session.SessionStatusChanged += OnGattSessionStatusChanged;
            session.MaxPduSizeChanged += OnGattMaxPduSizeChanged;
            AuditPdu(session);
            if (session.SessionStatus == GattSessionStatus.Active) AuditConnectionActive("gatt");
            if (session.CanMaintainConnection)
            {
                // Hold this session while the app owns the input. This is not
                // a report-rate request and does not bypass FD2 rate validation.
                session.MaintainConnection = true;
            }
            progress.Report("[PRO2_BLE_LINK] GATT session observer active status=" +
                            session.SessionStatus +
                            " can_maintain=" + session.CanMaintainConnection +
                            " maintain_connection=" + session.MaintainConnection);
        }
        catch (Exception ex) when (ex is not TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            progress.Report("[PRO2_BLE_LINK] GATT session observation unavailable: " +
                            ex.GetType().Name + ": " + ex.Message);
        }
    }

    private void OnBluetoothConnectionStatusChanged(
        BluetoothLEDevice sender,
        object args)
    {
        try
        {
            BluetoothConnectionStatus status = sender.ConnectionStatus;
            if (!ReferenceEquals(sender, device)) return;
            transportConnected = status == BluetoothConnectionStatus.Connected;
            if (transportConnected) AuditConnectionActive("windows");
            if (transportConnected && connectionPhase == Pro2ConnectionPhase.Connecting)
                SetConnectionPhase(Pro2ConnectionPhase.Initializing);
            else if (!transportConnected)
                SetConnectionPhase(Pro2ConnectionPhase.Disconnected);
            connectionProgress?.Report(
                "[PRO2_BLE_LINK] windows_connection_status=" + status);
            if (status == BluetoothConnectionStatus.Disconnected)
            {
                CaptureDisconnectSignal(
                    detector: "windows_connection_status",
                    bluetoothError: null);
            }
        }
        catch (Exception ex)
        {
            connectionProgress?.Report(
                "[PRO2_BLE_LINK] connection status handler failed: " + ex.Message);
        }
    }

    private void OnGattSessionStatusChanged(
        GattSession sender,
        GattSessionStatusChangedEventArgs args)
    {
        try
        {
            if (!ReferenceEquals(sender, gattSession)) return;
            if (args.Status == GattSessionStatus.Active) AuditConnectionActive("gatt");
            connectionProgress?.Report(
                "[PRO2_BLE_LINK] gatt_session_status=" + args.Status +
                " bluetooth_error=" + args.Error);
            if (args.Status == GattSessionStatus.Closed)
            {
                transportConnected = false;
                rateAccepted = false;
                SetConnectionPhase(Pro2ConnectionPhase.Disconnected);
                CaptureDisconnectSignal(
                    detector: "gatt_session_closed",
                    bluetoothError: args.Error);
            }
        }
        catch (Exception ex)
        {
            connectionProgress?.Report(
                "[PRO2_BLE_LINK] GATT session status handler failed: " + ex.Message);
        }
    }

    private void CaptureDisconnectSignal(
        string detector,
        BluetoothError? bluetoothError)
    {
        AuditSessionEnd(detector + ":" + (bluetoothError?.ToString() ?? "not_provided"));
        Pro2BleDisconnectSignal? captured = null;
        lock (gate)
        {
            activeBleDiagnosticCapture?.MarkInterrupted(detector);
            startupRateCapture?.MarkInterrupted(detector);
            if (!IsRunning)
            {
                return;
            }

            Pro2BleDisconnectSignal candidate = CreateDisconnectSignalNoLock(
                detector,
                bluetoothError,
                ageOverride: null,
                forceAbnormal: false);
            if (!disconnectSignalCaptured)
            {
                disconnectSignalCaptured = true;
                pendingDisconnectSignal = candidate;
                captured = candidate;
            }
            else if (pendingDisconnectSignal != null &&
                     pendingDisconnectSignal.BluetoothErrorCode == "not_provided" &&
                     bluetoothError.HasValue)
            {
                pendingDisconnectSignal = candidate;
                captured = candidate;
            }
        }

        if (captured != null)
        {
            connectionProgress?.Report(
                "[PRO2_BLE_DISCONNECT_SIGNAL] " + captured.TelemetryValue);
            DisconnectDetected?.Invoke(captured);
        }
    }

    private Pro2BleDisconnectSignal CreateDisconnectSignalNoLock(
        string detector,
        BluetoothError? bluetoothError,
        TimeSpan? ageOverride,
        bool forceAbnormal)
    {
        TimeSpan age = ageOverride ??
            (latestAt == default
                ? TimeSpan.MaxValue
                : DateTimeOffset.UtcNow - latestAt);
        string windowsStatus;
        try
        {
            windowsStatus = device?.ConnectionStatus.ToString() ?? "unknown";
        }
        catch
        {
            windowsStatus = "unavailable";
        }

        return new Pro2BleDisconnectSignal(
            DateTimeOffset.UtcNow,
            connectionSequence,
            detector,
            connectedAddress,
            windowsStatus,
            bluetoothError?.ToString() ?? "not_provided",
            age == TimeSpan.MaxValue ? double.PositiveInfinity : age.TotalMilliseconds,
            latest.BatteryPercent,
            latest.BatteryCharging,
            forceAbnormal ||
            Pro2BleDisconnectSignal.IsAbnormalBluetoothError(bluetoothError));
    }

    [SupportedOSPlatform("windows10.0.22000.0")]
    private void ObserveWindows11ConnectionParameters(
        BluetoothLEDevice opened,
        IProgress<string> progress)
    {
        opened.ConnectionParametersChanged += OnConnectionParametersChanged;
        lock (gate)
        {
            connectionPreferenceStatus = "observing_native";
        }

        CaptureConnectionParameters(opened, "native_initial", progress);
    }

    [SupportedOSPlatform("windows10.0.22000.0")]
    private void OnConnectionParametersChanged(BluetoothLEDevice sender, object args)
    {
        try
        {
            CaptureConnectionParameters(sender, "changed", connectionProgress);
        }
        catch (Exception ex)
        {
            connectionProgress?.Report("[PRO2_BLE_LINK] connection parameter read failed after change: " +
                                       ex.Message);
        }
    }

    private async Task<bool> EnsureUsableBlePerformanceAsync(
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        // Only isolated measurement tools wait for full rate evaluation.
        if (AutoOptimizeBleEnabled && !customConnectionParameterExperiment)
        {
            if (await TryFastConnectionAcceptanceAsync(progress, cancellationToken)) return true;
            var optimization=await RunAdaptiveConnectionOptimizationAsync(progress, cancellationToken, initializing: true);
            Pro2RateEvidence evidence = GetRateEvidence();
            // Do not use the lifetime average spanning several slow/fast presets.
            // A diagnostic result does not control the interactive output gate.
            bool keep=transportConnected && ShouldKeepLiveInput(evidence.Fd2Hz, evidence.ParsedHz,
                evidence.Fd2Count, evidence.ParsedCount);
            progress.Report("[FD2_ACCEPTANCE] optimizer_result="+optimization.Code+" keep_live_connection="+keep+
                " measured_fd2_hz="+evidence.Fd2Hz.ToString("F2")+" measured_parsed_hz="+evidence.ParsedHz.ToString("F2")+
                " recommended_hz=60 high_rate_not_inferred_from_interval=true metrics_scope=see_field_names "+MetricsSummary);
            return keep;
        }
        int nativeObservationMs = WindowsBlePreferencePolicy.NativeObservationMilliseconds(
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000), PureSoftware133Mode.IsEnabled);
        progress.Report("[PRO2_BLE_LINK] allowing native Pro2/Windows parameter negotiation before evaluating fallback; native_observation_ms=" +
            nativeObservationMs + "; API request success is not FD2 rate acceptance.");
        if (customConnectionParameterExperiment || (PureSoftware133Mode.IsEnabled &&
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
            BleCompatibilityInspector.Current.Plan.CanReadConnectionParameters))
            win11BeforeParameters = await CaptureParameterTrialAsync("BEFORE_NATIVE", nativeObservationMs, progress, cancellationToken);
        else
            await Task.Delay(nativeObservationMs, cancellationToken);

        if (device != null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
            BleCompatibilityInspector.Current.Plan.CanReadConnectionParameters)
        {
            TryCaptureWindows11ConnectionParameters(device, "native_settled", progress);
        }

        BlePerformanceSnapshot native = GetPerformanceSnapshot();
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            progress.Report("[WIN11_BLE_BASELINE] " + FormatPerformanceSnapshot(native));
        if (MeetsTargetPerformance(native))
        {
            win11ParameterRouteStatus = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                ? "native_accepted_without_request" : "not_applicable_win10";
            SetLinkRateClass(native, degraded: false);
            progress.Report("[PRO2_BLE_LINK] native link accepted " + FormatPerformanceSnapshot(native));
            return true;
        }

        Win11ParameterRoute parameterRoute = Win11ParameterRoute.UnvalidatedEnvironment;
        if ((customConnectionParameterExperiment || PureSoftware133Mode.IsEnabled) && device != null &&
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
            BleCompatibilityInspector.Current.Plan.CanRequestPreferredParameters &&
            BleCompatibilityInspector.Current.Plan.CanReadConnectionParameters)
        {
            BluetoothAdapterDiagnosticInfo? adapter = null;
            bool singleAuditedAdapter = false;
            if (!customConnectionParameterExperiment)
            {
                try
                {
                    SystemBluetoothSnapshot environment = await SystemBluetoothDiagnostics.CaptureAsync(cancellationToken);
                    adapter = Win11ValidatedConnectionProfile.SingleAuditedAdapter(environment);
                    singleAuditedAdapter = adapter != null;
                    progress.Report("[WIN11_ADAPTER_SCOPE] count=" + environment.Adapters.Count +
                        " single_audited_adapter=" + singleAuditedAdapter +
                        " default_radio_is_not_link_ownership_proof=true");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { progress.Report("[WIN11_7P5_POLICY] adapter_audit_unavailable=" + ex.GetType().Name); }
            }
            parameterRoute = Win11ValidatedConnectionProfile.Select(
                BleCompatibilityInspector.Current.Facts, adapter, customConnectionParameterExperiment);
            win11ParameterRouteStatus = parameterRoute.ToString();
            progress.Report("[WIN11_7P5_POLICY] route=" + parameterRoute +
                " allow_custom_request=" + Win11ValidatedConnectionProfile.AllowsCustomRequest(parameterRoute) +
                " profile=" + Win11ValidatedConnectionProfile.ProfileId +
                " vid=" + (adapter?.Vid ?? "not_probed") + " pid=" + (adapter?.Pid ?? "not_probed") +
                " driver_version=" + (adapter?.DriverVersion ?? "not_probed") +
                " system_writes=false unknown_environments_require_isolated_diagnostic=true");
        }
        if (Win11ValidatedConnectionProfile.AllowsCustomRequest(parameterRoute) && device != null &&
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            bool submitted = TryRequestWindows11CustomParameters(device, progress);
            win11CompatibilityTrialAttempted = true;
            if (submitted)
            {
                ResetPerformanceCounters();
                win11AfterCustomParameters = await CaptureParameterTrialAsync("AFTER_CUSTOM_7P5", 10000, progress, cancellationToken);
                TryCaptureWindows11ConnectionParameters(device, "custom_7p5_settled", progress);
                BlePerformanceSnapshot custom = GetPerformanceSnapshot();
                progress.Report("[WIN11_7P5_ABI] " + (customConnectionParameters?.GetterTelemetry ?? "payload_unavailable"));
                ReportWindows11FallbackComparison(native, custom, progress);
                BleMeasuredTrialResult customDecision = BleMeasuredTrialPolicy.Evaluate(
                    ToMeasuredTrialSample(win11BeforeParameters!, transportConnected),
                    ToMeasuredTrialSample(win11AfterCustomParameters, transportConnected));
                progress.Report("[WIN11_REQUEST_RETENTION] kind=custom result=" + customDecision.Code +
                    " retained=" + customDecision.RetainRequest + " long_term_stability_proven=false");
                if (customDecision.RetainRequest)
                {
                    SetLinkRateClass(custom, degraded: !MeetsTargetPerformance(custom));
                    progress.Report("[WIN11_7P5_ABI] measured_preflight_passed=" + MeetsTargetPerformance(custom) + " route=" + parameterRoute +
                        "; request retained for this session, live FD2 monitor remains active; long-term stability not inferred.");
                    return true;
                }
                progress.Report("[WIN11_7P5_ABI] measured_preflight_passed=false; releasing custom request and evaluating known preset fallback.");
            }
            connectionParametersRequest?.Dispose();
            connectionParametersRequest = null;
            customConnectionParameters = null;
            retainedConnectionPreference = null;
            if (submitted)
            {
                await Task.Delay(1000, cancellationToken);
                TryCaptureWindows11ConnectionParameters(device, "custom_released", progress);
            }
        }

        if (device != null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
            BleCompatibilityInspector.Current.Plan.CanRequestPreferredParameters)
        {
            progress.Report("[PRO2_BLE_LINK] untouched native link below target; evaluating Windows preset (not a 133Hz guarantee). target_hz=" +
                            (PureSoftware133Mode.IsEnabled
                                ? PureSoftware133Mode.MinimumAcceptedHz
                                : MinimumTargetNotifyRateHz).ToString("F1"));
            BleTrialMeasurement presetBefore = await CaptureParameterTrialAsync("BEFORE_PRESET", 10000, progress, cancellationToken);
            if (presetBefore.Fd2Hz >= 128 && presetBefore.ParsedHz >= 128 && presetBefore.ConnectedAtEnd &&
                presetBefore.LastInputAgeMs < 500)
            {
                SetLinkRateClass(GetPerformanceSnapshot(), degraded: false);
                progress.Report("[WIN11_REQUEST_RETENTION] native_recovered_before_preset=true request_sent=false");
                return true;
            }
            if (TryRequestWindows11ThroughputFallback(device, progress, presetBefore.Fd2Hz))
            {
                BleTrialMeasurement presetAfter = await CaptureParameterTrialAsync("AFTER_PRESET", 10000, progress, cancellationToken);
                TryCaptureWindows11ConnectionParameters(device, "fallback_settled", progress);
                BleMeasuredTrialResult decision = BleMeasuredTrialPolicy.Evaluate(
                    ToMeasuredTrialSample(presetBefore, transportConnected),
                    ToMeasuredTrialSample(presetAfter, transportConnected));
                progress.Report("[WIN11_REQUEST_RETENTION] kind=public_preset before_fd2_hz=" + presetBefore.Fd2Hz.ToString("F2") +
                    " after_fd2_hz=" + presetAfter.Fd2Hz.ToString("F2") + " result=" + decision.Code +
                    " retained=" + decision.RetainRequest + " no_synthetic_reports=true");
                if (decision.RetainRequest)
                {
                    BlePerformanceSnapshot measured = GetPerformanceSnapshot();
                    SetLinkRateClass(measured, degraded: !MeetsTargetPerformance(measured));
                    return true;
                }
                connectionParametersRequest?.Dispose();
                connectionParametersRequest = null;
                retainedConnectionPreference = null;
                lock (gate) connectionPreferenceStatus = "preset_released_" + decision.Code;
                await Task.Delay(1000, cancellationToken);
                TryCaptureWindows11ConnectionParameters(device, "preset_released", progress);
            }
            else if (connectionParametersRequest != null && retainedConnectionPreference == null)
            { connectionParametersRequest.Dispose(); connectionParametersRequest = null; }
        }
        else
        {
            await Task.Delay(1800, cancellationToken);
            BlePerformanceSnapshot measured = GetPerformanceSnapshot();
            if (MeetsTargetPerformance(measured))
            {
                SetLinkRateClass(measured, degraded: false);
                progress.Report("[PRO2_BLE_LINK] notification-rate fallback accepted " +
                                FormatPerformanceSnapshot(measured));
                return true;
            }
        }

        BlePerformanceSnapshot failed = GetPerformanceSnapshot();
        if (PureSoftware133Mode.IsEnabled)
        {
            lock (gate)
            {
                linkRateClass = "below_133hz_required";
                lastPerformanceFailure =
                    "真实 BLE 已连接，但 133Hz 验收未通过；要求 raw/parsed >= " +
                    PureSoftware133Mode.MinimumAcceptedHz.ToString("F1") +
                    "Hz，实测 " + FormatPerformanceSnapshot(failed);
                status = lastPerformanceFailure;
            }
            if (HasUsableLivePerformance(failed))
            {
                lock (gate)
                {
                    lastPerformanceWarning = lastPerformanceFailure;
                    rateAccepted = false;
                }
                progress.Report("[PRO2_BLE_LINK] RATE_LIMITED_KEEP_CONNECTED " + lastPerformanceFailure +
                    " physical_disconnect=false virtual_output_allowed=" + Pro2GameplayRatePolicy.CanPlay(
                        true, transportConnected, failed.RawNotifications,
                        failed.ParsedNotifications, lastParsedNotifyTicks == 0 ? double.PositiveInfinity :
                        Stopwatch.GetElapsedTime(lastParsedNotifyTicks).TotalMilliseconds) +
                    " recommended_hz=60 cadence=fresh_source_only");
                return true;
            }
            progress.Report("[PRO2_BLE_LINK] REJECTED " + lastPerformanceFailure);
            return false;
        }

        if (HasUsableLivePerformance(failed))
        {
            string warning = "BLE 输入保持 live，但没有达到 66.7 Hz 目标；虚拟 USB 将保持用户选择的刷新率并重复 latest_state：" +
                             FormatPerformanceSnapshot(failed);
            lock (gate)
            {
                lastPerformanceWarning = warning;
            }
            SetLinkRateClass(failed, degraded: true);
            progress.Report("[PRO2_BLE_LINK] DEGRADED_ACCEPTED " + warning);
            return true;
        }

        lock (gate)
        {
            linkRateClass = "below_minimum";
            lastPerformanceFailure = "BLE 链路未达到最低 10 Hz live 等级：" +
                                      FormatPerformanceSnapshot(failed);
            status = lastPerformanceFailure;
        }
        progress.Report("[PRO2_BLE_LINK] REJECTED " + lastPerformanceFailure);
        return false;
    }

    [SupportedOSPlatform("windows10.0.22000.0")]
    private bool TryRequestWindows11CustomParameters(BluetoothLEDevice source, IProgress<string> progress)
    {
        try
        {
            customConnectionParameters = new Win11CustomConnectionParameters();
            progress.Report("[WIN11_7P5_ABI] mode=" + win11ParameterRouteStatus +
                " isolated_cli=" + customConnectionParameterExperiment.ToString().ToLowerInvariant() +
                " min=6 max=6 latency=0 timeout=600 " +
                "interval_ms=7.50 implementation=own_winrt_abi_object official_constructor=false " +
                "registry_written=false drivers_changed=false; submitting once, measured FD2 decides success.");
            connectionParametersRequest?.Dispose();
            connectionParametersRequest = null;
            connectionParametersRequest = source.RequestPreferredConnectionParameters(customConnectionParameters.Parameters);
            retainedConnectionPreference = connectionParametersRequest.Status == BluetoothLEPreferredConnectionParametersRequestStatus.Success
                ? customConnectionParameters.Parameters : null;
            lock (gate) connectionPreferenceStatus = "custom_7p5_" + connectionParametersRequest.Status;
            progress.Report("[WIN11_7P5_ABI] request_status=" + connectionParametersRequest.Status +
                " " + customConnectionParameters.GetterTelemetry + " rate_accepted=false_until_measurement");
            return connectionParametersRequest.Status == BluetoothLEPreferredConnectionParametersRequestStatus.Success;
        }
        catch (Exception ex)
        {
            lock (gate) connectionPreferenceStatus = "custom_7p5_error_0x" + ex.HResult.ToString("X8");
            progress.Report("[WIN11_7P5_ABI] rejected_hresult=0x" + ex.HResult.ToString("X8") +
                " exception=" + ex.GetType().Name + " " + ex.Message +
                " " + (customConnectionParameters?.GetterTelemetry ?? "payload_not_created"));
            return false;
        }
    }

    private async Task<BleTrialMeasurement> CaptureParameterTrialAsync(
        string phase, int milliseconds, IProgress<string> progress, CancellationToken token)
    {
        long captureStartTicks = Stopwatch.GetTimestamp();
        var capture = new Win10BleDiagnosticCapture(captureStartTicks, DateTimeOffset.UtcNow,includeDeviceTiming:true);
        lock (gate)
        {
            if (activeBleDiagnosticCapture != null) throw new InvalidOperationException("BLE capture already active.");
            activeBleDiagnosticCapture = capture;
        }
        Win10BleDiagnosticSamples samples;
        ushort interval;
        string preference;
        BluetoothLEDevice? deviceAtCapture = device;
        double lastInputAge;
        bool connectedAtEnd;
        try
        {
            await BleMeasurementWindow.WaitUntilElapsedAsync(
                captureStartTicks, TimeSpan.FromMilliseconds(milliseconds), token);
            lock (gate)
            {
                samples = capture.Snapshot(Stopwatch.GetTimestamp());
                interval = connectionIntervalUnits;
                preference = connectionPreferenceStatus;
                lastInputAge = lastParsedNotifyTicks == 0 ? double.PositiveInfinity :
                    Stopwatch.GetElapsedTime(lastParsedNotifyTicks).TotalMilliseconds;
                connectedAtEnd = transportConnected && ReferenceEquals(device, deviceAtCapture) && samples.Interruption.Length == 0;
            }
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(activeBleDiagnosticCapture, capture)) activeBleDiagnosticCapture = null;
            }
        }
        var exactGaps = new NotifyGapWindow();
        for (int i = 1; i < samples.Fd2Ticks.Length; i++)
            exactGaps.Record(Stopwatch.GetElapsedTime(samples.Fd2Ticks[i - 1], samples.Fd2Ticks[i]).TotalMilliseconds);
        exactGaps.SummarizeAndReset(out NotifyGapSummary exactSummary);
        var trial = new BleTrialMeasurement(phase, samples.DurationSeconds,
            samples.Fd2Count / samples.DurationSeconds, samples.ParsedCount / samples.DurationSeconds,
            samples.Fd2Count, samples.ParsedCount, interval, preference,
            Win10BleDiagnostic.BuildGapStatistics(samples.Fd2Ticks), lastInputAge, connectedAtEnd, exactSummary,
            capture.SnapshotDeviceTiming());
        progress.Report("[WIN11_PARAMETER_TRIAL] phase=" + phase + " duration_s=" + trial.DurationSeconds.ToString("F2") +
            " fd2_hz=" + trial.Fd2Hz.ToString("F2") + " parsed_hz=" + trial.ParsedHz.ToString("F2") +
            " actual_interval_ms=" + (trial.ConnectionIntervalUnits > 0 ? (trial.ConnectionIntervalUnits * 1.25).ToString("F2") : "unavailable") +
            " p50_gap_ms=" + trial.Gaps.P50Ms.ToString("F2") + " p95_gap_ms=" + trial.Gaps.P95Ms.ToString("F2") +
            " request_status=" + trial.RequestStatus+" "+trial.DeviceTiming!.ToLogFields());
        return trial;
    }

    [SupportedOSPlatform("windows10.0.22000.0")]
    private bool TryRequestWindows11ThroughputFallback(
        BluetoothLEDevice source,
        IProgress<string> progress, double measuredNativeHz = double.NaN)
    {
        return TryRequestWindows11ThroughputPreference(source, "fallback", progress, measuredNativeHz);
    }

    [SupportedOSPlatform("windows10.0.22000.0")]
    private bool TryRequestWindows11ThroughputPreference(
        BluetoothLEDevice source,
        string reason,
        IProgress<string> progress, double measuredNativeHz = double.NaN)
    {
        if (!BleCompatibilityInspector.Current.Plan.CanRequestPreferredParameters)
        {
            progress.Report("[PRO2_BLE_LINK] public request API unavailable; keeping native connection and measuring FD2.");
            return false;
        }
        try
        {
            if (AutoOptimizeBleEnabled && fastConnectionPreference != null && retainedConnectionPreference != null)
            {
                progress.Report("[PRO2_BLE_LINK] preference_retained reason=" + reason +
                    " preset=" + fastConnectionPreference.Id + " request_sent=false fd2_check_pending=true");
                return true;
            }
            BluetoothLEPreferredConnectionParameters preferred =
                BluetoothLEPreferredConnectionParameters.ThroughputOptimized;
            uint currentInterval;
            lock (gate) currentInterval = connectionIntervalUnits;
            WindowsBlePreferenceDecision decision = WindowsBlePreferencePolicy.Decide(
                PureSoftware133Mode.IsEnabled, reason, currentInterval,
                preferred.MinConnectionInterval, preferred.MaxConnectionInterval, preferred.ConnectionLatency,
                double.IsFinite(measuredNativeHz) ? measuredNativeHz : GetPerformanceSnapshot().NotifyRateHz);
            if (decision != WindowsBlePreferenceDecision.Request &&
                decision != WindowsBlePreferenceDecision.RequestPartialImprovement)
            {
                lock (gate) connectionPreferenceStatus = reason + "_" + decision;
                progress.Report("[PRO2_BLE_LINK] preference_skipped reason=" + reason +
                    " decision=" + decision + " current_interval_units=" + currentInterval +
                    " preset=" + FormatPreferredConnectionParameters(preferred) +
                    " request_sent=false registry_written=false; retaining native FD2 measurement.");
                return false;
            }
            progress.Report("[PRO2_BLE_LINK] requesting " + reason + " " +
                            FormatPreferredConnectionParameters(preferred) + " decision=" + decision +
                            "; request success alone never enables 133Hz output.");
            connectionParametersRequest?.Dispose();
            connectionParametersRequest = source.RequestPreferredConnectionParameters(preferred);
            retainedConnectionPreference = connectionParametersRequest.Status == BluetoothLEPreferredConnectionParametersRequestStatus.Success
                ? preferred : null;
            lock (gate)
            {
                connectionPreferenceStatus = reason + "_" + connectionParametersRequest.Status;
            }
            progress.Report("[PRO2_BLE_LINK] " + reason + " request status=" +
                            connectionParametersRequest.Status);
            return connectionParametersRequest.Status ==
                   BluetoothLEPreferredConnectionParametersRequestStatus.Success;
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                connectionPreferenceStatus = reason + "_error_0x" + ex.HResult.ToString("X8");
            }
            progress.Report("[PRO2_BLE_LINK] " + reason + " request failed: " + ex.Message);
            return false;
        }
    }

    [SupportedOSPlatform("windows10.0.22000.0")]
    private void TryCaptureWindows11ConnectionParameters(
        BluetoothLEDevice source,
        string reason,
        IProgress<string>? progress)
    {
        if (!BleCompatibilityInspector.Current.Plan.CanReadConnectionParameters) return;
        try
        {
            CaptureConnectionParameters(source, reason, progress);
        }
        catch (Exception ex)
        {
            progress?.Report("[PRO2_BLE_LINK] parameter read failed reason=" + reason +
                             " error=" + ex.Message);
        }
    }

    [SupportedOSPlatform("windows10.0.22000.0")]
    private void CaptureConnectionParameters(
        BluetoothLEDevice source,
        string reason,
        IProgress<string>? progress)
    {
        BluetoothLEConnectionParameters? parameters = source.GetConnectionParameters();
        if (parameters == null)
        {
            progress?.Report("[PRO2_BLE_LINK] parameters reason=" + reason +
                             " unavailable (device is not connected yet).");
            return;
        }

        string summary = FormatConnectionParameters(parameters);
        bool changed;
        lock (gate)
        {
            connectionIntervalUnits = parameters.ConnectionInterval;
            connectionLatency = parameters.ConnectionLatency;
            connectionLinkTimeout = parameters.LinkTimeout;
            changed = summary != lastConnectionParametersSummary;
            lastConnectionParametersSummary = summary;
        }

        if (changed || reason != "changed")
        {
            progress?.Report("[PRO2_BLE_LINK] parameters reason=" + reason + " " + summary);
        }
    }

    private async Task<bool> WaitForLiveInputAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HasFreshInput(TimeSpan.FromMilliseconds(500)))
            {
                return true;
            }

            await Task.Delay(50, cancellationToken);
        }

        return false;
    }

    private bool CommitFirstLiveFrame(TaskCompletionSource<bool> firstFrame, bool interactive)
    {
        lock (gate)
        {
            if (!ReferenceEquals(firstCommittedFd2, firstFrame) || !transportConnected || IsRunning ||
                !firstFrame.Task.IsCompletedSuccessfully || !firstFrame.Task.Result ||
                latestAt == default || lastParsedNotifyTicks == 0 || fd2InputParsedCount == 0) return false;
            // Keep the newest real input, never replay an initialization backlog.
            sequentialInput.ResetTo(latest, lastParsedNotifyTicks);
            disconnectSignalCaptured = false;
            pendingDisconnectSignal = null;
            connectionSequence++;
            if (interactive) BeginPassiveInputCheckNoLock();
            IsRunning = true;
            lastUserActivityTicks = Stopwatch.GetTimestamp();
        }
        inputSignal.Notify();
        return true;
    }

    private static async Task<bool> WaitForFd2MotionAsync(
        Task<bool> firstFrame, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try { return await firstFrame.WaitAsync(timeout, cancellationToken); }
        catch (TimeoutException) { return false; }
    }

    private bool HasFreshInput(TimeSpan maximumAge)
    {
        lock (gate)
        {
            return latestAt != default &&
                   DateTimeOffset.UtcNow - latestAt <= maximumAge;
        }
    }

    private void StartRumbleWriter(IProgress<string> progress)
    {
        if (rumbleWriterTask is { IsCompleted: false })
        {
            return;
        }

        var writerCts = new CancellationTokenSource();
        rumbleWriterCts = writerCts;
        rumbleSignal = new SemaphoreSlim(0, 1);
        lock (writeGate)
        {
            rumbleQueue.Reset();
            ordinaryRumbleHold.Reset();
            rumbleTransportMetrics.Reset();
            rumbleNativeQueuedCount = rumbleNativeWrittenCount = 0;
            rumbleNativeMismatchCount = rumbleNativeScaledCount = 0;
            rumbleQueuedCount = 0;
            rumbleWrittenCount = 0;
            rumbleCoalescedCount = 0;
            rumbleFailureCount = 0;
        }
        rumbleWriterTask = Task.Run(
            () => RumbleWriterLoopAsync(progress, writerCts.Token));
        progress.Report("[PRO2_OUTPUT] BLE writer started: native_pro2=adaptive_original_events; converted=adaptive_ordered_events; all_modes_max_queue_ms=30; overload=measured_lossy_event_selection; native_payload_preserved=true; pro1_frequency_mapping=pro2_log96 ps5_pcm_frequency_mapping=" + Pro2RumbleFrequencyPolicy.Mapping + "; minimum_write_ms=7.5; ordinary_state_refresh_target_ms=12; refresh_clock=write_start; refresh_scope=xbox_ps5_only; refresh_not_source_event=true.");
    }

    private async Task RumbleWriterLoopAsync(
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        long lastWriteTicks = 0;
        long previousNativeStarted = 0, previousNativeCompleted = 0;
        double observedNativeServiceMs = 0;
        using var nativePacer = new NativeRumblePacer();
        rumblePacerBackend = nativePacer.Backend;
        progress.Report("[PRO2_RUMBLE_PACER] backend=" + rumblePacerBackend +
            " scope=all_modes global_timer_resolution_changed=false scheduling_not_air_delivery=true");
        while (!cancellationToken.IsCancellationRequested)
        {
            SemaphoreSlim? signal = rumbleSignal;
            if (signal == null)
            {
                return;
            }

            bool refreshActive;
            double refreshDueMs;
            lock (writeGate)
            {
                refreshActive = ordinaryRumbleHold.Active;
                refreshDueMs = ordinaryRumbleHold.MillisecondsUntilDue(Stopwatch.GetTimestamp());
            }
            // One timed wake in the existing writer, not an independent timer
            // producer. Cancel and join the loser so a leftover signal waiter
            // cannot steal a later source command. Due is from write START.
            await RumbleWriterWake.WaitAsync(signal, refreshDueMs, nativePacer, cancellationToken);
            if (rumblePacerBackend != nativePacer.Backend)
            {
                rumblePacerBackend = nativePacer.Backend;
                progress.Report("[PRO2_RUMBLE_PACER] backend=" + rumblePacerBackend);
            }
            const double minimumWriteIntervalMs = Pro2RumblePacingPolicy.MinimumWriteIntervalMs;
            if (lastWriteTicks != 0)
            {
                double elapsedMs =
                    (Stopwatch.GetTimestamp() - lastWriteTicks) *
                    1000.0 /
                    Stopwatch.Frequency;
                double remainingMs = minimumWriteIntervalMs - elapsedMs;
                if (remainingMs > 0)
                {
                    if (rumbleQueue.Count > 0 || refreshActive)
                    {
                        await nativePacer.DelayAsync(TimeSpan.FromMilliseconds(remainingMs), cancellationToken);
                        if (rumblePacerBackend != nativePacer.Backend)
                        {
                            rumblePacerBackend = nativePacer.Backend;
                            progress.Report("[PRO2_RUMBLE_PACER] backend=" + rumblePacerBackend);
                        }
                    }
                    else await Task.Delay(TimeSpan.FromMilliseconds(remainingMs), cancellationToken);
                }
            }

            await nfcOutputGate.WaitAsync(cancellationToken);
            try
            {
            if(IsReadingNfc) continue;
            Pro2QueuedRumble? queued;
            lock (writeGate)
            {
                rumbleQueue.ConfigureServiceBudget(Math.Max(minimumWriteIntervalMs, observedNativeServiceMs));
                rumbleQueue.TryDequeue(Stopwatch.GetTimestamp(), out queued);
                if (queued == null)
                    ordinaryRumbleHold.TryCreate(Stopwatch.GetTimestamp(), sourcePending: false,
                        (byte)(rumblePacketId++ & 15), out queued);
            }
            if (queued == null)
            {
                continue;
            }

            GattCharacteristic? characteristic = rumbleCharacteristic;
            if (characteristic == null)
            {
                continue;
            }

            long writeStarted = Stopwatch.GetTimestamp();
            try
            {
                Task<GattCommunicationStatus> writeTask;
                lock (writeGate)
                {
                    if (queued.GeneratedKind == "refresh" && !ordinaryRumbleHold.IsCurrent(queued))
                    {
                        ordinaryRumbleHold.RefreshSuperseded();
                        continue;
                    }
                    // Start the GATT call while holding the producer lock.
                    // A stop accepted after this point cannot retract an already
                    // in-flight write, but it cancels every not-yet-started refresh.
                    writeStarted = Stopwatch.GetTimestamp();
                    writeTask = WriteCharacteristicAsync(characteristic, queued.Data, cancellationToken);
                }
                GattCommunicationStatus status = await writeTask;
                long completed = Stopwatch.GetTimestamp();
                bool success = status == GattCommunicationStatus.Success;
                rumbleQueue.MarkWriteResult(queued, success);
                rumbleTransportMetrics.ObserveWrite(queued.EnqueuedTicks, writeStarted, completed, success,
                    queued.Native, queued.Data, queued.GeneratedKind);
                lock (writeGate) ordinaryRumbleHold.Written(queued, success, completed, writeStarted);
                if (!success) rumbleQueue.TryEnqueueFailureStop(queued, completed);
                {
                    // Estimate service cadence only when work was already waiting.
                    // Idle source gaps must not be mistaken for slow radio capacity.
                    if (previousNativeStarted != 0 && queued.EnqueuedTicks <= previousNativeCompleted)
                    {
                        double activeGapMs = Stopwatch.GetElapsedTime(previousNativeStarted, writeStarted).TotalMilliseconds;
                        if (activeGapMs > 0 && activeGapMs <= 250)
                            observedNativeServiceMs = observedNativeServiceMs == 0 ? activeGapMs :
                                observedNativeServiceMs * 0.8 + activeGapMs * 0.2;
                    }
                    else observedNativeServiceMs *= 0.8;
                    previousNativeStarted = writeStarted; previousNativeCompleted = completed;
                }
                // All streams already wait inside the GATT write. Pace from
                // its start, not completion, to avoid adding another BLE interval.
                lastWriteTicks = writeStarted;
                lock (writeGate)
                {
                    if (status == GattCommunicationStatus.Success)
                    {
                        rumbleWrittenCount++;
                        if (queued.Native) rumbleNativeWrittenCount++;
                    }
                    else
                    {
                        rumbleFailureCount++;
                    }
                }
                if (status != GattCommunicationStatus.Success)
                {
                    progress.Report("[PRO2_OUTPUT] BLE writer status=" + status);
                }
                if (queued.Native && (rumbleNativeWrittenCount <= 3 || rumbleNativeWrittenCount % 100 == 0))
                    progress.Report("[PRO2_RUMBLE_NATIVE] queued=" + rumbleNativeQueuedCount +
                        " written=" + rumbleNativeWrittenCount + " scaled=" + rumbleNativeScaledCount +
                        " unity_payload_mismatch=" + rumbleNativeMismatchCount +
                        " gain=" + RumbleGain.ToString("F2") + " " + RumbleProfile.Telemetry + " " + rumbleQueue.Telemetry +
                        " write_status=" + status + " ble=" + Convert.ToHexString(queued.Data));
                uint convertedWritten = rumbleWrittenCount - rumbleNativeWrittenCount;
                if (!queued.Native && (convertedWritten <= 3 || convertedWritten % 100 == 0))
                    progress.Report("[PRO2_RUMBLE_CONVERTED] source=" + queued.Source +
                        " written=" + convertedWritten + " gain=" + RumbleGain.ToString("F2") + " " + RumbleProfile.Telemetry +
                        " " + rumbleQueue.Telemetry + " write_status=" + status +
                        " generated_kind=" + queued.GeneratedKind + " " + ordinaryRumbleHold.Telemetry +
                        " ble=" + Convert.ToHexString(queued.Data));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                rumbleQueue.MarkWriteResult(queued, false);
                rumbleTransportMetrics.ObserveWrite(queued.EnqueuedTicks, writeStarted,
                    Stopwatch.GetTimestamp(), false, queued.Native, queued.Data, queued.GeneratedKind);
                lock (writeGate)
                {
                    ordinaryRumbleHold.Written(queued, false, Stopwatch.GetTimestamp());
                    rumbleQueue.TryEnqueueFailureStop(queued, Stopwatch.GetTimestamp());
                    rumbleFailureCount++;
                }
                progress.Report("[PRO2_OUTPUT] BLE writer exception=" + ex.Message);
            }
            finally
            {
                // A capacity-one wake signal is a notification, not a packet
                // counter. Re-arm while FIFO still has work, even without a new producer.
                if (rumbleQueue.Count > 0)
                {
                    try { signal.Release(); }
                    catch (SemaphoreFullException) { }
                }
            }
            }
            finally { nfcOutputGate.Release(); }
        }
    }

    private async Task StopRumbleWriterAsync(bool allowFinalNeutral = true)
    {
        lock (writeGate) ordinaryRumbleHold.Invalidate();
        CancellationTokenSource? writerCts = rumbleWriterCts;
        Task? writerTask = rumbleWriterTask;
        SemaphoreSlim? signal = rumbleSignal;
        rumbleWriterCts = null;
        rumbleWriterTask = null;
        rumbleSignal = null;

        if (writerCts != null)
        {
            writerCts.Cancel();
        }
        if (signal != null)
        {
            try
            {
                signal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }
        if (writerTask != null)
        {
            try
            {
                await writerTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
        // After the single writer is joined, make one bounded final neutral
        // attempt before releasing the GATT service. Never replay old effects.
        GattCharacteristic? stoppingCharacteristic = rumbleCharacteristic;
        bool hadOutput = writerTask != null && stoppingCharacteristic != null &&
            (rumbleQueue.LastWrittenActive || rumbleQueuedCount > 0);
        if (hadOutput && Pro2SleepSafety.CanSendShutdownStop(allowFinalNeutral, HasConnectedBleOwner()))
        {
            long started = Stopwatch.GetTimestamp();
            byte[] neutral = rumbleQueue.LastWrittenNeutral;
            try
            {
                using var stopDeadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                var status = await WriteCharacteristicAsync(stoppingCharacteristic!, neutral, stopDeadline.Token);
                rumbleTransportMetrics.ObserveWrite(started, started, Stopwatch.GetTimestamp(),
                    status == GattCommunicationStatus.Success, false, neutral, "shutdown_stop");
                connectionProgress?.Report("[PRO2_RUMBLE_SHUTDOWN] neutral_attempted=true status=" + status +
                    " playback_confirmed=false");
            }
            catch (Exception ex)
            {
                rumbleTransportMetrics.ObserveWrite(started, started, Stopwatch.GetTimestamp(),
                    false, false, neutral, "shutdown_stop");
                connectionProgress?.Report("[PRO2_RUMBLE_SHUTDOWN] neutral_attempted=true error=" + ex.GetType().Name +
                    " playback_confirmed=false");
            }
        }
        else if (hadOutput)
        {
            connectionProgress?.Report("[PRO2_RUMBLE_SHUTDOWN] neutral_attempted=false reason=link_released_or_disconnected reconnect_requested=false");
        }
        if (rumbleTransportMetrics.TrySnapshot(Stopwatch.GetTimestamp(), out string finalRumble, force: true))
        {
            connectionProgress?.Report("[PRO2_RUMBLE_TRANSPORT] final=true " + finalRumble +
                " pacer=" + rumblePacerBackend);
            connectionProgress?.Report("[PRO2_RUMBLE_QUEUE] final=true " + rumbleQueue.Telemetry);
            lock (writeGate)
                connectionProgress?.Report("[PRO2_RUMBLE_HOLD] final=true " + ordinaryRumbleHold.Telemetry);
        }
        lock (writeGate) { rumbleQueue.Reset(); ordinaryRumbleHold.Reset(); }
        signal?.Dispose();
        writerCts?.Dispose();
    }

    private static async Task<GattCommunicationStatus> WriteCharacteristicAsync(
        GattCharacteristic characteristic,
        byte[] data,
        CancellationToken cancellationToken = default)
    {
        GattWriteOption option =
            (characteristic.CharacteristicProperties & GattCharacteristicProperties.WriteWithoutResponse) != 0
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;
        return await characteristic.WriteValueAsync(ToBuffer(data), option).AsTask(cancellationToken);
    }

    private async Task<GattCommunicationStatus> WriteCharacteristicWithRetryAsync(
        GattCharacteristic characteristic,
        byte[] data,
        string label,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        GattCommunicationStatus status = GattCommunicationStatus.Unreachable;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            long writeStarted = Stopwatch.GetTimestamp();
            AuditControl("gatt_write_begin label=" + label + " " + BleInitAuditPolicy.CommandIdentity(data) +
                " attempt=" + attempt + " payload_logged=false");
            try { status = await WriteCharacteristicAsync(characteristic, data); }
            catch (Exception ex)
            {
                AuditControl("gatt_write_exception label=" + label + " type=" + ex.GetType().Name +
                    " hresult=0x" + ex.HResult.ToString("X8") +
                    " elapsed_ms=" + Stopwatch.GetElapsedTime(writeStarted).TotalMilliseconds.ToString("F1"));
                throw;
            }
            AuditControl("gatt_write_end label=" + label + " status=" + status +
                " elapsed_ms=" + Stopwatch.GetElapsedTime(writeStarted).TotalMilliseconds.ToString("F1"));
            if (status == GattCommunicationStatus.Success)
            {
                if (attempt > 1)
                {
                    progress.Report("[PRO2_BLE] write " + label +
                                    " recovered attempt=" + attempt);
                }
                return status;
            }

            progress.Report("[PRO2_BLE] write " + label +
                            " attempt=" + attempt +
                            " status=" + status);
            await Task.Delay(120 * attempt, cancellationToken);
        }

        return status;
    }

    private async Task CloseCurrentAsync(string nextStatus)
    {
        bool connectedAtStop = HasConnectedBleOwner();
        AuditSessionEnd("receiver_release:" + nextStatus);
        lock (gate) activeBleDiagnosticCapture?.MarkInterrupted("receiver_stopped");
        try { compatibilityTrialCts?.Cancel(); } catch (ObjectDisposedException) { }
        IsRunning = false;
        transportConnected = false;
        rateAccepted = false;
        lock (gate)
        {
            firstCommittedFd2?.TrySetResult(false);
            firstCommittedFd2 = null;
            startupRateCapture = null;
            initialRateVerificationPending = false;
            liveRateProbeTicks = 0;
        }
        SetConnectionPhase(Pro2ConnectionPhase.Offline);
        inputSignal.Notify();
        // Release Windows' reconnect intent before waiting on any background worker.
        SetMaintainConnectionForLifecycle(false);
        await StopNfcReadAsync();
        await StopRuntimeBatteryRefreshAsync();
        await StopRumbleWriterAsync(allowFinalNeutral: connectedAtStop);
        watcher?.Stop();
        watcher = null;

        if (ackCharacteristic != null)
        {
            ackCharacteristic.ValueChanged -= OnAckValueChanged;
        }
        if (fd2Characteristic != null && fd2Handler != null)
            fd2Characteristic.ValueChanged -= fd2Handler;
        fd2Handler = null;

        ackCharacteristic = null;
        fd2Characteristic = null;
        legacyCharacteristic = null;
        commandCharacteristic = null;
        rumbleCharacteristic = null;
        nfcWriteCharacteristic=null;nfcSecondaryCharacteristic=null;
        Volatile.Write(ref pendingNfcAck,null);
        System.Threading.Volatile.Write(ref pendingCommandAck, null);
        connectedLabel = "";
        lock (gate)
        {
            connectedAddress = "";
        }
        if (device != null)
        {
            device.ConnectionStatusChanged -= OnBluetoothConnectionStatusChanged;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
                BleCompatibilityInspector.Current.Plan.CanReadConnectionParameters)
            {
                UnsubscribeWindows11ConnectionEvents(device);
            }
        }
        if (gattSession != null)
        {
            gattSession.SessionStatusChanged -= OnGattSessionStatusChanged;
            gattSession.MaxPduSizeChanged -= OnGattMaxPduSizeChanged;
            try { gattSession.MaintainConnection = false; }
            catch (Exception ex)
            {
                connectionProgress?.Report("[PRO2_BLE_LINK] release session warning: " + ex.Message);
            }
            gattSession.Dispose();
            gattSession = null;
        }
        connectionParametersRequest?.Dispose();
        connectionParametersRequest = null;
        customConnectionParameters = null;
        // Characteristics retain their services. Explicit disposal prevents an
        // earlier session from retaining its service/CCCD ownership on reconnect.
        foreach (var service in ownedGattServices)
        {
            try { service.Dispose(); }
            catch (Exception ex) { connectionProgress?.Report("[PRO2_BLE_LINK] service release warning: " + ex.Message); }
        }
        ownedGattServices.Clear();
        connectionProgress = null;
        device?.Dispose();
        device = null;
        ResetLiveState();
        Status = nextStatus;
        await Task.CompletedTask;
    }

    private void ResetLiveState()
    {
        ResetExperimentalSession();
        lock (gate)
        {
            firmwareInfo = null;
            rateStability.Reset();
            win11CompatibilityTrialAttempted = false;
            compatibilityOptimizationSummary = "";
            adaptiveOptimizationRunAttempted = false;
            adaptiveRetryGate.Reset();
            nfcNeedsReconnect=false;nfcStatus="未读取 · Pro2 NFC 只读";
            fastConnectionDiagnostics = null;
            fastConnectionEnvironment = null;
            fastConnectionPreference = null;
            fastConnectionOriginalPreference = null;
            fastConnectionPeerBaseline = null;
            initialRateVerificationPending = false;
            startupRateCapture = null;
            fastMinimumIntervalAdmitted = false;
            fastMinimumIntervalLowWindows = 0;
            ResetAdaptiveDiagnosticEvidenceNoLock();
            retainedConnectionPreference = null;
            liveParsedRateHz = 0;
            liveFd2RateHz = 0;
            lastLiveGapSummary = default;
            liveRateMeasuredTicks = 0;
            liveRateProbeTicks = 0;
            liveRateProbeRaw = liveRateProbeParsed = 0;
            liveNotifyGaps.Reset();
            latest = GamepadState.Neutral();
            batteryStatus = null;
            batteryStatusTicks = 0;
            batteryLevelSource = "connection";
            batteryLevelAtConnection = GamepadState.BatteryUnknown;
            runtimeBatteryCapture = null;
            runtimeBatteryRefreshStatus = "waiting";
            batteryLevelReadStatus = "not_attempted";
            chargeStatus = null;
            chargeStatusTicks = 0;
            latestAt = default;
            rawState = GamepadState.Neutral();
            filteredState = GamepadState.Neutral();
            rawStateAt = default;
            filteredStateAt = default;
            updates = 0;
            rawNotifyCount = 0;
            primaryInputNotifyCount = 0;
            fd2InputNotifyCount = 0;
            primaryInputParsedCount = 0;
            fd2InputParsedCount = 0;
            parseFailCount = 0;
            axisSpikeRejectCount = 0;
            firstRawNotifyTicks = 0;
            lastRawNotifyTicks = 0;
            lastRawNotifyGapTicks = 0;
            maxRawNotifyGapTicks = 0;
            firstPrimaryInputTicks = 0;
            lastPrimaryInputTicks = 0;
            lastPrimaryInputGapTicks = 0;
            maxPrimaryInputGapTicks = 0;
            firstFd2InputTicks = 0;
            lastFd2InputTicks = 0;
            lastFd2InputGapTicks = 0;
            maxFd2InputGapTicks = 0;
            firstParsedNotifyTicks = 0;
            lastParsedNotifyTicks = 0;
            lastParsedNotifyGapTicks = 0;
            maxParsedNotifyGapTicks = 0;
            inputGap45Count = 0;
            inputGap250Count = 0;
            inputGap750Count = 0;
            notifyHandlerCount = 0;
            notifyHandlerTotalTicks = 0;
            notifyHandlerMaxTicks = 0;
            notifyHandlerOver1MsCount = 0;
            notifyHandlerOver4MsCount = 0;
            notifyHandlerOver8MsCount = 0;
            lastNotifySummary = "";
            lastParseSource = "";
            lastNotifySummaryTicks = 0;
            primaryInputLastLength = 0;
            fd2InputLastLength = 0;
            primaryInputFirstPacketLogged = false;
            fd2FirstParseFailureLogged = false;
            latestPrimaryControls = GamepadState.Neutral();
            latestFd2Motion = GamepadState.Neutral();
            latestPrimaryControlsTicks = 0;
            latestFd2MotionTicks = 0;
            axisSpikeLogCount = 0;
            Interlocked.Exchange(ref asyncProgressDroppedCount, 0);
            lastViiperPushHz = 0;
            spikeRecorder.Clear();
            connectionPreferenceStatus = "not_requested";
            connectionIntervalUnits = 0;
            connectionLatency = 0;
            connectionLinkTimeout = 0;
            lastConnectionParametersSummary = "";
            gattSelectionMode = "not_scanned";
            gattDiscoverySummary = "";
            fd2ReportRateStatus = "not_requested";
            fd2ReportRateDescriptorHandle = 0;
            fd2ReportRateDescriptorUuid = "";
            fd2ReportRateValueBefore = "not_read";
            fd2ReportRateValueAfter = "not_read";
            activeBleDiagnosticCapture = null;
            linkRateClass = "unknown";
            lastPerformanceWarning = "";
            disconnectSignalCaptured = false;
            pendingDisconnectSignal = null;
            inputStability.Reset();
            sequentialInput.Reset();
        }
    }

    private void ResetPerformanceCounters()
    {
        lock (gate)
        {
            liveParsedRateHz = liveFd2RateHz = 0;
            rateStability.Reset();
            liveRateMeasuredTicks = liveRateProbeTicks = 0;
            liveRateProbeRaw = liveRateProbeParsed = 0;
            lastLiveGapSummary = default;
            liveNotifyGaps.Reset();
            updates = 0;
            rawNotifyCount = 0;
            primaryInputNotifyCount = 0;
            fd2InputNotifyCount = 0;
            primaryInputParsedCount = 0;
            fd2InputParsedCount = 0;
            parseFailCount = 0;
            axisSpikeRejectCount = 0;
            firstRawNotifyTicks = 0;
            lastRawNotifyTicks = 0;
            lastRawNotifyGapTicks = 0;
            maxRawNotifyGapTicks = 0;
            firstPrimaryInputTicks = 0;
            lastPrimaryInputTicks = 0;
            lastPrimaryInputGapTicks = 0;
            maxPrimaryInputGapTicks = 0;
            firstFd2InputTicks = 0;
            lastFd2InputTicks = 0;
            lastFd2InputGapTicks = 0;
            maxFd2InputGapTicks = 0;
            firstParsedNotifyTicks = 0;
            lastParsedNotifyTicks = 0;
            lastParsedNotifyGapTicks = 0;
            maxParsedNotifyGapTicks = 0;
            inputGap45Count = 0;
            inputGap250Count = 0;
            inputGap750Count = 0;
            notifyHandlerCount = 0;
            notifyHandlerTotalTicks = 0;
            notifyHandlerMaxTicks = 0;
            notifyHandlerOver1MsCount = 0;
            notifyHandlerOver4MsCount = 0;
            notifyHandlerOver8MsCount = 0;
            axisSpikeLogCount = 0;
            Interlocked.Exchange(ref asyncProgressDroppedCount, 0);
            spikeRecorder.Clear();
        }
    }

    private string BuildMetricsSummaryNoLock()
    {
        double connectionIntervalMs = connectionIntervalUnits * 1.25;
        double connectionEventHz = connectionIntervalUnits == 0
            ? 0
            : 800.0 / connectionIntervalUnits;
        int rawFilteredMaxDelta = MaxAxisDelta(rawState, filteredState);
        int filteredLatestMaxDelta = MaxAxisDelta(filteredState, latest);
        return "rate_scope=connection_average fd2_live_parsed_hz=" + CurrentParsedRateHz.ToString("F1") +
               " ble_raw_hz=" + SampleRate(rawNotifyCount, firstRawNotifyTicks, lastRawNotifyTicks).ToString("F1") +
               " ble_parsed_hz=" + SampleRate(updates, firstParsedNotifyTicks, lastParsedNotifyTicks).ToString("F1") +
               " primary_input_hz=" + SampleRate(primaryInputNotifyCount, firstPrimaryInputTicks, lastPrimaryInputTicks).ToString("F1") +
               " primary_input_len=" + primaryInputLastLength +
               " primary_input_max_gap_ms=" + TicksToMilliseconds(maxPrimaryInputGapTicks).ToString("F1") +
               " fd2_input_hz=" + SampleRate(fd2InputNotifyCount, firstFd2InputTicks, lastFd2InputTicks).ToString("F1") +
               " fd2_input_len=" + fd2InputLastLength +
               " fd2_input_max_gap_ms=" + TicksToMilliseconds(maxFd2InputGapTicks).ToString("F1") +
               " ble_last_gap_ms=" + TicksToMilliseconds(lastParsedNotifyGapTicks).ToString("F1") +
               " ble_max_gap_ms=" + TicksToMilliseconds(maxParsedNotifyGapTicks).ToString("F1") +
               " ble_conn_ms=" + connectionIntervalMs.ToString("F2") +
               " ble_conn_event_hz=" + connectionEventHz.ToString("F1") +
               " ble_latency=" + connectionLatency +
               " ble_timeout_ms=" + (connectionLinkTimeout * 10) +
               " ble_pref=" + connectionPreferenceStatus +
               " ble_rate_class=" + linkRateClass +
               " fd2_rate_request_hz=" + RequestedFd2ReportRateHz +
               " fd2_rate_status=" + fd2ReportRateStatus +
               " fd2_rate_descriptor=" +
               (fd2ReportRateDescriptorHandle == 0
                   ? "none"
                   : "0x" + fd2ReportRateDescriptorHandle.ToString("X4") +
                     "/" + fd2ReportRateDescriptorUuid) +
               " ble_runtime_reconfigure=disabled" +
               " gatt_mode=" + gattSelectionMode +
               " ble_gap45=" + inputGap45Count +
               " ble_gap250=" + inputGap250Count +
               " ble_gap750=" + inputGap750Count +
               " notify_handler_avg_us=" + NotifyHandlerAverageMicrosecondsNoLock().ToString("F1") +
               " notify_handler_max_us=" + TicksToMicroseconds(notifyHandlerMaxTicks).ToString("F1") +
               " notify_handler_over1ms=" + notifyHandlerOver1MsCount +
               " notify_handler_over4ms=" + notifyHandlerOver4MsCount +
               " notify_handler_over8ms=" + notifyHandlerOver8MsCount +
               " fd2_spike_capture=" + (spikeRecorder.CaptureEnabled ? "enabled" : "disabled") +
               " fd2_queue_depth=" + sequentialInput.Count +
               " fd2_queue_max=" + sequentialInput.MaximumDepth +
               " fd2_queue_in=" + sequentialInput.EnqueuedCount +
               " fd2_queue_out=" + sequentialInput.DequeuedCount +
               " fd2_queue_drop=" + sequentialInput.OverflowDropCount +
               " fd2_queue_realtime_superseded=" + sequentialInput.RealtimeSupersededCount +
               " axis_spike=" + axisSpikeRejectCount +
               inputStability.MetricsSummary +
               " stick_mode=" + StickProcessingModeLabel(stickProcessingMode) +
               " raw_integrity_mode=" + (inputStabilityOptions.RawIntegrityModeEnabled ? "shadow_on" : "shadow") +
               " raw_left_x=" + rawState.Lx +
               " raw_left_y=" + rawState.Ly +
               " raw_right_x=" + rawState.Rx +
               " raw_right_y=" + rawState.Ry +
               " filtered_left_x=" + filteredState.Lx +
               " filtered_left_y=" + filteredState.Ly +
               " filtered_right_x=" + filteredState.Rx +
               " filtered_right_y=" + filteredState.Ry +
               " latest_left_x=" + latest.Lx +
               " latest_left_y=" + latest.Ly +
               " latest_right_x=" + latest.Rx +
               " latest_right_y=" + latest.Ry +
               " raw_to_filtered_difference=" + rawFilteredMaxDelta +
               " filtered_to_latest_difference=" + filteredLatestMaxDelta +
               " axis_spike_logs=" + axisSpikeLogCount +
               " axis_spike_dump_written=" + spikeRecorder.WrittenDumpCount +
               " axis_spike_dump_dropped=" + spikeRecorder.DroppedDumpCount +
               " async_progress_dropped=" + Interlocked.Read(ref asyncProgressDroppedCount) +
               " viiper_push_hz_seen=" + lastViiperPushHz.ToString("F1") +
               " rumble_q=" + rumbleQueuedCount +
               " rumble_w=" + rumbleWrittenCount +
               " rumble_merge=" + rumbleCoalescedCount +
               " rumble_fail=" + rumbleFailureCount +
               " rumble_native_q=" + rumbleNativeQueuedCount +
               " rumble_native_w=" + rumbleNativeWrittenCount +
               " rumble_native_scaled=" + rumbleNativeScaledCount +
               " rumble_native_mismatch=" + rumbleNativeMismatchCount +
               " " + rumbleQueue.Telemetry +
               " " + RumbleProfile.Telemetry +
               " parse_fail=" + parseFailCount;
    }

    private static string StickProcessingModeLabel(StickProcessingMode mode)
    {
        return mode switch
        {
            StickProcessingMode.RawDirect => "raw_direct",
            StickProcessingMode.StabilityGuard => "stability_guard",
            _ => mode.ToString().ToLowerInvariant()
        };
    }

    private static void CopyControls(GamepadState source, GamepadState destination)
    {
        destination.Buttons = source.Buttons;
        destination.Lx = source.Lx;
        destination.Ly = source.Ly;
        destination.Rx = source.Rx;
        destination.Ry = source.Ry;
        destination.L2 = source.L2;
        destination.R2 = source.R2;
    }

    private static void CopyMotion(GamepadState source, GamepadState destination)
    {
        destination.AccelValid = source.AccelValid;
        destination.GyroValid = source.GyroValid;
        destination.AccelX = source.AccelX;
        destination.AccelY = source.AccelY;
        destination.AccelZ = source.AccelZ;
        destination.GyroX = source.GyroX;
        destination.GyroY = source.GyroY;
        destination.GyroZ = source.GyroZ;
        destination.SwitchRawImuSamples = source.SwitchRawImuSamples;
        destination.SwitchRawImuOffset = source.SwitchRawImuOffset;
        destination.SwitchRawImuBytesHex = source.SwitchRawImuBytesHex;
        destination.MotionTimestampUs = source.MotionTimestampUs;
    }

    private static int MaxAxisDelta(GamepadState a, GamepadState b)
    {
        return Math.Max(
            Math.Max(Math.Abs(a.Lx - b.Lx), Math.Abs(a.Ly - b.Ly)),
            Math.Max(Math.Abs(a.Rx - b.Rx), Math.Abs(a.Ry - b.Ry)));
    }

    private BlePerformanceSnapshot GetPerformanceSnapshot()
    {
        lock (gate)
        {
            bool usePrimary = primaryInputNotifyCount >= MinimumUsableNotifications;
            uint rawCount = usePrimary ? primaryInputNotifyCount : fd2InputNotifyCount;
            uint parsedCount = usePrimary ? primaryInputParsedCount : fd2InputParsedCount;
            double notifyRate = usePrimary
                ? SampleRate(primaryInputNotifyCount, firstPrimaryInputTicks, lastPrimaryInputTicks)
                : SampleRate(fd2InputNotifyCount, firstFd2InputTicks, lastFd2InputTicks);
            double parsedRate = rawCount == 0
                ? 0
                : notifyRate * parsedCount / rawCount;
            return new BlePerformanceSnapshot(
                connectionIntervalUnits,
                notifyRate,
                parsedRate,
                rawCount,
                parsedCount);
        }
    }

    private static bool MeetsTargetPerformance(BlePerformanceSnapshot snapshot)
    {
        double minimumRateHz = PureSoftware133Mode.IsEnabled
            ? PureSoftware133Mode.MinimumAcceptedHz
            : MinimumTargetNotifyRateHz;
        // A connection event may carry multiple reports. Measured FD2/Parsed,
        // not an assumed one-report-per-event limit, determine acceptance.
        return snapshot.RawNotifications >= 20 &&
               snapshot.NotifyRateHz >= minimumRateHz &&
               snapshot.ParsedRateHz >= minimumRateHz;
    }

    private static void ReportWindows11FallbackComparison(
        BlePerformanceSnapshot before, BlePerformanceSnapshot after, IProgress<string> progress)
    {
        progress.Report("[WIN11_BLE_COMPARE] before={" + FormatPerformanceSnapshot(before) +
            "} after={" + FormatPerformanceSnapshot(after) + "} target_accepted=" +
            MeetsTargetPerformance(after) + "; no synthetic reports counted.");
    }

    private static bool HasUsableLivePerformance(BlePerformanceSnapshot snapshot)
    {
        return ShouldKeepLiveInput(
            snapshot.NotifyRateHz,
            snapshot.ParsedRateHz,
            snapshot.RawNotifications,
            snapshot.ParsedNotifications);
    }

    public static bool ShouldKeepLiveInput(
        double rawNotifyRateHz,
        double parsedNotifyRateHz,
        uint rawNotifications,
        uint parsedNotifications)
    {
        return rawNotifications >= MinimumUsableNotifications &&
               parsedNotifications >= MinimumUsableNotifications &&
               rawNotifyRateHz >= MinimumUsableNotifyRateHz &&
               parsedNotifyRateHz >= MinimumUsableNotifyRateHz &&
               parsedNotifications >= rawNotifications * 0.9;
    }

    private void SetLinkRateClass(BlePerformanceSnapshot snapshot, bool degraded)
    {
        rateAccepted = !degraded && snapshot.NotifyRateHz >= Pro2GameplayRatePolicy.HighRateAcceptanceHz &&
            snapshot.ParsedRateHz >= Pro2GameplayRatePolicy.HighRateAcceptanceHz;
        string rateClass;
        if (snapshot.NotifyRateHz >= Pro2GameplayRatePolicy.HighRateAcceptanceHz && snapshot.ParsedRateHz >= Pro2GameplayRatePolicy.HighRateAcceptanceHz)
        {
            rateClass = "133hz";
        }
        else if (degraded)
        {
            rateClass = snapshot.ParsedRateHz < 15.0
                ? "10hz_link_degraded"
                : snapshot.ParsedRateHz < 25.0
                    ? "20hz_link_degraded"
                    : snapshot.ConnectionIntervalUnits <= MinimumAcceptedConnectionIntervalUnits
                ? "66.7hz_link_degraded"
                : "live_degraded";
        }
        else
        {
            rateClass = "66.7hz";
        }

        lock (gate)
        {
            linkRateClass = rateClass;
            if (connectionPreferenceStatus == "observing_native")
            {
                connectionPreferenceStatus = "native";
            }
        }
    }

    private static string FormatPerformanceSnapshot(BlePerformanceSnapshot snapshot)
    {
        double intervalMs = snapshot.ConnectionIntervalUnits * 1.25;
        double eventHz = snapshot.ConnectionIntervalUnits == 0
            ? 0
            : 800.0 / snapshot.ConnectionIntervalUnits;
        return "interval_ms=" + intervalMs.ToString("F2") +
               " event_hz=" + eventHz.ToString("F1") +
               " raw_hz=" + snapshot.NotifyRateHz.ToString("F1") +
               " parsed_hz=" + snapshot.ParsedRateHz.ToString("F1") +
               " raw_count=" + snapshot.RawNotifications +
               " parsed_count=" + snapshot.ParsedNotifications;
    }

    [SupportedOSPlatform("windows10.0.22000.0")]
    private void UnsubscribeWindows11ConnectionEvents(BluetoothLEDevice source)
    {
        source.ConnectionParametersChanged -= OnConnectionParametersChanged;
    }

    private static string FormatPreferredConnectionParameters(
        BluetoothLEPreferredConnectionParameters parameters)
    {
        double minMs = parameters.MinConnectionInterval * 1.25;
        double maxMs = parameters.MaxConnectionInterval * 1.25;
        return "interval_units=" + parameters.MinConnectionInterval + ".." +
               parameters.MaxConnectionInterval +
               " interval_ms=" + minMs.ToString("F2") + ".." + maxMs.ToString("F2") +
               " event_hz=" + (800.0 / parameters.MaxConnectionInterval).ToString("F1") + ".." +
               (800.0 / parameters.MinConnectionInterval).ToString("F1") +
               " latency=" + parameters.ConnectionLatency +
               " link_timeout_ms=" + (parameters.LinkTimeout * 10);
    }

    private static string FormatConnectionParameters(BluetoothLEConnectionParameters parameters)
    {
        double intervalMs = parameters.ConnectionInterval * 1.25;
        double eventHz = parameters.ConnectionInterval == 0
            ? 0
            : 800.0 / parameters.ConnectionInterval;
        return "interval_units=" + parameters.ConnectionInterval +
               " interval_ms=" + intervalMs.ToString("F2") +
               " event_hz=" + eventHz.ToString("F1") +
               " latency=" + parameters.ConnectionLatency +
               " link_timeout_ms=" + (parameters.LinkTimeout * 10);
    }

    private static void NoteSample(
        long nowTicks,
        ref long firstTicks,
        ref long lastTicks,
        ref long lastGapTicks,
        ref long maxGapTicks)
    {
        if (firstTicks == 0)
        {
            firstTicks = nowTicks;
        }

        if (lastTicks != 0)
        {
            lastGapTicks = Math.Max(0, nowTicks - lastTicks);
            maxGapTicks = Math.Max(maxGapTicks, lastGapTicks);
        }

        lastTicks = nowTicks;
    }

    private static double SampleRate(uint count, long firstTicks, long lastTicks)
    {
        if (count < 2 || firstTicks == 0 || lastTicks <= firstTicks)
        {
            return 0;
        }

        return (count - 1) * (double)Stopwatch.Frequency / (lastTicks - firstTicks);
    }

    private static double TicksToMilliseconds(long ticks)
    {
        return ticks <= 0 ? 0 : ticks * 1000.0 / Stopwatch.Frequency;
    }

    private static double TicksToMicroseconds(long ticks)
    {
        return ticks <= 0 ? 0 : ticks * 1_000_000.0 / Stopwatch.Frequency;
    }

    private double NotifyHandlerAverageMicrosecondsNoLock()
    {
        return notifyHandlerCount == 0
            ? 0
            : TicksToMicroseconds(notifyHandlerTotalTicks) / notifyHandlerCount;
    }

    private void RecordNotifyHandlerDuration(long startedAtTicks)
    {
        long elapsedTicks = Math.Max(0, Stopwatch.GetTimestamp() - startedAtTicks);
        double elapsedMs = TicksToMilliseconds(elapsedTicks);
        lock (gate)
        {
            notifyHandlerCount++;
            notifyHandlerTotalTicks += elapsedTicks;
            notifyHandlerMaxTicks = Math.Max(notifyHandlerMaxTicks, elapsedTicks);
            if (elapsedMs >= 1)
            {
                notifyHandlerOver1MsCount++;
            }
            if (elapsedMs >= 4)
            {
                notifyHandlerOver4MsCount++;
            }
            if (elapsedMs >= 8)
            {
                notifyHandlerOver8MsCount++;
            }
        }
    }

    private static IBuffer ToBuffer(byte[] data)
    {
        DataWriter writer = new();
        writer.WriteBytes(data);
        return writer.DetachBuffer();
    }

    private static byte[] ReadBuffer(IBuffer buffer)
    {
        byte[] data = new byte[buffer.Length];
        DataReader reader = DataReader.FromBuffer(buffer);
        reader.ReadBytes(data);
        return data;
    }

    private static string DescribeCharacteristic(GattCharacteristic? characteristic)
    {
        return characteristic == null
            ? "missing"
            : "ok/0x" + characteristic.AttributeHandle.ToString("X4") +
              "/" + ShortGuid(characteristic.Uuid) +
              "/" + characteristic.CharacteristicProperties;
    }

    private static string ShortGuid(Guid guid)
    {
        string text = guid.ToString("N");
        return text.Length <= 8 ? text : text[..8];
    }

    private static string ShortHex(byte[] data, int maxBytes)
    {
        if (data.Length == 0)
        {
            return "<empty>";
        }

        int count = Math.Min(data.Length, maxBytes);
        string hex = Convert.ToHexString(data.AsSpan(0, count));
        return data.Length > count ? hex + "..." : hex;
    }

    private Pro2AxisSpikeTelemetry BuildSpikeTelemetry(
        Pro2AxisFilterEvent axisEvent,
        DateTimeOffset timestamp,
        string reportType,
        byte[] rawReport,
        double sourceAgeMs,
        double bleGapMs,
        ulong parseSeq,
        ulong stateSeq,
        double bleHz,
        double viiperPushHz)
    {
        return new Pro2AxisSpikeTelemetry(
            timestamp,
            reportType,
            rawReport.Length,
            axisEvent.AxisName,
            axisEvent.OldValue,
            axisEvent.NewValue,
            axisEvent.OutputValue,
            axisEvent.Delta,
            axisEvent.OldLeftX,
            axisEvent.OldLeftY,
            axisEvent.OldRightX,
            axisEvent.OldRightY,
            axisEvent.NewLeftX,
            axisEvent.NewLeftY,
            axisEvent.NewRightX,
            axisEvent.NewRightY,
            axisEvent.StickVectorDelta,
            sourceAgeMs,
            bleGapMs,
            axisEvent.ConsecutiveSuspectFrames,
            axisEvent.Decision.ToString().ToLowerInvariant(),
            axisEvent.Reason,
            Convert.ToHexString(rawReport),
            parseSeq,
            stateSeq,
            bleHz,
            viiperPushHz,
            axisEvent.CandidateAgeMs,
            axisEvent.FrameDeltaMs,
            axisEvent.DirectionStable,
            axisEvent.Continuous,
            axisEvent.MotionClass,
            axisEvent.ActiveMotion,
            axisEvent.FastReversal,
            axisEvent.CenterCrossing,
            axisEvent.InputSwallowed,
            axisEvent.RawToFilteredDelta);
    }

    private void ReportAxisSpikeTelemetry(
        Pro2AxisSpikeTelemetry telemetry,
        ulong frameIndex)
    {
        axisSpikeLogCount++;
        bool queuedDump = spikeRecorder.TryQueueDump(
            telemetry,
            frameIndex,
            out string dumpPath);
        QueueProgressReport(
            "[PRO2_AXIS_SPIKE] timestamp=" + telemetry.Timestamp.ToString("O") +
            " report_type=" + telemetry.ReportType +
            " report_len=" + telemetry.ReportLen +
            " axis_name=" + telemetry.AxisName +
            " old_value=" + telemetry.OldValue +
            " new_value=" + telemetry.NewValue +
            " output_value=" + telemetry.OutputValue +
            " delta=" + telemetry.Delta +
            " old_left_x=" + telemetry.OldLeftX +
            " old_left_y=" + telemetry.OldLeftY +
            " old_right_x=" + telemetry.OldRightX +
            " old_right_y=" + telemetry.OldRightY +
            " new_left_x=" + telemetry.NewLeftX +
            " new_left_y=" + telemetry.NewLeftY +
            " new_right_x=" + telemetry.NewRightX +
            " new_right_y=" + telemetry.NewRightY +
            " stick_vector_delta=" + telemetry.StickVectorDelta.ToString("F1") +
            " source_age_ms=" + telemetry.SourceAgeMs.ToString("F1") +
            " ble_gap_ms=" + telemetry.BleGapMs.ToString("F1") +
            " consecutive_suspect_frames=" + telemetry.ConsecutiveSuspectFrames +
            " accepted_or_rejected=" + telemetry.AcceptedOrRejected +
            " reason=" + telemetry.Reason +
            " candidate_age_ms=" + telemetry.CandidateAgeMs.ToString("F1") +
            " frame_delta_ms=" + telemetry.FrameDeltaMs.ToString("F1") +
            " direction_stable=" + telemetry.DirectionStable +
            " continuous=" + telemetry.Continuous +
            " motion_class=" + telemetry.MotionClass +
            " active_motion=" + telemetry.ActiveMotion +
            " fast_reversal=" + telemetry.FastReversal +
            " center_crossing=" + telemetry.CenterCrossing +
            " input_swallowed=" + telemetry.InputSwallowed +
            " raw_to_filtered_delta=" + telemetry.RawToFilteredDelta +
            " parse_seq=" + telemetry.ParseSeq +
            " state_seq=" + telemetry.StateSeq +
            " ble_hz=" + telemetry.BleHz.ToString("F1") +
            " viiper_push_hz=" + telemetry.ViiperPushHz.ToString("F1") +
            " dump=" + (queuedDump ? dumpPath : "not_queued") +
            " raw_fd2_hex=" + telemetry.RawFd2Hex);
    }

    private void QueueProgressReport(string message)
    {
        IProgress<string>? progress = connectionProgress;
        if (progress == null)
        {
            return;
        }

        bool queued = ThreadPool.QueueUserWorkItem(
            static state =>
            {
                var tuple = ((IProgress<string> Progress, string Message))state!;
                tuple.Progress.Report(tuple.Message);
            },
            (progress, message));
        if (!queued)
        {
            Interlocked.Increment(ref asyncProgressDroppedCount);
        }
    }

    private static string DescribeCandidate(BleCandidate candidate)
    {
        return FormatAddress(candidate.Address) +
               "/" + candidate.AddressType +
               " rssi=" + candidate.Rssi +
               " name=\"" + (string.IsNullOrWhiteSpace(candidate.Name) ? "<none>" : candidate.Name) + "\"" +
               " nintendo_mfg=" + candidate.NintendoManufacturer +
               " score=" + candidate.Score;
    }

    private static string FormatAddress(ulong address)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, address);
        return Convert.ToHexString(bytes[2..]).Insert(10, ":").Insert(8, ":").Insert(6, ":").Insert(4, ":").Insert(2, ":");
    }

    private sealed record BleCandidate(
        ulong Address,
        BluetoothAddressType AddressType,
        string Name,
        short Rssi,
        bool NintendoManufacturer,
        int Score)
    {
        public bool IsKnownAddressProbe { get; init; }
        public bool IsManualSelection { get; init; }
        public bool IsWakeAdvertisement { get; init; }
    }

    private sealed record GattServiceProbe(
        Guid ServiceUuid,
        IReadOnlyList<GattCharacteristic> WriteCandidates,
        IReadOnlyList<GattCharacteristic> NotifyCandidates,
        bool HasInputCharacteristic,
        bool HasExactKnownCharacteristic);

    private sealed record BlePerformanceSnapshot(
        ushort ConnectionIntervalUnits,
        double NotifyRateHz,
        double ParsedRateHz,
        uint RawNotifications,
        uint ParsedNotifications);

    private readonly struct NotifyHandlerScope : IDisposable
    {
        private readonly Pro2BleInputSource owner;
        private readonly long startedAtTicks;

        public NotifyHandlerScope(Pro2BleInputSource owner, long startedAtTicks)
        {
            this.owner = owner;
            this.startedAtTicks = startedAtTicks;
        }

        public void Dispose()
        {
            owner.RecordNotifyHandlerDuration(startedAtTicks);
        }
    }
}

