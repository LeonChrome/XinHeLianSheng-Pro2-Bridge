using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Y700Switch2V60Viiper;

public sealed record PhysicalInputSnapshot(bool Running, string Status, double Hz, double AgeMs,
    long Reports, long RejectedReports, long QueueDrops, double GapP50, double GapP95, double GapMax,
    string Calibration, string Identity, string NfcStatus);
public sealed record NintendoNfcTag(byte[] Uid, byte[] Data, string Controller, string Transport, DateTimeOffset ReadAt)
{public byte[] Signature { get; init; }=[];}
public interface INintendoHidTransport : IAsyncDisposable
{
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token);
    Task WriteAsync(ReadOnlyMemory<byte> report, CancellationToken token);
}

public sealed partial class NintendoPhysicalInputSource : IGamepadInputSource, IGamepadInputMetricsSource,
    IGamepadInputRateSource, IGamepadFreshSequentialInputSource, IGamepadRealtimeInputSource,
    IGamepadSessionInputSource, IGamepadSignaledInputSource, IGamepadOutputSink
{
    private static readonly ConcurrentDictionary<string, byte> Owners = new(StringComparer.OrdinalIgnoreCase);
    internal static bool InUse(string physicalId) => Owners.ContainsKey(physicalId);
    private readonly NintendoHidDevice device;
    private readonly NintendoPhysicalParser parser;
    private readonly Action<string> log;
    private readonly object gate = new(), replyGate = new();
    private readonly Queue<GamepadState> states = new();
    private readonly Queue<(long Tick,double Gap)> stamps = new();
    private readonly InputFrameSignal inputSignal = new();
    private readonly SemaphoreSlim commandGate = new(1,1), nfcGate = new(1,1);
    private readonly SemaphoreSlim physicalOutputGate = new(1,1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly record struct PendingFeedback(Pro2OutputPacket Packet, long Revision)
    {
        public long EnqueuedAt { get; } = Stopwatch.GetTimestamp();
    }
    private readonly Channel<PendingFeedback> outputs = Channel.CreateBounded<PendingFeedback>(new BoundedChannelOptions(8)
        { SingleReader=false, SingleWriter=false, FullMode=BoundedChannelFullMode.DropOldest });
    private readonly Channel<byte[]> mcu = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
        { SingleReader=true, SingleWriter=true, FullMode=BoundedChannelFullMode.DropOldest });
    private INintendoHidTransport? transport;
    private INintendoUsbCommandChannel? usbCommands;
    private Task? readTask, outputTask;
    private TaskCompletionSource<byte[]>? reply;
    private Func<byte[],bool>? replyMatcher;
    private GamepadState latest = GamepadState.Neutral();
    private bool ownsDevice, initialized;
    private volatile bool running, nfcBusy;
    private string status = "未连接", nfcStatus = "未读取";
    private long total, rejected, drops, lastTicks, lastMetric;
    private long outputWrites, outputSuperseded, outputFailures;
    private byte[]? previousRaw;
    private uint previousDeviceClock;
    private long repeatedRaw, repeatedClock, clockChanges;
    private string lastGyroResult = "";
    private int sequence;
    private RumbleGainProfile rumbleGain = RumbleGainProfile.Unity;
    private readonly object feedbackGate = new();
    private long feedbackRevision;
    private bool hasFeedback;
    public RumbleGainProfile RumbleProfile => Volatile.Read(ref rumbleGain);
    private long cachedRateTicks;
    private double cachedRate;
    private int disposeStarted;
    private readonly TaskCompletionSource disposeComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public NintendoPhysicalInputSource(NintendoHidDevice device, Action<string>? log = null)
    { this.device=device; parser=new(device.Kind); this.log=log ?? (_=>{}); }
    public NintendoHidDevice Device => device;
    public bool IsRunning => running && (!nfcBusy || !device.IsPro1);
    public string Status => status;
    public bool IsOutputReady => running && initialized && !nfcBusy && Volatile.Read(ref disposeStarted)==0 &&
        Volatile.Read(ref outputTask) is { IsCompleted:false };
    public bool CanReadNfc => running && device.Kind==NintendoInputKind.Pro1Bluetooth && device.InputLength>=362;
    public string CapabilitySummary => device.IsPro1
        ? "Pro1：按键、摇杆、陀螺仪、震动；实体没有背键和 C 键。NFC："+
            (device.Kind==NintendoInputKind.Pro1Bluetooth ? device.InputLength>=362 ? "只读实验，需实卡验证。" : "此 HID 接口未暴露完整 NFC 报告。" : "USB 路线尚未接入，请改用 Pro1 蓝牙读取。")
        : "Pro2 USB：按键、摇杆、背键、C 键、陀螺仪、震动。需要读卡时可用 Pro2 无线或一代 Switch 外发读卡功能。";
    public string NfcStatus => nfcStatus;
    public bool IsReadingNfc => nfcBusy;
    public double CurrentParsedRateHz
    {
        get
        {
            lock(gate)
            {
                long now=Stopwatch.GetTimestamp();
                if(cachedRateTicks==0 || Stopwatch.GetElapsedTime(cachedRateTicks,now).TotalMilliseconds>=250)
                {
                    cachedRateTicks=now;
                    double span=stamps.Count>1 ? Stopwatch.GetElapsedTime(stamps.Peek().Tick,lastTicks).TotalSeconds : 0;
                    cachedRate=span>0 ? (stamps.Count-1)/span : 0;
                }
                return lastTicks>0 && Stopwatch.GetElapsedTime(lastTicks,now).TotalSeconds<1 ? cachedRate : 0;
            }
        }
    }
    public string MetricsSummary => Format(Snapshot())+" "+RumbleProfile.Telemetry;
    public void SetDeadzones(StickDeadzoneSettings settings) { lock(gate) parser.SetDeadzones(settings); }
    public string StartGyroCalibration() { lock(gate) return parser.StartGyroCalibration(); }
    public string GyroCalibrationSummary { get { lock(gate) return parser.GyroCalibrationSummary; } }
    public void CancelGyroCalibration() { lock(gate) parser.CancelGyroCalibration(); }
    public Pro2StickCalibrationProfile StickCalibrationProfile { get { lock(gate) return parser.StickCalibrationProfile; } }
    public string StickCalibrationSummary { get { lock(gate) return parser.StickCalibrationSummary; } }
    public Pro2PhysicalStickAxes LastPhysicalStickAxes { get { lock(gate) return parser.LastPhysicalStickAxes; } }
    public string SetStickCalibration(Pro2StickCalibrationProfile? profile) { lock(gate) return parser.SetStickCalibration(profile); }
    public string StartStickCalibration(bool range) { lock(gate) return parser.StartStickCalibration(range); }
    public void CancelStickCalibration() { lock(gate) parser.CancelStickCalibration(); }
    public Pro2StickCalibrationResult CompleteStickCalibration(bool range) { lock(gate) return parser.CompleteStickCalibration(range); }
    public void SetRumbleGain(double gain) => SetRumbleGain(new RumbleGainProfile(gain));
    public void SetRumbleGain(RumbleGainProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock(feedbackGate)
        {
            RumbleGainProfile old=Interlocked.Exchange(ref rumbleGain,profile);
            if(!hasFeedback || !IsOutputReady || old.SameOutput(profile)) return;
            // A pending sample may already be waiting on physicalOutputGate.
            // Invalidate it too, and never discard a queued stop without
            // replacing it. No feedback is generated before the first command.
            feedbackRevision++;
            while(outputs.Reader.TryRead(out _)) Interlocked.Increment(ref outputSuperseded);
            outputs.Writer.TryWrite(new(Pro2OutputPacketMapper.BuildOrdinaryPacket(0,0,"physical-gain-stop"),feedbackRevision));
        }
    }
    public async Task<bool> SetPlayerLightsAsync(byte mask,CancellationToken token)
    {
        if(!running||!initialized||!await nfcGate.WaitAsync(0,token).ConfigureAwait(false))return false;
        try
        {
            await physicalOutputGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if(device.IsPro1)await SubcommandAsync(0x30,[mask],token).ConfigureAwait(false);
                else if(usbCommands!=null)await Task.Run(()=>usbCommands.Send(9,7,[mask,0,0,0,0,0,0,0]),CancellationToken.None).ConfigureAwait(false);
                else return false;
                log("[PHYSICAL_PLAYER_LIGHTS] mask=0x"+mask.ToString("X2")+" ack=matched input_mode_changes=0");return true;
            }
            finally{physicalOutputGate.Release();}
        }
        finally{nfcGate.Release();}
    }
    public async Task ConnectAsync(CancellationToken token, INintendoHidTransport? suppliedTransport = null,
        INintendoUsbCommandChannel? suppliedCommands = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeStarted)!=0,this);
        if (!Owners.TryAdd(device.PhysicalId,0))
            throw new IOException("这只手柄已由本助手打开。请先断开原槽位或停止转发，再重试。");
        ownsDevice=true;
        try
        {
            transport=suppliedTransport ?? new NintendoHidConnection(device);
            // Never let WPF's synchronization context schedule physical input.
            readTask=Task.Run(()=>ReadLoopAsync(lifetime.Token));
            log($"[PHYSICAL_INPUT_OPEN] kind={device.Kind} id=\"{device.PhysicalId}\" input_length={device.InputLength} output_length={device.OutputLength} virtual_input_excluded=true");
            if (device.IsPro1)
            {
                if (device.Kind==NintendoInputKind.Pro1Usb)
                {
                    foreach (byte command in new byte[]{2,3,2})
                        await ExchangeAsync([0x80,command], p=>p.Length>=2&&p[0]==0x81&&p[1]==command,token);
                    // ForceUSB deliberately has no ACK (same policy as SDL).
                    await transport.WriteAsync(new byte[]{0x80,4},token);
                }
                byte[] sticks=[],imu=[];
                try { sticks=await ReadSpiAsync(0x603d,18,token); imu=await ReadSpiAsync(0x6020,24,token); }
                catch(Exception e) when(e is IOException or TimeoutException) { log("[PRO1_CALIBRATION] fallback="+e.Message); }
                lock(gate) parser.SetPro1FactoryCalibration(sticks,imu);
                await SubcommandAsync(0x40,[1],token);
                await SubcommandAsync(0x41,[3,0,1,1],token);
                await SubcommandAsync(0x48,[1],token);
                await SubcommandAsync(0x03,[0x30],token);
            }
            else
            {
                usbCommands=suppliedCommands ?? Pro2UsbCommands.Open(device,log);
                await Task.Run(()=>Pro2UsbCommands.Initialize(usbCommands,log),token);
            }
            initialized=true;
            long deadline=Stopwatch.GetTimestamp();
            while (Volatile.Read(ref total)<3 && Stopwatch.GetElapsedTime(deadline).TotalSeconds<4)
            { token.ThrowIfCancellationRequested(); if (readTask.IsCompleted) await readTask; await Task.Delay(50,token); }
            if (total<3 || readTask.IsCompleted)
                throw new IOException("未收到持续有效的输入。" + (device.Kind == NintendoInputKind.Pro1Bluetooth
                    ? "请唤醒手柄，确认 Windows 蓝牙中已连接后重试。"
                    : "请检查 USB 数据线后重新连接。" + LocalConnectionPreflight.SteamAdvice()));
            running=true; status="已连接 · "+device.Kind;
            Volatile.Write(ref outputTask,Task.Run(()=>OutputLoopAsync(lifetime.Token)));
            log("[PHYSICAL_INPUT_READY] "+MetricsSummary+" windows_native_transport="+(suppliedTransport==null)+" scope=current_connection_only");
        }
        catch { await DisposeAsync(); throw; }
    }
    private async Task<byte[]> ReadSpiAsync(uint address, byte length, CancellationToken token)
    {
        byte[] data=[(byte)address,(byte)(address>>8),(byte)(address>>16),(byte)(address>>24),length];
        var response=await SubcommandAsync(0x10,data,token);
        if(response.Length<20+length || !response.AsSpan(15,5).SequenceEqual(data)) throw new IOException("Pro1 校准应答地址不符");
        return response[20..(20+length)];
    }
    private async Task<byte[]> SubcommandAsync(byte command, byte[] data, CancellationToken token)
    {
        byte[] packet=new byte[11+data.Length]; packet[0]=1; packet[1]=NextSequence();
        Pro1PhysicalRumble.Neutral.CopyTo(packet,2); packet[10]=command; data.CopyTo(packet,11);
        var response=await ExchangeAsync(packet,p=>p.Length>=15&&p[0]==0x21&&p[14]==command,token);
        if((response[13]&0x80)==0) throw new IOException($"Pro1 命令 {command:X2} 被拒绝：{response[13]:X2}");
        return response;
    }
    private byte NextSequence() => (byte)(Interlocked.Increment(ref sequence)&15);
    private async Task<byte[]> ExchangeAsync(byte[] request, Func<byte[],bool> match, CancellationToken token)
    {
        await commandGate.WaitAsync(token);
        try
        {
            var pending=new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock(replyGate) { reply=pending; replyMatcher=match; }
            await transport!.WriteAsync(request,token);
            return await pending.Task.WaitAsync(TimeSpan.FromSeconds(2),token);
        }
        finally { lock(replyGate) { reply=null; replyMatcher=null; } commandGate.Release(); }
    }
    private async Task ReadLoopAsync(CancellationToken token)
    {
        try
        {
            byte[] buffer=new byte[Math.Max(device.InputLength,368)];
            while (!token.IsCancellationRequested)
            {
                int length=await transport!.ReadAsync(buffer.AsMemory(0,device.InputLength),token).ConfigureAwait(false);
                if(length==0) throw new IOException("实体 HID 输入已关闭");
                byte[] report=buffer.AsSpan(0,length).ToArray();
                lock(replyGate) if(replyMatcher?.Invoke(report)==true) reply?.TrySetResult(report);
                if(nfcBusy && device.IsPro1)
                {
                    if(report[0]==0x31) mcu.Writer.TryWrite(report);
                    // NFC command replies may contain repeated button state.
                    // They are never counted as gameplay reports or rate evidence.
                    continue;
                }
                long now=Stopwatch.GetTimestamp();
                lock(gate)
                {
                    if(!parser.TryParse(report,out var state)) { rejected++; continue; }
                    string gyroResult = parser.GyroCalibrationResult;
                    if (gyroResult != lastGyroResult)
                    {
                        lastGyroResult = gyroResult;
                        log("[PHYSICAL_GYRO_CAL] " + parser.GyroCalibrationSummary);
                    }
                    uint deviceClock=device.Kind==NintendoInputKind.Pro2Usb && report.Length>=47
                        ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(report.AsSpan(43,4)) : report[1];
                    if(previousRaw!=null)
                    {
                        if(report.AsSpan().SequenceEqual(previousRaw)) repeatedRaw++;
                        if(deviceClock==previousDeviceClock) repeatedClock++; else clockChanges++;
                    }
                    previousRaw=report; previousDeviceClock=deviceClock;
                    total++; state.SourceTimestampTicks=now; state.RawNotificationSequence=(ulong)total; state.Updates=(uint)total;
                    double gap=lastTicks==0?0:Stopwatch.GetElapsedTime(lastTicks,now).TotalMilliseconds;
                    lastTicks=now; latest=state; stamps.Enqueue((now,gap));
                    while(stamps.Count>1 && Stopwatch.GetElapsedTime(stamps.Peek().Tick,now).TotalSeconds>5) stamps.Dequeue();
                    if(states.Count>=64) { states.Dequeue(); drops++; } states.Enqueue(state);
                }
                inputSignal.Notify();
                if(lastMetric==0) lastMetric=now;
                if(Stopwatch.GetElapsedTime(lastMetric,now).TotalSeconds>=5)
                { lastMetric=now; log("[PHYSICAL_INPUT_WINDOW] "+MetricsSummary); }
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        catch(Exception e)
        { status="输入断开："+e.Message; log("[PHYSICAL_INPUT_DISCONNECTED] "+device.Kind+" "+e); lock(replyGate) reply?.TrySetException(e); }
        finally { running=false; initialized=false; outputs.Writer.TryComplete(); mcu.Writer.TryComplete(); }
    }
    internal bool ShouldWaitForPhysicalInput()
    {
        lock (gate) return running && (nfcBusy || lastTicks != 0 && Stopwatch.GetElapsedTime(lastTicks).TotalSeconds < 2);
    }

    public PhysicalInputSnapshot Snapshot()
    {
        // Do not sort a five-second HID window under the input producer's lock.
        (long Tick,double Gap)[] samples;
        PhysicalInputSnapshot result;
        lock(gate)
        {
            long now=Stopwatch.GetTimestamp();
            samples=stamps.ToArray();
            double seconds=samples.Length>1?Stopwatch.GetElapsedTime(samples[0].Tick,samples[^1].Tick).TotalSeconds:0;
            double age=lastTicks==0?double.PositiveInfinity:Stopwatch.GetElapsedTime(lastTicks,now).TotalMilliseconds;
            double hz=seconds>0 && age<1000?(samples.Length-1)/seconds:0;
            result = new(running,status,hz,age,total,rejected,drops,0,0,0,parser.Calibration,device.PhysicalId,nfcStatus);
        }
        if(samples.Length < 2) return result;
        double[] gaps = new double[samples.Length - 1];
        for (int i=0; i<gaps.Length; i++) gaps[i]=samples[i+1].Gap;
        Array.Sort(gaps);
        double P(double n)=>gaps[(int)Math.Ceiling(gaps.Length*n)-1];
        return result with { GapP50=P(.5), GapP95=P(.95), GapMax=gaps[^1] };
    }
    private string Format(PhysicalInputSnapshot s)=>FormattableString.Invariant($"kind={device.Kind} parsed_hz={s.Hz:F2} input_reports={s.Reports} non_input_reports={s.RejectedReports} gap_p50_ms={s.GapP50:F2} gap_p95_ms={s.GapP95:F2} gap_max_ms={s.GapMax:F2} queue_drops={s.QueueDrops} age_ms={s.AgeMs:F1} calibration={s.Calibration} count_scope=physical_reports_only imu_samples_not_button_reports=true nfc={s.NfcStatus} adjacent_identical_raw={Interlocked.Read(ref repeatedRaw)} adjacent_identical_device_clock={Interlocked.Read(ref repeatedClock)} device_clock_changes={Interlocked.Read(ref clockChanges)} output_writes={Interlocked.Read(ref outputWrites)} output_superseded={Interlocked.Read(ref outputSuperseded)} output_failures={Interlocked.Read(ref outputFailures)} pro1_to_pro2_frequency_mapping=pro2_log96 pro2_to_pro1_frequency_mapping=log96_inverse native_pro1_unity=byte_passthrough");
    public bool TryGetLatest(out GamepadState state,out TimeSpan age)
    { lock(gate) { state=latest.Clone(); age=lastTicks==0?TimeSpan.MaxValue:Stopwatch.GetElapsedTime(lastTicks); return IsRunning&&total>0; } }
    public bool TryGetNextFresh(out GamepadState state,out TimeSpan age)
    { lock(gate) { if(IsRunning&&states.TryDequeue(out var next)) { state=next; age=Stopwatch.GetElapsedTime(next.SourceTimestampTicks); return true; } state=GamepadState.Neutral(); age=TimeSpan.MaxValue; return false; } }
    public bool TryGetNewest(out GamepadState state,out TimeSpan age,out int superseded)
    {
        lock(gate)
        {
            superseded=0;
            if(!IsRunning || !states.TryDequeue(out var next)) { state=GamepadState.Neutral();age=TimeSpan.MaxValue;return false; }
            // Match the BLE route: coalesce analog motion only within one
            // digital state; never cross a short press/release or trigger edge.
            while(states.TryPeek(out var candidate) && candidate.Buttons==next.Buttons &&
                (candidate.L2>0)==(next.L2>0) && (candidate.R2>0)==(next.R2>0))
            { next=states.Dequeue();superseded++; }
            state=next;age=Stopwatch.GetElapsedTime(next.SourceTimestampTicks);
            if(states.Count>0) inputSignal.Notify();
            return true;
        }
    }
    public int PrepareForConsumerSession() { lock(gate) { int count=states.Count; states.Clear(); return count; } }
    public async Task<bool> WaitForInputAsync(TimeSpan timeout,CancellationToken token)=>await inputSignal.WaitAsync(timeout,token);
    public bool TryWriteOutputReport(ReadOnlySpan<byte> report,out string error)=>TryWriteOutputPacket(new(report.ToArray(),"physical-bridge",true,null,PreserveNativePayload:true),out error);
    public bool TryWriteOutputPacket(Pro2OutputPacket packet,out string error)
    {
        error="";
        if(!IsOutputReady) { error=nfcBusy?"NFC 正在读取，震动暂停":running?"震动输出未就绪，请重新连接手柄":"实体输入未连接"; return false; }
        if(packet.Report.Length!=64||packet.Report[0]!=2) { error="不支持的震动报告格式"; return false; }
        if(!device.IsPro1 && Pro2NativeRumbleEncoder.IsEmptyPro1Update(packet)) return true;
        // The writer is bounded; record locally discarded feedback explicitly.
        lock(feedbackGate)
        {
            if(!IsOutputReady) { error="震动输出未就绪"; return false; }
            while(outputs.Reader.Count>=7 && outputs.Reader.TryRead(out _)) Interlocked.Increment(ref outputSuperseded);
            hasFeedback=true;
            if(outputs.Writer.TryWrite(new(packet,feedbackRevision))) return true;
            error="震动输出已关闭，请重新连接手柄";
            return false;
        }
    }

    private byte[] PhysicalStopReport()
    {
        byte seq=NextSequence();
        if(device.IsPro1) return [0x10,seq,..Pro1PhysicalRumble.Neutral];
        byte[] report=Pro2OutputPacketMapper.BuildOrdinaryPacket(0,0,"physical-stop").Report;
        report[1]=report[17]=(byte)(0x50|seq);
        return report;
    }

    // A per-write timeout cancels the HID transport's linked token, not the
    // lifetime of this source. Never retry an effect that might have played.
    private static bool TransientWriteError(Exception e,CancellationToken lifetimeToken) =>
        !lifetimeToken.IsCancellationRequested && e is IOException or TimeoutException or OperationCanceledException;

    private async Task TryNeutralAfterFailureAsync(CancellationToken token)
    {
        if(!IsOutputReady) return;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromMilliseconds(100));
        try
        {
            await transport!.WriteAsync(PhysicalStopReport(),stop.Token).ConfigureAwait(false);
            Interlocked.Increment(ref outputWrites);
            log("[PHYSICAL_OUTPUT_STOP] after_write_failure=true result=sent");
        }
        catch(Exception e) when(TransientWriteError(e,token))
        {
            Interlocked.Increment(ref outputFailures);
            log("[PHYSICAL_OUTPUT_STOP] after_write_failure=true result=failed retry=false error="+e.GetType().Name);
        }
    }

    private async Task OutputLoopAsync(CancellationToken token)
    {
        const string warning="输入已连接，震动写入失败，等待下一条反馈";
        int failures=0;
        string connectedStatus=status;
        try
        {
            await foreach(var pending in outputs.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if(nfcBusy) continue;
                await physicalOutputGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                if(!IsOutputReady) continue;
                RumbleGainProfile gain;
                lock(feedbackGate)
                {
                    // A slow write can leave seconds-old effects in the queue.
                    // Recover from fresh input only, retaining an explicit stop.
                    if(pending.Revision!=feedbackRevision || (failures>0 && (outputs.Reader.Count!=0 ||
                        (pending.Packet.Active && Stopwatch.GetElapsedTime(pending.EnqueuedAt).TotalMilliseconds>30))))
                    { Interlocked.Increment(ref outputSuperseded); continue; }
                    gain=rumbleGain;
                }
                var packet=pending.Packet;
                byte[] report;
                if(device.IsPro1)
                {
                    byte[] tones;
                    try { tones=packet.NativePro1Rumble is {Length:8} native?Pro1PhysicalRumble.ScaleNative(native,gain,packet.Report):Pro1PhysicalRumble.FromPro2(packet.Report,gain); }
                    catch(NotSupportedException e)
                    {
                        Interlocked.Increment(ref outputFailures);
                        log("[PHYSICAL_OUTPUT_REJECTED] "+e.Message+" action=neutral next_packets=continue");
                        tones=Pro1PhysicalRumble.Neutral;
                    }
                    report=new byte[10]; report[0]=0x10; report[1]=NextSequence(); tones.CopyTo(report,2);
                }
                else
                {
                    report=new byte[64];
                    byte packetSequence=packet.PreserveNativePayload?(byte)0:NextSequence();
                    if(!Pro2NativeRumbleEncoder.TryEncodeUsb(packet,report,packetSequence,gain,out string error))
                    {
                        Interlocked.Increment(ref outputFailures);
                        log("[PHYSICAL_OUTPUT_REJECTED] "+error+" action=neutral");
                        // Match BLE's safety behavior when a scaled payload is opaque.
                        report.AsSpan().Clear();
                        Pro2NativeRumbleEncoder.Neutralize(packet.Report).CopyTo(report,0);
                        report[0]=0x02;
                    }
                }
                try
                {
                    await transport!.WriteAsync(report,token).ConfigureAwait(false);
                    Interlocked.Increment(ref outputWrites);
                    if(failures>0)
                    {
                        Interlocked.CompareExchange(ref status,connectedStatus,warning);
                        log($"[PHYSICAL_OUTPUT_RECOVERED] kind={device.Kind} failures={failures} source={packet.Source}");
                        failures=0;
                    }
                }
                catch(Exception e) when(TransientWriteError(e,token))
                {
                    Interlocked.Increment(ref outputFailures);
                    failures++;
                    if(failures==1 || failures%20==0)
                        log($"[PHYSICAL_OUTPUT_ERROR] kind={device.Kind} source={packet.Source} consecutive={failures} next_packets=continue error={e.GetType().Name} {e.Message}");
                    if(failures==1)
                    {
                        Interlocked.CompareExchange(ref status,warning,connectedStatus);
                        await TryNeutralAfterFailureAsync(token).ConfigureAwait(false);
                    }
                }
                }
                finally { physicalOutputGate.Release(); }
                // Keep the input loop and NFC responsive even if every HID
                // write fails immediately. No feedback means no further I/O.
                if(failures>1) await Task.Delay(100,token).ConfigureAwait(false);
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        catch(Exception e)
        {
            Interlocked.Increment(ref outputFailures);
            log("[PHYSICAL_OUTPUT_ERROR] next_packets=disabled "+e);
            if(running && Volatile.Read(ref disposeStarted)==0) status="输入已连接，震动输出已停止，请重新连接手柄";
        }
        finally { outputs.Writer.TryComplete(); }
    }
    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposeStarted,1)!=0) { await disposeComplete.Task; return; }
        try
        {
        if(!ownsDevice) return;
        if(initialized && !nfcBusy && transport!=null)
            try
            {
                using var stop=new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await physicalOutputGate.WaitAsync(stop.Token);
                try
                {
                    await transport.WriteAsync(PhysicalStopReport(),stop.Token);
                }
                finally { physicalOutputGate.Release(); }
            }
            catch(Exception e) { log("[PHYSICAL_STOP] "+e.Message); }
        running=false; initialized=false; status="已断开 · "+device.Kind;
        lock(gate) { parser.CancelStickCalibration(); parser.CancelGyroCalibration(); }
        lifetime.Cancel(); outputs.Writer.TryComplete();
        if(nfcBusy)
        {
            if(await nfcGate.WaitAsync(TimeSpan.FromSeconds(3))) nfcGate.Release();
        }
        if(transport!=null) await transport.DisposeAsync();
        foreach(var task in new[]{readTask,outputTask}) if(task!=null) try { await task; } catch(OperationCanceledException) { }
        usbCommands?.Dispose(); usbCommands=null;
        Owners.TryRemove(device.PhysicalId,out _); ownsDevice=false;
        log("[PHYSICAL_INPUT_CLOSED] id=\""+device.PhysicalId+"\" resource_ownership=released");
        }
        finally
        {
            if(ownsDevice) { Owners.TryRemove(device.PhysicalId,out _); ownsDevice=false; }
            disposeComplete.TrySetResult();
        }
    }
}
