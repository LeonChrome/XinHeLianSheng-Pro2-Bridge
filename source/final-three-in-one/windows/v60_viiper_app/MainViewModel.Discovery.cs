using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Y700Switch2V60Viiper;

public sealed partial class MainViewModel
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int,Pro2ManualCandidate> discoveredTargets = new();
    private CancellationTokenSource? scanning;
    private bool discoveryOffered;
    private int selectedGroupSize;
    private int pendingOutputCount;
    private void RefreshDiscoveryOutput()
    {
        if (pendingOutputCount == 0) return;
        var slots = pro2Slots.Take(pendingOutputCount);
        string next = !IsLocalOutput || !slots.Any(s => s.VirtualDeviceRunning)
            ? "" : slots.All(s => s.Enabled && s.VirtualDeviceRunning && s.ActiveInput.IsRunning &&
                s.Session?.OutputHealth.State == VirtualOutputState.Ready)
                ? "手柄与虚拟输出已就绪，可以打开 Steam。"
                : "请等手柄与虚拟输出都就绪后再打开 Steam。";
        if (next.Length == 0) pendingOutputCount = 0;
        if (discoverySummary == next) return;
        discoverySummary = next;
        OnPropertyChanged(nameof(DiscoverySummary));
        OnPropertyChanged(nameof(HasDiscoverySummary));
    }
    private string discoverySummary = "";
    private IReadOnlyList<ControllerObservation> observations = Array.Empty<ControllerObservation>();
    public bool DiscoveryOpen { get; private set; }
    public bool ShowConnectionHome => !DiscoveryOpen;
    public bool IsDiscovering => scanning != null;
    public bool CanScanAgain => !IsDiscovering && !Busy;
    public string DiscoveryTitle { get; private set; } = "查找手柄";
    public string DiscoveryNote { get; private set; } = "";
    public string DiscoveryCheck { get; private set; } = "";
    public IReadOnlyList<ControllerObservation> DiscoveryDevices => observations;
    public string DiscoverySummary => discoverySummary;
    public bool HasDiscoverySummary => discoverySummary.Length > 0;
    public int DiscoveryCount => observations.Count(x => x.Selected);
    public bool CanAcceptDiscovery => CanScanAgain && DiscoveryCount is >= 1 and <= 4;
    public string DiscoveryAction => DiscoveryCount > 4 ? "最多选择 4 只" :
        DiscoveryCount == 0 ? "请选择手柄" : DiscoveryCount == 1 ? "下一步 · 选择用途" : "下一步 · 本机使用 " + DiscoveryCount + " 只";
    public string SelectionAdvice => string.Join(" ", observations.Where(x => x.Selected && x.DeviceAdvice.Length > 0)
        .Select(x => x.DeviceAdvice).Distinct());
    public bool CanFindControllers => !Busy && CanReplaceSelection();
    public string DiscoveryStartLabel => selectedGroupSize > 1 && IsLocalOutput ? "连接所选 " + selectedGroupSize + " 只" : UnifiedConnectText;
    public bool CanStartSelection => selectedGroupSize > 1 && IsLocalOutput ? CanOperate : UnifiedCanConnect;
    private ICommand? discoverControllers, closeDiscovery, acceptDiscovery;
    public ICommand DiscoverControllersCommand => discoverControllers ??= new RelayCommand(_ => OpenDiscoveryAsync());
    public ICommand CloseDiscoveryCommand => closeDiscovery ??= new RelayCommand(_ =>
    {
        DiscoveryOpen = false;
        scanning?.Cancel();
        NotifyDiscovery();
    });
    public ICommand AcceptDiscoveryCommand => acceptDiscovery ??= new RelayCommand(_ => AcceptDiscovery());
    private bool CanReplaceSelection() => !Running && !HasWirelessOutput && IsLocalOutput && !AutoReconnectEnabled &&
        pro2Slots.All(s => !s.AutoReconnectEnabled && !s.InputSource.IsRunning && !s.InputSource.IsTransportConnected &&
            !s.VirtualDeviceRunning && !s.IsSleeping && s.CanChangeConnection &&
            s.PhysicalInput?.IsRunning != true && s.PhysicalReconnectTask is not { IsCompleted:false });
    private readonly bool noSavedControllerAtLaunch;
    private bool FirstSetup => !previewOnly && !Bootstrap.SafeStartup && App.RecoveryLaunch == null &&
        noSavedControllerAtLaunch &&
        !Environment.GetCommandLineArgs().Contains("--connect-pro2", StringComparer.OrdinalIgnoreCase);

    private void NotifyDiscovery()
    {
        foreach (var property in new[]{nameof(DiscoveryOpen),nameof(ShowConnectionHome),nameof(IsDiscovering),
            nameof(DiscoveryTitle),nameof(DiscoveryNote),nameof(DiscoveryCheck),nameof(DiscoveryDevices),
            nameof(DiscoveryCount),nameof(CanScanAgain),nameof(CanAcceptDiscovery),nameof(DiscoveryAction),
            nameof(SelectionAdvice),nameof(DiscoverySummary),nameof(HasDiscoverySummary),nameof(CanFindControllers),
            nameof(DiscoveryStartLabel),nameof(CanStartSelection)}) OnPropertyChanged(property);
    }
    private void ChoiceChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(ControllerObservation.Selected)) NotifyDiscovery();
    }
    private void DisplayDevices(IReadOnlyList<ControllerObservation> rows)
    {
        foreach (var item in observations) item.PropertyChanged -= ChoiceChanged;
        observations = rows;
        foreach (var item in rows) item.PropertyChanged += ChoiceChanged;
    }
    // The preview path never enumerates hardware, starts a server or persists settings.
    public void PreviewDiscovery(ControllerScanResult result)
    {
        if (!previewOnly) throw new InvalidOperationException("仅预览模式可载入样例");
        DisplayDevices(result.Devices);
        DiscoveryOpen = true;
        DiscoveryNote = result.Note;
        DiscoveryTitle = "选择手柄 · 发现 " + observations.Count + " 台设备";
        DiscoveryCheck = "界面预览 · 示例设备，未查询驱动或端口。";
        NotifyDiscovery();
    }

    private async Task OpenDiscoveryAsync()
    {
        if (!CanFindControllers || previewOnly || shuttingDown) return;
        discoveryOffered = true;
        await RunExclusiveAsync("查找手柄", async token =>
        {
            if (!CanReplaceSelection()) return;
            using var scan = CancellationTokenSource.CreateLinkedTokenSource(token);
            scanning = scan;
            DiscoveryOpen = true;
            DisplayDevices(Array.Empty<ControllerObservation>());
            DiscoveryNote = DiscoveryCheck = "";
            DiscoveryTitle = "正在查找 USB 手柄";
            NotifyDiscovery();
            try
            {
                var result = await ControllerDiscovery.ScanAsync(
                    (wireless, ct) => Task.Run(() => NintendoHidDevice.EnumerateTransport(wireless),ct).WaitAsync(TimeSpan.FromSeconds(6),ct),
                    async (note, ct) =>
                    {
                        await bleOperationGate.WaitAsync(ct);
                        try { return await inputSource.DiscoverForSetupAsync(new DirectProgress<string>(AppendLog),note,ct); }
                        finally { bleOperationGate.Release(); }
                    },
                    stage => { DiscoveryTitle = stage; NotifyDiscovery(); }, scan.Token, LocalConnectionPreflight.CheckDevice);
                scan.Token.ThrowIfCancellationRequested();
                DisplayDevices(result.Devices);
                DiscoveryTitle = observations.Count == 0 ? "未发现支持的手柄" : "选择手柄 · 发现 " + observations.Count + " 台设备";
                DiscoveryNote = result.Note;
                AppendLog("[DISCOVERY] order=usb,classic,ble count=" + observations.Count + " note=" + result.Note);
                DiscoveryCheck = "正在检查本机输出…";
                NotifyDiscovery();
                var check = await InspectLocalAsync(scan.Token);
                scan.Token.ThrowIfCancellationRequested();
                DiscoveryCheck = check.Message;
            }
            catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
            catch (Exception e)
            {
                DiscoveryTitle = "扫描未全部完成";
                DiscoveryNote = FirstLine(e.Message) + "。请重试或手动设置。";
                DiscoveryCheck = "";
                AppendLog("[DISCOVERY] " + e);
            }
            finally { scanning = null; NotifyDiscovery(); }
        },isStartupAutomationOperation:true);
        NotifyDiscovery();
    }
    private async Task<LocalConnectionCheck> InspectLocalAsync(CancellationToken token)
    {
        var check = await LocalConnectionPreflight.CheckAsync(Host,Port,userSettings.UsbipExecutablePath,
            viiperProcess is { HasExited:false }, token);
        AppendLog("[LOCAL_PREFLIGHT] " + check.Details);
        return check;
    }
    internal Pro2ManualCandidate? DiscoveredBleTarget(Pro2ControllerSlot slot) =>
        slot.IsBleInputSelected && discoveredTargets.TryGetValue(slot.Index,out var value) ? value : null;

    private void ForgetDiscoveryChoice(int index)
    {
        discoveredTargets.TryRemove(index,out _);
        if (index == 1) manualReconnectTarget = null;
        selectedGroupSize = pendingOutputCount = 0;
        discoverySummary = "";
        NotifyDiscovery();
    }

    private void AcceptDiscovery()
    {
        if (!DiscoveryOpen || !CanAcceptDiscovery || !CanReplaceSelection()) return;
        pendingOutputCount = 0;
        var chosen = observations.Where(x => x.Selected).ToArray();
        discoveredControllers = observations.Where(x => x.Hid != null).Select(x => x.Hid!).ToArray();
        manualReconnectTarget = null;
        discoveredTargets.Clear();
        for (int i=0; i<pro2Slots.Length; ++i)
        {
            var slot = pro2Slots[i];
            if (i < chosen.Length)
            {
                var row = chosen[i];
                slot.LoadInputConfiguration(new(row.Kind,row.Hid?.PhysicalId ?? ""));
                if (row.Ble != null) discoveredTargets[slot.Index] = row.Ble;
            }
            slot.Enabled = i < chosen.Length;
        }
        ApplyDiscoveredControllers(discoveredControllers);
        OnInputConfigurationChanged(pro2Slots[0]);
        selectedGroupSize = chosen.Length;
        discoverySummary = string.Join("   ·   ",chosen.Select((r,i) => (i+1)+"  "+(r.Ble?.AddressText ?? r.Label))) +
            (chosen.Length > 1 ? "   |   多手柄可分别选模式，蓝牙转发仅使用手柄 1。" : "");
        DiscoveryOpen = false;
        Status = "已选择手柄。确认输出模式后连接。";
        NotifyDiscovery();
    }
    private async Task ConnectLocalSelectionAsync(CancellationToken token)
    {
        if(previewOnly) return;
        pendingOutputCount = 0;
        discoverySummary = "";
        NotifyDiscovery();
        var check = await InspectLocalAsync(token);
        if (!check.CanContinue)
        {
            discoverySummary = Status = check.Message;
            NotifyDiscovery();
            return;
        }
        manualReconnectTarget = null;
        if (selectedGroupSize <= 1)
        {
            try { await ConnectConfiguredSlotAsync(pro2Slots[0],token); }
            catch(Exception e) when(e is not OperationCanceledException)
            {
                discoverySummary = FirstLine(e.Message);
                NotifyDiscovery();
                throw;
            }
            pendingOutputCount = 1;
            RefreshDiscoveryOutput();
            NotifyDiscovery();
            return;
        }

        // Avoid creating virtual devices for the other selected slots until each
        // physical input is verified. A failed slot must not tear down its peers.
        var failed = new List<string>();
        int count = selectedGroupSize;
        foreach (var slot in pro2Slots.Take(count).Where(s=>s.Enabled))
        {
            token.ThrowIfCancellationRequested();
            if (slot.VirtualDeviceRunning && slot.ActiveInput.IsRunning) continue;
            try
            {
                if (slot.IsPhysicalInputSelected) await ConnectConfiguredSlotAsync(slot,token);
                else
                {
                    if (!slot.InputSource.IsRunning) await TryConnectPro2SlotOnceAsync(slot,token);
                    if (!slot.InputSource.IsRunning) throw new InvalidOperationException("未连上所选 Pro2。请再次开启配对广播后重试。");
                    StartBleSlotGuard(slot);
                    if (!slot.InputSource.IsGameplayReady) throw new InvalidOperationException("已连接，正在等待输入达到游玩门槛。");
                    await EnsureViiperReadyAsync(token);
                    if (!await StartSingleSlotSessionAsync(slot, RuntimeProfileForSlot(slot),token))
                        throw new InvalidOperationException(slot.Status);
                    Running = true;
                    SetActiveMode(pro2Slots[0].SelectedMode);
                    if (slot.Session?.Profile.IsPs5Family == true) await ApplyDualSenseAudioGuardAsync(token);
                }
                slot.LastConnectionError = "";
            }
            catch (OperationCanceledException) when(token.IsCancellationRequested) { throw; }
            catch(Exception e)
            {
                slot.LastConnectionError = FirstLine(e.Message);
                failed.Add(slot.Name + " · " + slot.LastConnectionError);
                AppendLog("[DISCOVERY_CONNECT] slot=" + slot.Index + " error=" + e);
            }
            finally { slot.RefreshFromSource(); }
        }
        discoverySummary = Status = failed.Count == 0 ? "请在「多手柄」查看各路输入与虚拟输出。" :
            string.Join("  ",failed) + "  可重试未接入的手柄。";
        if (failed.Count == 0) { selectedGroupSize = 0; pendingOutputCount = count; }
        RefreshCompactPresentation();
        NotifyDiscovery();
    }
}
