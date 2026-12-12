using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Y700Switch2V60Viiper;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? trialStop;
    private ICommand? trialPlayCommand, trialStopCommand;
    private int trialSlot;
    private string hdTrialStatus = "";

    public int TrialSlot
    {
        get => trialSlot;
        set
        {
            if (value is < 0 or > 3 || value==trialSlot) return;
            CancelHdTrial();
            trialSlot=value;
            HdTrialStatus="";
            OnPropertyChanged();
        }
    }
    public string HdTrialStatus { get => hdTrialStatus; private set { hdTrialStatus=value; OnPropertyChanged(); } }
    public bool TrialRunning => trialStop != null;
    public ICommand PlayHdTrialCommand => trialPlayCommand ??= new RelayCommand(PlayHdTrialAsync);
    public ICommand StopHdTrialCommand => trialStopCommand ??= new RelayCommand(_=>CancelHdTrial());
    internal void CancelHdTrial() => trialStop?.Cancel();
    private async Task PlayHdTrialAsync(object? parameter)
    {
        if (trialStop!=null || shuttingDown || !Enum.TryParse<HdTrial>(parameter as string,out var effect) || !Enum.IsDefined(effect)) return;
        int index=TrialSlot;
        var input=MonitorSource(index);
        if (IsBluetoothOutput && index!=0) { HdTrialStatus="蓝牙转发请选手柄 1"; return; }
        if (previewOnly || input is not IGamepadOutputSink {IsOutputReady:true} sink || !input.IsRunning)
        { HdTrialStatus=$"手柄 {index+1} 的震动输出未就绪，请先连接"; return; }
        ViiperVirtualMode LiveMode() => IsBluetoothOutput && activeRelay is { } relay ? relay.Mode : SlotOutputMode(pro2Slots[index]);
        var mode=LiveMode();
        if (ProfileKey(mode)!=ProfileKey(tuningMode))
        { HdTrialStatus=$"请先选择手柄 {index+1} 当前的输出模式"; return; }
        if (Busy) { HdTrialStatus="请等待连接操作完成"; return; }
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token);
        trialStop=cts;
        OnPropertyChanged(nameof(TrialRunning));
        try
        {
            HdTrialStatus=effect==HdTrial.Sweep ? "双侧扫频中 · 80–480 Hz" : "正在测试…";
            bool StillSelected() => !shuttingDown && !Busy && input.IsRunning && ReferenceEquals(input,MonitorSource(index)) &&
                index==TrialSlot && LiveMode()==mode && ProfileKey(mode)==ProfileKey(tuningMode);
            int count=await HdRumbleTrial.PlayAsync(sink,effect,StillSelected,cts.Token);
            HdTrialStatus="测试指令已发送";
            AppendLog($"[HD_TRIAL] slot={index+1} mode={mode} effect={effect} queued={count} {GainFor(mode).Telemetry}");
        }
        catch(OperationCanceledException) { HdTrialStatus="测试已停止"; }
        catch(Exception ex) { HdTrialStatus="测试中断 · "+FirstLine(ex.Message); AppendLog("[HD_TRIAL] "+HdTrialStatus); }
        finally { trialStop=null; OnPropertyChanged(nameof(TrialRunning)); }
    }
}
