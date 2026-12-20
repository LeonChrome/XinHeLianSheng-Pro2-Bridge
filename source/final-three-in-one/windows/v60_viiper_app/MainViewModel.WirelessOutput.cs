using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Input;
using Pro2WirelessExperiment;

namespace Y700Switch2V60Viiper;

public sealed partial class MainViewModel
{
    private bool bluetoothOutput;
    private bool returnToNativePro2;
    private ExperimentSession? wirelessOutput;
    private WirelessRelayRadio? selectedWirelessRadio;
    private string? lastWirelessRadio;
    private string wirelessNfcStatus="";
    private string wirelessLastLog="";
    private int wirelessRearCancelRequested;
    private ICommand? outputDestinationCommand,refreshRadiosCommand,readWirelessNfcCommand,removeWirelessTagCommand;
    private ICommand? confirmSwitchPairingCommand;
    public bool IsBluetoothOutput=>bluetoothOutput;
    public bool IsLocalOutput=>!bluetoothOutput;
    public bool CanUseNativePro2Output=>!bluetoothOutput;
    public bool CanUseLocalTools=>!Busy&&!bluetoothOutput;
    public bool HasWirelessOutput=>wirelessOutput!=null;
    public ObservableCollection<WirelessRelayRadio> WirelessRadios {get;}=new();
    public IReadOnlyList<double> WirelessRates {get;}=new[]{133.0,250.0,1000.0/15};
    private double selectedWirelessRate = 133;
    public double SelectedWirelessRate
    {
        get => selectedWirelessRate;
        set { if (WirelessRates.Contains(value) && value != selectedWirelessRate) { selectedWirelessRate = value; OnPropertyChanged(); NotifyRoute(); } }
    }
    public WirelessRelayRadio? SelectedWirelessRadio
    {
        get=>selectedWirelessRadio;
        set{selectedWirelessRadio=value;if(value!=null)lastWirelessRadio=value.InstanceId;OnPropertyChanged();OnPropertyChanged(nameof(UnifiedConnectionHint));OnPropertyChanged(nameof(WirelessOutputHint));OnPropertyChanged(nameof(WirelessRadioSummary));OnPropertyChanged(nameof(WirelessRadioDetails));OnPropertyChanged(nameof(CanSelectUpstreamSwitch));NotifyRoute();}
    }
    private string relayNotice = "";
    private readonly Dictionary<string,string> pendingRadioRestores = new(StringComparer.OrdinalIgnoreCase);
    private string relayRecovery => selectedWirelessRadio is { } tx && pendingRadioRestores.TryGetValue(tx.InstanceId, out var path)
        ? "尚未确认原驱动恢复。请核对设备管理器与本次备份的 driver.log，必要时运行 " + Path.Combine(path,"Restore-Bluetooth.cmd") + "，再刷新。"
        : "";
    private string relayScanFailure = "";
    public string WirelessRadioSummary
    {
        get
        {
            if(relayScanFailure.Length>0)return relayScanFailure;
            if(selectedWirelessRadio is not {} radio)return WirelessRadios.Count==0
                ?"未检测到蓝牙适配器。请检查设备连接后刷新。"
                :lastWirelessRadio!=null?"上次选择的适配器已离线，请重新选择。":"请选择一只蓝牙发射器。";
            if(activeRelay==CurrentRelayChoice && wirelessOutput is {RadioStarted:true,RadioFinished:false} engine)
                return radio.ChipLabel+" · "+(engine.RadioRestorePending?"已临时切换驱动，停止后尝试恢复。":"使用现有 WinUSB 驱动。");
            var mode=IsPro1Selected?WirelessPadMode.Pro1:WirelessPadMode.Xbox;
            var readiness = WirelessRelayPreflight.Check(pro2Slots[0].SelectedInputKind,mode,UpstreamSelected,radio,WirelessRadios);
            string hint=readiness.Code=="no_receiver"||readiness.Code=="ready"
                ? UpstreamSelected?radio.SwitchHint:radio.SelectionHint
                : readiness.Advice;
            return radio.ChipLabel+" · "+radio.Service+" · "+radio.StateLabel+"。"+hint;
        }
    }
    public string WirelessRadioDetails=>selectedWirelessRadio is {} radio?radio.Name+"\n"+radio.InstanceId+"\n驱动："+radio.DriverProvider+" "+radio.DriverVersion+" "+radio.DriverDate+"\n设备状态："+radio.DeviceStatus:"仅列出当前连接的适配器；刷新和选择不会修改驱动。";
    public string WirelessOutputHint=>"外发："+(pro2Slots[0].SelectedMode==ViiperVirtualMode.Pro2?"请选择 Pro1、Xbox 或 PS5":WirelessPadModes.Label(WirelessPadModes.FromVirtual(pro2Slots[0].SelectedMode)))+"。"+
        (pro2Slots[0].IsBleInputSelected||pro2Slots[0].IsPro1WirelessSelected?"无线输入需要另一只由 Windows 管理的蓝牙适配器。":"USB 输入只需一只蓝牙发射器。")+
        "切换驱动会中断所选适配器上的蓝牙连接。已就绪的发射器沿用现有驱动。"+
        (CompactPs5Selected?"PS5 仅支持普通震动，不支持触觉音频、自适应扳机或主机认证。":"");
    private bool useUpstreamSwitch=true;
    public bool CanSelectUpstreamSwitch=>WirelessRelayRuntime.HasUpstreamRealtek&&IsPro1Selected&&
        pro2Slots[0].SelectedInputKind is ControllerInputKind.Pro1Usb or ControllerInputKind.Pro2Usb;
    private bool UpstreamSelected=>CanSelectUpstreamSwitch&&useUpstreamSwitch;
    public bool UseUpstreamSwitch
    {
        get=>useUpstreamSwitch;
        set{useUpstreamSwitch=value;OnPropertyChanged();NotifyRoute();OnPropertyChanged(nameof(WirelessRadioSummary));OnPropertyChanged(nameof(WirelessOutputHint));}
    }
    private bool useSwitchPairingCompatibility;
    public bool UseSwitchPairingCompatibility
    {
        get => useSwitchPairingCompatibility;
        set { useSwitchPairingCompatibility = value; OnPropertyChanged(); NotifyRoute(); }
    }
    public bool SwitchPairingConfirmationPending=>bluetoothOutput&&
        wirelessOutput is { RadioFinished:false, PairingConfirmationPending:true };
    public bool ShowUnifiedConnect=>!SwitchPairingConfirmationPending;
    public bool CanConfirmSwitchPairing=>!Busy&&SwitchPairingConfirmationPending;
    private bool WaitingForSwitchPairing=>bluetoothOutput&&wirelessOutput is
        { DeferSwitchPairing:true, RadioStarted:true, RadioFinished:false, ReceiverConnected:false, ReceiverRecovering:false };

