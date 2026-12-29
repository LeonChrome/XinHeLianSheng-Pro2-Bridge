using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Y700Switch2V60Viiper;

public sealed partial class MainViewModel
{
    private readonly SemaphoreSlim deviceListGate=new(1,1);
    private IReadOnlyList<NintendoHidDevice> discoveredControllers=Array.Empty<NintendoHidDevice>();
    private ICommand? refreshControllerDevicesCommand;
    private readonly ConcurrentDictionary<int,byte> queuedSlotOutputs=new();
    private readonly ConcurrentDictionary<int,CancellationTokenSource> attemptedSlotOutputs=new();
    public ICommand RefreshControllerDevicesCommand => refreshControllerDevicesCommand ??= new RelayCommand(_=>RefreshControllerDevicesAsync());
    public bool PrimaryBleControlsVisible => pro2Slots[0].IsBleInputSelected && PrimaryPhysical==null;
    public async Task RefreshControllerDevicesAsync(bool wait = false)
    {
        if(previewOnly || shuttingDown) return;
        if(wait) await deviceListGate.WaitAsync();
        else if(!await deviceListGate.WaitAsync(0)) return;
        try
        {
            discoveredControllers=await Task.Run(NintendoHidDevice.Enumerate);
            ApplyDiscoveredControllers(discoveredControllers);
            AppendLog("[CONTROLLER_DISCOVERY] physical_count="+discoveredControllers.Count+" virtual_devices_excluded=true");
        }
        catch(Exception e) { Status="手柄列表刷新失败："+FirstLine(e.Message); AppendLog("[CONTROLLER_DISCOVERY] "+e); }
        finally { deviceListGate.Release(); }
    }
    private void ApplyDiscoveredControllers(IReadOnlyList<NintendoHidDevice> devices)
    {
        foreach(var slot in pro2Slots)
            slot.UpdateDeviceChoices(devices,pro2Slots);
    }
    private async Task ConnectConfiguredSlotAsync(Pro2ControllerSlot slot, CancellationToken token)
    {
        slot.LastConnectionError="";
        try { await ConnectConfiguredSlotCoreAsync(slot,token); }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { throw; }
        catch(Exception error)
        {
            slot.LastConnectionError="连接未完成："+FirstLine(error.Message);
            AppendLog("[SLOT_INPUT_CONNECT] slot="+slot.Index+" requested="+slot.SelectedInputKind+" error="+error);
            throw;
        }
    }
    private async Task ConnectConfiguredSlotCoreAsync(Pro2ControllerSlot slot, CancellationToken token)
    {
        if(previewOnly) { Status="界面预览不连接实体设备。"; return; }
        attemptedSlotOutputs.TryRemove(slot.Index,out _);
        if(!slot.CanChangeConnection) throw new InvalidOperationException("此手柄正在读卡，请先取消或等待读取结束，再更换连接。");
        slot.Enabled=true;
        if(slot.SelectedInputKind==ControllerInputKind.Pro2Ble)
        {
            // Join the passive listener before a foreground search takes over.
            if (AutoSleepState(slot.Index).ResumeAddress.Length > 0 || slot.IsSleeping ||
                slot.AutoReconnectCts is { IsCancellationRequested: true })
            {
                if (slot.Index == 1) await StopPrimaryBleReconnectOnlyAsync();
                else await slot.StopAutoReconnectAsync();
                ClearSleepState(slot);
            }
            if(slot.PhysicalInput is { } physical)
            {
                await StopPhysicalReconnectAsync(slot);
                await physical.DisposeAsync(); slot.PhysicalInput=null;
                ClearSleepState(slot);
            }
            if(slot.Index==1) { manualReconnectTarget=null; await EnterGameAsync(token); }
            else await StartPro2SlotAutoReconnectAsync(slot,token);
        }
        else
        {
            await RefreshControllerDevicesAsync(wait:true);
            var selected=slot.PhysicalDeviceChoices.FirstOrDefault(d=>string.Equals(d.PhysicalId,slot.SelectedPhysicalId,StringComparison.OrdinalIgnoreCase));
            if(selected==null) throw new InvalidOperationException(slot.InputChoiceLabel+" · "+slot.DeviceChoiceHint);
            await ConnectPhysicalInputCoreAsync(slot,selected,token);
        }
        slot.RefreshFromSource(); RefreshCompactPresentation();
    }
    private void OnInputConfigurationChanged(Pro2ControllerSlot slot)
    {
        if (!slot.IsBleInputSelected) CancelPendingHostResume(slot);
        userSettings.SlotInputs=pro2Slots.Select(s=>s.InputConfiguration).ToArray();
        SaveUserSettings("[INPUT_CONFIGURATION]");
        OnPropertyChanged(nameof(PrimaryBleControlsVisible)); RefreshCompactPresentation();
    }
    public Task InitializeControllerChoicesAsync() => (!FirstSetup || discoveryOffered && !DiscoveryOpen) && pro2Slots.Any(s=>s.IsPhysicalInputSelected) ? RefreshControllerDevicesAsync() : Task.CompletedTask;
    private Task ConnectEnabledControllerSlotsAsync(CancellationToken token) =>
        ConnectEnabledControllerSlotsAsync(token, null);
    private async Task ConnectEnabledControllerSlotsAsync(CancellationToken token, string[]? restoring)
    {
        foreach(var slot in pro2Slots.Where(s=>s.Enabled))
        {
            if (restoring != null && restoring[slot.Index - 1].Length > 0) continue;
            try { await ConnectConfiguredSlotAsync(slot,token); }
            catch(OperationCanceledException) when(token.IsCancellationRequested) { throw; }
            catch(Exception e) { slot.Status="连接失败："+FirstLine(e.Message); AppendLog("[STARTUP_INPUT] slot="+slot.Index+" "+e); }
        }
    }
    private void QueueSlotOutputResume(Pro2ControllerSlot slot)
    {
        // A queued callback belongs to one reconnect guard only. A paused, removed
        // or reassigned slot must not inherit its callback or a previous failure.
        var guard=slot.AutoReconnectCts;
        if(previewOnly || guard==null || !CanResume() || !queuedSlotOutputs.TryAdd(slot.Index,0)) return;
        bool CanResume() => guard is { IsCancellationRequested:false } && ReferenceEquals(slot.AutoReconnectCts,guard)
            && slot.Enabled && slot.AutoReconnectEnabled && slot.PhysicalInput==null && slot.IsBleInputSelected
            && !slot.VirtualDeviceRunning && slot.InputSource.IsGameplayReady
            && !(attemptedSlotOutputs.TryGetValue(slot.Index,out var attempted) && ReferenceEquals(attempted,guard));
        async Task Resume()
        {
            try
            {
                if(!CanResume() || Busy) return;
                await RunExclusiveAsync("接入手柄 "+slot.Index+" 游戏输出",async token=>
                {
                    if(!CanResume()) return;
                    attemptedSlotOutputs[slot.Index]=guard;
                    try
                    {
                        await EnsureViiperReadyAsync(token);
                        if (!Running && !guard.IsCancellationRequested && slot.InputSource.IsGameplayReady)
                            await CleanupVirtualDeviceResidueAsync("before_slot_resume", token, includePnpDump: false);
                        if(!ReferenceEquals(slot.AutoReconnectCts,guard) || guard.IsCancellationRequested ||
                            !slot.Enabled || !slot.IsBleInputSelected || !slot.InputSource.IsGameplayReady)
                        {
                            attemptedSlotOutputs.TryRemove(slot.Index,out _);
                            return;
                        }
                        if(!await StartSingleSlotSessionAsync(slot,RuntimeProfileForSlot(slot),token))
                        {
                            slot.LastConnectionError=slot.Status;
                            return;
                        }
                        slot.LastConnectionError="";
                        Running=true; SetActiveMode(pro2Slots[0].Session?.Profile.Mode ?? pro2Slots[0].SelectedMode);
                        if(HasPs5VirtualOutput) await ApplyDualSenseAudioGuardAsync(token);
                        slot.RefreshFromSource(); RefreshCompactPresentation();
                    }
                    catch(OperationCanceledException) when(token.IsCancellationRequested) { throw; }
                    catch(Exception error)
                    {
                        slot.LastConnectionError="游戏输出未就绪："+FirstLine(error.Message);
                        throw;
                    }
                },isStartupAutomationOperation:true);
            }
            finally { queuedSlotOutputs.TryRemove(slot.Index,out _); }
        }
        if(uiContext!=null) uiContext.Post(async _=>await Resume(),null); else _=Task.Run(Resume);
    }
}