    public string UnifiedConnectionTitle=>SwitchPairingConfirmationPending?"已收到 Switch 配对请求":
        bluetoothOutput?wirelessOutput?.State??"选择手柄与蓝牙发射器":BleConnectionTitle;
    public string UnifiedConnectionHint=>bluetoothOutput&&relayRecovery.Length>0?relayRecovery:
        bluetoothOutput&&relayNotice.Length>0?relayNotice:
        SwitchPairingConfirmationPending
        ?"请在 18 秒内用 Switch 触屏或另一只已连接的手柄退出“更改握法／顺序”，然后点击下方确认按钮。"
        :WaitingForSwitchPairing?"在 Switch 的“手柄 → 更改握法／顺序”中发起配对，出现确认按钮时按提示操作。"
        :bluetoothOutput?(IsPro1Selected?"在 Switch 的“更改握法／顺序”页面完成配对。":"请选择输入、外发身份和发射器。")+
            (pro2Slots[0].IsBleInputSelected||pro2Slots[0].IsPro1WirelessSelected?"无线输入需要两只蓝牙适配器。":"USB 输入只需一只蓝牙适配器。"):BleConnectionHint;
    public string UnifiedStateText=>SwitchPairingConfirmationPending?"等待确认配对":
        bluetoothOutput?wirelessOutput?.RadioFinished==true?"转发已停止":wirelessOutput?.ReceiverRecovering==true?"正在恢复蓝牙连接":wirelessOutput?.AwaitingPro1Initialization==true?"蓝牙已连接 · 简单输入":wirelessOutput?.ReceiverConnected==true?"蓝牙外发中":wirelessOutput?.RadioStarted==true?"等待接收端配对":"蓝牙外发待连接":CompactStateText;
    public string UnifiedFooterText=>bluetoothOutput?"蓝牙转发 · 仅接管选中的适配器":"纯软件 · 无需外置接收器";
    public string Ps5ModeHint=>bluetoothOutput?"蓝牙 · 体感 · 普通震动":"触觉转换 · 陀螺仪";
    public string WirelessFirmware=>wirelessOutput?.Firmware??"未读取";
    public string WirelessHeadset=>wirelessOutput?.LatestState is {HeadsetPresenceKnown:true} state?state.HeadsetPresent?"已插入":"未插入":"未知";
    public string UnifiedConnectText=>bluetoothOutput?(wirelessOutput==null?"连接并转发":"应用选择 / 重新转发"):CompactConnectText;
    public bool UnifiedCanConnect=>bluetoothOutput?!Busy:CompactCanConnect;
    public bool UnifiedCanStop=>!Busy&&(wirelessOutput!=null||CompactCanStop);
    public string WirelessInputSummary => wirelessOutput is { } engine
        ? $"输入 {compactInputRate} Hz · 反馈已入队 {engine.AcceptedFeedback:N0} 次 · 拒绝 {engine.RejectedFeedback:N0} 次"
        : "";
    public string WirelessNfcStatus=>wirelessOutput switch
    {
        {UseUpstreamSwitch:true,RadioFinished:true}=>"转发已结束。",
        {UseUpstreamSwitch:true} engine=>engine.UpstreamNfcStatus,
        _=>wirelessNfcStatus
    };
    public bool CanReadWirelessNfc=>!Busy&&wirelessOutput is {RadioFinished:false,CanReadNfc:true};
    public bool CanUseWirelessNfc=>!Busy&&wirelessOutput is {OutputMode:WirelessPadMode.Pro1,RadioStarted:true,RadioFinished:false};
    public ICommand SelectOutputDestinationCommand=>outputDestinationCommand??=new RelayCommand(parameter=>RunExclusiveAsync("切换输出位置",async token=>
    {
        bool next=parameter?.ToString()=="bluetooth";if(next==bluetoothOutput)return;
        if(pro2Slots.Any(controller=>!controller.CanChangeConnection))throw new IOException("请先完成或取消 NFC 读取。");
        if (!previewOnly && (next || HasWirelessOutput)) await StopAsync();
        bluetoothOutput=next;
        if (next)
        {
            returnToNativePro2 = pro2Slots[0].SelectedMode == ViiperVirtualMode.Pro2;
            if (returnToNativePro2) SelectMode(ViiperVirtualMode.Pro1);
        }
        else
        {
            if (returnToNativePro2 && pro2Slots[0].SelectedMode == ViiperVirtualMode.Pro1) SelectMode(ViiperVirtualMode.Pro2);
            returnToNativePro2 = false;
        }
        RefreshBleCompatibilityPresentation();
        RefreshConnectionDiagnosis();
        RefreshLowRateDiagnosis();
        ResetCompactTelemetrySample();
        if(next)await RefreshWirelessRadiosAsync();
        RefreshCompactTelemetry();
        Status=next?"选择发射适配器和身份后，点击连接并转发。":"已切回本机游玩。";
        RefreshWirelessPresentation();
    },allowWirelessOperation:true));
    public ICommand RefreshWirelessRadiosCommand=>refreshRadiosCommand??=new RelayCommand(_=>RefreshWirelessRadiosAsync());
    public ICommand ConfirmSwitchPairingCommand=>confirmSwitchPairingCommand??=new RelayCommand(_=>
        RunExclusiveAsync("确认 Switch 配对",async token=>
        {
            if(wirelessOutput is not { PairingConfirmationPending:true } engine)
                throw new IOException("本次请求已经结束，请在 Switch 重新进入配对页。");
            await engine.ConfirmPairingAsync(token);
            Status="已发送确认，等待 Switch 完成连接。";
        },allowWirelessOperation:true));
    public ICommand ReadWirelessNfcCommand=>readWirelessNfcCommand??=new RelayCommand(_=>RunExclusiveAsync("读取转发手柄 NFC",async token=>
    {
        if(wirelessOutput==null)throw new IOException("先连接实体手柄。");
        await wirelessOutput.CaptureNfcAsync(token);
        wirelessNfcStatus=wirelessOutput.OutputMode==WirelessPadMode.Pro1?"实体卡已读取，等待接收端扫描。":"已读取 540 字节只读快照。";
        OnPropertyChanged(nameof(WirelessNfcStatus));
    },allowWirelessOperation:true));
    public ICommand RemoveWirelessTagCommand=>removeWirelessTagCommand??=new RelayCommand(_=>RunExclusiveAsync("移除转发标签",async token=>
    {
        if(wirelessOutput==null)return;
        await wirelessOutput.RemoveTagAsync(token);
        wirelessNfcStatus="已移除标签。";OnPropertyChanged(nameof(WirelessNfcStatus));
    },allowWirelessOperation:true));
    private int radioScan;
    public async Task RefreshWirelessRadiosAsync()
    {
        if(previewOnly)return;
        int scan = Interlocked.Increment(ref radioScan);
        try
        {
            var found = await WirelessRelayPreflight.SnapshotAsync(HomeWireless,AppendLog,lifetimeCts.Token);
            if (!shuttingDown && IsBluetoothOutput && scan == Volatile.Read(ref radioScan))
                ApplyWirelessRadioSnapshot(found);
        }
        catch (Exception e)
        {
            if (scan != Volatile.Read(ref radioScan) || shuttingDown || !IsBluetoothOutput) return;
            relayScanFailure = Status = "无法刷新蓝牙适配器，列表可能已过期。"+FirstLine(e.Message);
            OnPropertyChanged(nameof(WirelessRadioSummary));
            AppendLog("[RADIO_DISCOVERY] " + e);
        }
    }
    private void ApplyWirelessRadioSnapshot(IReadOnlyList<WirelessRelayRadio> found)
    {
        relayScanFailure="";
        foreach(var tx in found)
        {
            if (!tx.Healthy || !pendingRadioRestores.TryGetValue(tx.InstanceId,out var folder)) continue;
            if (!WirelessRelayPreflight.RestoreConfirmed(tx,folder)) continue;
            pendingRadioRestores.Remove(tx.InstanceId);
            if (string.Equals(tx.InstanceId,lastWirelessRadio,StringComparison.OrdinalIgnoreCase)) relayNotice="已核对原驱动，可重新连接。";
            AppendLog("[RELAY_RESTORE_VERIFIED] instance="+tx.InstanceId);
        }
        var chosen=WirelessRelayRadioSelection.Resolve(found,lastWirelessRadio);
        WirelessRadios.Clear();foreach(var radio in found)WirelessRadios.Add(radio);
        SelectedWirelessRadio=chosen;
    }

    private void RelayNotice(string message)
    {
        relayNotice=message;
        Status=message;
        OnPropertyChanged(nameof(UnifiedConnectionHint));
    }

    private async Task StartWirelessOutputCoreAsync(CancellationToken token)
    {
        if(previewOnly){Status="界面预览不连接设备。";return;}
        try
        {
            RelayNotice("正在检查手柄、发射器与本机通信…");
            await StartCheckedRelayAsync(token);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {
            RelayNotice("已取消转发操作。请确认当前适配器状态后重试。");
            throw;
        }
        catch(Exception ex)
        {
            RelayNotice("本次转发未启动。"+FirstLine(ex.Message));
            AppendLog("[RELAY_START_ERROR] "+ex);
        }
    }

    private async Task StartCheckedRelayAsync(CancellationToken token)
    {
        if(!WirelessRelayRuntime.IsAvailable)throw new IOException("此构建没有无线转发组件。请使用包含蓝牙转发的完整版本。");
        var choice=SelectedWirelessRadio??throw new IOException("请选择蓝牙发射适配器。若列表为空，请插入后刷新。");
        var requested=CurrentRelayChoice;
        var slot=pro2Slots[0];
        var kind=requested.Input.Kind;
        var mode=WirelessPadModes.FromVirtual(requested.Mode);
        bool upstreamSwitch=requested.Switch;
        bool wirelessInput=kind is ControllerInputKind.Pro2Ble or ControllerInputKind.Pro1Bluetooth;
        var targetBle=kind==ControllerInputKind.Pro2Ble ? DiscoveredBleTarget(slot) : null;
        if(pro2Slots.Any(controller=>!controller.CanChangeConnection))throw new IOException("请先完成或取消 NFC 读取。");
        NintendoHidDevice? hid=null;
        if (kind!=ControllerInputKind.Pro2Ble)
        {
            if (slot.SelectedPhysicalDevice==null) throw new IOException("请选择要连接的实体手柄，再重试。");
            var devices=await Task.Run(NintendoHidDevice.Enumerate,token);
            hid=devices.FirstOrDefault(d=>ControllerInputConfiguration.FromPhysical(d.Kind)==kind &&
                 requested.Input.PhysicalId.Equals(d.PhysicalId,StringComparison.OrdinalIgnoreCase));
            if(hid==null)throw new IOException("未重新发现所选手柄。请检查连接并刷新手柄列表，不会改用其他手柄。");
        }
        Interlocked.Increment(ref radioScan);
        var radios=await WirelessRelayPreflight.SnapshotAsync(wirelessInput,AppendLog,token);
        ApplyWirelessRadioSnapshot(radios);
        WirelessRelayRadio ResolveRadio() => radios.SingleOrDefault(r=>WirelessRelayPreflight.SameInstance(choice,r))
            ??throw new IOException("所选发射器已离线或设备标识变化。请刷新后重新选择。");
        void CheckChoice()
        {
            token.ThrowIfCancellationRequested();
            if(requested!=CurrentRelayChoice || !IsBluetoothOutput)
                throw new IOException("连接选择已变化。请确认后重试。");
        }
        RelayReadiness CheckRoute(WirelessRelayRadio tx)
        {
            var result=WirelessRelayPreflight.Check(kind,mode,upstreamSwitch,tx,radios);
            AppendLog($"[RELAY_PREFLIGHT] input={kind} output={mode} switch={upstreamSwitch} instance={tx.InstanceId} service={tx.Service} pnp={tx.ProblemCode} radios={radios.Count} result={result.Code}");
            if(!result.Allowed)throw new IOException(result.Advice);
            if(hid!=null && WirelessRelayEnvironment.SuppliesInput(hid,tx))
                throw new IOException("所选发射器正在接收这只 Pro1。请改选另一只发射器，或改用 USB 输入后重试。");
            return result;
        }
        var selected=ResolveRadio();
        CheckChoice();
        var readiness=CheckRoute(selected);
        if(!upstreamSwitch)WirelessRelayLocalIpc.Probe();
        string runtime=await Task.Run(()=>WirelessRelayRuntime.EnsureExtracted(),token);
        CheckChoice();
        // A previous lease may make a temporary WinUSB binding look permanent.
        // Restore that exact instance first, then determine the new route again.
        if(wirelessOutput!=null)
        {
            await StopWirelessOutputCoreAsync();
            radios=await WirelessRelayPreflight.SnapshotAsync(wirelessInput,AppendLog,token);
            ApplyWirelessRadioSnapshot(radios);
            selected=ResolveRadio();
            CheckChoice();
            readiness=CheckRoute(selected);
        }
        WirelessRelayPreflight.EnsureNotLeased(selected.InstanceId);
        if(pendingRadioRestores.ContainsKey(selected.InstanceId)) throw new IOException(relayRecovery);
        bool prepare=readiness.Prepare;
        if(prepare)
        {
            RelayNotice("正在检查本机已安装的 WinUSB 绑定包，尚未切换驱动…");
            await RadioDriverLease.CheckBindingAsync(selected,runtime,token);
            CheckChoice();
            if(!MainWindow.ConfirmRelayDriverChange(selected,kind))
            {
                RelayNotice("已取消准备，未切换驱动。可改用已就绪的发射器或本机电脑。");
                return;
            }
            CheckChoice();
        }
        await StopAsync();
        foreach(var controller in pro2Slots){await DisconnectPro2SlotAsync(controller,token);controller.PhysicalInput=null;controller.RefreshFromSource();}
        if(hid!=null)
        {
            string advice=LocalConnectionPreflight.CheckDevice(hid);
            if(advice.Length!=0)RelayNotice(advice);
        }
        async Task RecheckRadioAsync(bool afterSwitch)
        {
            CheckChoice();
            radios=await WirelessRelayPreflight.SnapshotAsync(wirelessInput,AppendLog,token);
            var latest=ResolveRadio();
            var route=CheckRoute(latest);
            if(afterSwitch ? route.Prepare :
                latest.Service!=selected.Service || latest.DriverVersion!=selected.DriverVersion ||
                latest.ProblemCode!=selected.ProblemCode || route.Prepare!=prepare)
                throw new IOException("发射器的驱动或状态已发生变化。请刷新后重试。");
            if(!afterSwitch)WirelessRelayPreflight.EnsureNotLeased(latest.InstanceId);
            selected=latest;
            CheckChoice();
        }
        CheckChoice();
        wirelessNfcStatus="";
        token.ThrowIfCancellationRequested();
        wirelessLastLog=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PRO2WirelessReceiverControlBoard","wireless_relay_logs",DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        var engine=new ExperimentSession(wirelessLastLog,AppendLog,runtime,integrated:true)
        {
            RumbleProfile=GainFor(requested.Mode),
            UseUpstreamSwitch=upstreamSwitch,
            DeferSwitchPairing=requested.Deferred
        };
        activeRelay=requested;
        wirelessOutput=engine;
        WirelessRelayModeActive=true;
        var face=new FaceButtonMapper();var rear=new RearButtonMapper();ViiperVirtualMode mappedMode=requested.Mode;
        Interlocked.Exchange(ref wirelessRearCancelRequested,0);long previousInputTicks=0;
        engine.TransformInput=(state,ticks)=>
        {
            // Keep all mapper state on the physical-input consumer. Resetting
            // while held arms only after release, matching local mode behavior.
            if(Interlocked.Exchange(ref wirelessRearCancelRequested,0)!=0)rear.Reset();
            if(previousInputTicks>0&&ticks>previousInputTicks&&System.Diagnostics.Stopwatch.GetElapsedTime(previousInputTicks,ticks).TotalMilliseconds>100)
                rear.TryHandleInputGap(System.Diagnostics.Stopwatch.GetElapsedTime(previousInputTicks,ticks),out _);
            previousInputTicks=ticks;
            var bindings = Volatile.Read(ref relayBindings);
            return face.ApplyWithRear(state,mappedMode,bindings.Keys.ForMode(mappedMode),rear,bindings.Extra,ticks);
        };
        try
        {
            // Prepare the transmitter before creating a wireless input link.
            // The remaining Windows radio then owns the receiving side.
            async Task PrepareSelectedAsync()
            {
                await RecheckRadioAsync(false);
                RelayNotice("正在备份并准备所选适配器。请等待 Windows 完成检查。");
                selected=await engine.PrepareRadioAsync(selected,token,continuous:true);
                await RecheckRadioAsync(true);
                RelayNotice("发射器已准备，正在连接所选手柄…");
            }
            if(wirelessInput&&prepare)await PrepareSelectedAsync();
            if(kind==ControllerInputKind.Pro2Ble)await engine.ConnectBleAsync(token,targetBle,ResolveStickCalibration);
            else
            {
                if(hid==null)throw new IOException("请选择要连接的实体手柄。");
                await engine.ConnectUsbAsync(hid,token);
            }
            engine.ApplyDeadzones(userSettings.StickDeadzones);
            if(!wirelessInput&&prepare)await PrepareSelectedAsync();
            else await RecheckRadioAsync(prepare);
            double reportRate=requested.Cap;
            await engine.StartRadioAsync(selected,Path.Combine(runtime,"pro2-wireless-pro1-radio.exe"),Path.Combine(runtime,"firmware"),0,token,reportRate,mode);
            relayNotice="";
            ApplyWirelessRadioSnapshot(radios);
            Status=engine.DeferSwitchPairing?"请打开 Switch 的“更改握法／顺序”，等待配对请求。"
                :"已启动 "+WirelessPadModes.Label(mode)+" 转发，请在接收端确认连接。";
            AppendLog("[UNIFIED_OUTPUT] destination=bluetooth mode="+mode+" input="+kind+" radio="+selected.InstanceId+" requested_hz="+reportRate);
        }
        catch(Exception error)
        {
            engine.Log("[UNIFIED_RELAY_START_FAILED] "+error);
            try { await StopWirelessOutputCoreAsync(); }
            catch(Exception cleanup) { AppendLog("[RELAY_CLEANUP] "+cleanup); }
            throw;
        }
        finally{RefreshWirelessPresentation();}
    }
    private async Task StopWirelessOutputCoreAsync()
    {
        var engine=wirelessOutput;
        if(engine!=null)
        {
            relayNotice=engine.RadioRestorePending?"正在恢复所选适配器的原驱动…":"正在停止转发…";
            RefreshWirelessPresentation();
            try { await engine.DisposeAsync(); }
            finally
            {
                wirelessOutput=null;activeRelay=null;wirelessNfcStatus="";WirelessRelayModeActive=false;
                relayNotice=engine.RadioBackupDirectory==null?"转发已停止。":"转发已停止，原驱动已恢复。";
                if(engine.RadioRestorePending)
                {
                    relayNotice="";
                    if (engine.LeasedRadioId is { } id && engine.RadioBackupDirectory is { } directory)
                        pendingRadioRestores[id] = directory;
                    AppendLog("[RELAY_RESTORE_PENDING] instance="+engine.LeasedRadioId+" backup="+engine.RadioBackupDirectory);
                }
                RefreshWirelessPresentation();
                if(!shuttingDown && IsBluetoothOutput)await RefreshWirelessRadiosAsync();
            }
            if(engine.LeasedRadioId is { } leased && pendingRadioRestores.TryGetValue(leased, out var path))
                throw new IOException("尚未确认原驱动恢复，请核对备份并刷新。"+path);
        }
    }
    public Task LoadWirelessTagAsync(string path)=>RunExclusiveAsync("载入只读标签",async token=>
    {
        if(wirelessOutput==null)throw new IOException("先连接并启动转发。");
        if(wirelessOutput.OutputMode!=WirelessPadMode.Pro1)throw new IOException("仅 Pro1 外发支持 NFC 快照。");
        await wirelessOutput.LoadTagAsync(path,token);wirelessNfcStatus="只读标签快照已载入。";OnPropertyChanged(nameof(WirelessNfcStatus));
    },allowWirelessOperation:true);
    public string WirelessLogDirectory=>wirelessLastLog;
    private void CancelWirelessRearButtons()
    {
        if(wirelessOutput==null)return;
        Interlocked.Exchange(ref wirelessRearCancelRequested,1);
        AppendLog("[WIRELESS_MAPPING_CANCEL] release_on_next_fresh_input=true rearm=release_then_press");
    }
    private void RefreshWirelessTelemetry()
    {
        var source = wirelessOutput?.LiveInput;
        var state = GamepadState.Neutral();
        var age = TimeSpan.MaxValue;
        bool live = source != null && source.TryGetLatest(out state, out age) && age.TotalMilliseconds is >= 0 and < 500;
        if (!live) state = GamepadState.Neutral();
        compactInputRate = live ? wirelessOutput!.InputHz.ToString("0.0") : "—";
        compactParsedRate = live ? compactInputRate + " Hz" : "—";
        compactRawRate = "—";
        compactInputAge = live ? age.TotalMilliseconds.ToString("0") + " ms" : "—";
        compactBatteryVisual = BatteryVisual.Create(state,live,state.BatteryLevel!=GamepadState.BatteryUnknown,live,"实体输入");
        if (live && source is NintendoPhysicalInputSource { Device.IsPro1: true } && state.BatteryPercent != GamepadState.BatteryUnknown)
        {
            var visual = state.Clone();
            visual.BatteryLevel = (byte)Math.Round(state.BatteryPercent * .09);
            compactBatteryVisual = BatteryVisual.Create(visual,true,true,true,"Pro1 原生档位") with { Level=state.BatteryLevel+" / 4" };
        }
        compactBattery=Pro2BatteryStatus.Display(state,live);
        foreach(string property in new[]{nameof(CompactInputRate),nameof(CompactRawRate),nameof(CompactParsedRate),nameof(CompactInputAge),
            nameof(CompactBatteryVisual),nameof(CompactBattery),nameof(CompactBatteryHint),nameof(CompactFirmware),nameof(CompactFirmwareHint),
            nameof(CompactHeadset),nameof(BleStabilitySummary),nameof(PrimaryInputLabel),nameof(CompactHapticSource),nameof(CompactActualMode),nameof(WirelessInputSummary)})OnPropertyChanged(property);
    }
    private void RefreshWirelessPresentation()
    {
        NotifyHomeFlow();
        foreach(string property in new[]{nameof(IsBluetoothOutput),nameof(IsLocalOutput),nameof(Ps5ModeHint),nameof(CanUseLocalTools),nameof(CanUseNativePro2Output),nameof(HasWirelessOutput),nameof(UnifiedConnectionTitle),nameof(UnifiedConnectionHint),nameof(UnifiedStateText),nameof(UnifiedFooterText),nameof(UnifiedConnectText),nameof(UnifiedCanConnect),nameof(UnifiedCanStop),nameof(WirelessOutputHint),nameof(WirelessRadioSummary),nameof(WirelessRadioDetails),nameof(WirelessInputSummary),nameof(WirelessNfcStatus),nameof(CanReadWirelessNfc),nameof(CanUseWirelessNfc),nameof(CanOperate)})OnPropertyChanged(property);
        NotifyRoute();
        OnPropertyChanged(nameof(SwitchPairingConfirmationPending));
        OnPropertyChanged(nameof(ShowUnifiedConnect));
        OnPropertyChanged(nameof(CanConfirmSwitchPairing));
        OnPropertyChanged(nameof(CanSelectUpstreamSwitch));
    }
}
