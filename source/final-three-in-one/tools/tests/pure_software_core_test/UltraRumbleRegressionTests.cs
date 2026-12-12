using System.Buffers.Binary;
using System.Threading.Channels;
using Y700Switch2V60Viiper;

internal static class UltraRumbleRegressionTests
{
    private const ulong AmplitudeMask=(1023ul<<10)|(1023ul<<30);
    private static ulong Read(byte[] report,int offset)
    {
        ulong result=0;
        for(int i=0;i<5;i++)result|=(ulong)report[offset+i]<<(8*i);
        return result;
    }
    public static void Run(Action<bool,string> check)
    {
        var unity=RumbleGainProfile.Unity;
        var leftOnly=new RumbleGainProfile(right:0);
        var rightOnly=new RumbleGainProfile(left:0);
        var bounded=new RumbleGainProfile(2,-5,9);
        check(unity.IsUnity && bounded.EffectiveLeft==0 && bounded.EffectiveRight==3,"motor gain limits apply after master trim");
        check(new RumbleGainProfile(double.NaN,double.PositiveInfinity,double.NegativeInfinity).IsUnity,
            "nonfinite values cannot become motor gain");
        var fixture=new byte[64];
        new Random(1970).NextBytes(fixture);
        fixture[0]=2; fixture[1]=0x7a; fixture[17]=0x62;
        var source=new Pro2OutputPacket(fixture,"ns2pro-hd",true,null,PreserveNativePayload:true);
        var ble=new byte[33]; var usb=new byte[64];
        for(int percent=0;percent<=100;percent++)
        {
            var gain=new RumbleGainProfile(.91,percent/100d,(100-percent)/100d);
            check(Pro2NativeRumbleEncoder.TryEncode(fixture,ble,gain,out _,out _) &&
                Pro2NativeRumbleEncoder.TryEncodeUsb(source,usb,1,gain,out _),"asymmetric native USB and BLE accepted");
            check(ble.AsSpan(1).SequenceEqual(usb.AsSpan(1,32)) && usb.AsSpan(33).SequenceEqual(fixture.AsSpan(33)) &&
                usb[1]==0x7a && usb[17]==0x62,"transport-independent grip trimming preserves headers and tail");
            foreach(int side in new[]{0,1})
            for(int frame=0;frame<3;frame++)
            {
                int offset=2+side*16+frame*5;
                ulong before=Read(fixture,offset), after=Read(usb,offset);
                if(side==1 && frame==2) {check(before==after,"inactive subframe untouched");continue;}
                check((before&~AmplitudeMask)==(after&~AmplitudeMask),"stereo trimming leaves pitch unchanged");
                foreach(int shift in new[]{10,30})
                {
                    double scalar=side==0 ? .91*(percent/100d) : .91*((100-percent)/100d);
                    int wanted=(int)Math.Round(((before>>shift)&1023)*scalar,MidpointRounding.AwayFromZero);
                    check((int)((after>>shift)&1023)==wanted,"each active tone uses its own grip and exactly one rounding");
                }
            }
        }
        var queue=new Pro2RumbleOutputQueue();
        check(queue.TryEnqueueNative(fixture,rightOnly,11,out byte[] packet,out _) &&
            packet.AsSpan(17,16).SequenceEqual(fixture.AsSpan(17,16)) &&
            Enumerable.Range(0,3).All(i=>(Read(packet,2+5*i)&AmplitudeMask)==0),"BLE native queue preserves only the selected grip");
        fixture[1]=0x82;
        check(Pro2NativeRumbleEncoder.TryEncode(fixture,ble,rightOnly,out _,out _) && ble[1]==0x52 &&
            ble.AsSpan(17).SequenceEqual(fixture.AsSpan(17,16)),"opaque left block can be muted without damaging its peer");
        check(Pro2NativeRumbleEncoder.TryEncode(fixture,ble,leftOnly,out _,out _) &&
            ble.AsSpan(1,16).SequenceEqual(fixture.AsSpan(1,16)),"opaque unity side remains untouched");
        check(!Pro2NativeRumbleEncoder.TryEncode(fixture,ble,new RumbleGainProfile(left:.81),out _,out _),
            "unknown nonzero trim is rejected");

        void Converted(Pro2OutputPacket effect)
        {
            foreach(var gain in new[]{leftOnly,rightOnly})
            {
                check(Pro2BleRumblePacketEncoder.TryEncodeRaw02(effect.Report,7,ble,out bool active,out _,gain) &&
                    active && Pro2NativeRumbleEncoder.TryEncodeUsb(effect,usb,7,gain,out _) &&
                    usb.AsSpan(1,32).SequenceEqual(ble.AsSpan(1)),"converted BLE and USB agree on "+effect.Source);
                int mute=gain==leftOnly ? 18 : 2, live=20-mute;
                check((Read(ble,mute)&AmplitudeMask)==0 && (Read(ble,live)&AmplitudeMask)!=0 &&
                    Read(ble,live)==Read(effect.Report,live),"left/right identity preserved for "+effect.Source);
            }
        }
        foreach(var profile in new[]{ViiperDeviceProfile.Xbox,ViiperDeviceProfile.DualSenseLike})
        {
            check(Pro2OutputPacketMapper.TryMapFeedback(profile,[230,120],out var effect,out _),"ordinary local mapping");
            Converted(effect);
        }
        Converted(Pro2OutputPacketMapper.BuildRaw02Packet(160,16000,320,17000,160,7000,320,27000,"dualsense-hd-audio"));
        var xbox=new WirelessControllerProtocol(WirelessPadMode.Xbox);
        check(xbox.TryFeedback([3,3,0,0,100,50,1,0,0],out var xboxPacket,out _,out _),"wireless Xbox output decoded");
        Converted(xboxPacket!);
        var ps5=new WirelessControllerProtocol(WirelessPadMode.Ps5);
        byte[] wireless=new byte[78];
        wireless[0]=0x31; wireless[2]=0x10; wireless[3]=1; wireless[5]=100; wireless[6]=180;
        WirelessControllerProtocol.WriteCrc(wireless,0xa2);
        check(ps5.TryFeedback(wireless,out var ps5Packet,out _,out _),"wireless PS5 output decoded");
        Converted(ps5Packet!);

        byte[] pro1=[0,0xbf,0xc0,0x6f,0,0xbf,0xc0,0x6f,1,0];
        var stream=new Switch1RumbleStream();
        check(stream.TryMap(pro1,out var absolute,out _),"Pro1 absolute output decoded");
        Converted(absolute);
        var silentLeft=Pro1PhysicalRumble.ScaleNative(pro1.AsSpan(0,8),rightOnly,absolute.Report);
        var muted=Switch1RumbleConverter.Decode(silentLeft);
        check(muted.LowAmplitude==0 && muted.HighAmplitude==0 && silentLeft.AsSpan(4).SequenceEqual(pro1.AsSpan(4,4)),
            "physical Pro1 per-grip mute preserves exact unity peer bytes");
        BinaryPrimitives.WriteUInt32LittleEndian(pro1,0x77700000);
        check(stream.TryMap(pro1,out var delta,out _),"Pro1 delta output decoded");
        var resolved=Pro1PhysicalRumble.ScaleNative(pro1.AsSpan(0,8),new RumbleGainProfile(left:.3),delta.Report);
        check((resolved[3]>>6)==1 && Switch1RumbleConverter.Decode(resolved).LowAmplitude>0 &&
            resolved.AsSpan(4).SequenceEqual(pro1.AsSpan(4,4)),"non-unity Pro1 delta uses resolved sample, never scales opcode bits");
        var physical=Pro1PhysicalRumble.FromPro2(ps5Packet!.Report,leftOnly);
        check(Switch1RumbleConverter.Decode(physical).LowAmplitude>0 &&
            Switch1RumbleConverter.Decode(physical.AsSpan(4)).HighAmplitude==0,"converted physical Pro1 grips remain independent");
        var bleSource=new Pro2BleInputSource();
        bleSource.SetRumbleGain(leftOnly);
        check(bleSource.RumbleProfile==leftOnly && bleSource.RumbleGain==1,"BLE stores both controls as one profile");
        bleSource.SetRumbleGain(.73);
        check(bleSource.RumbleProfile==new RumbleGainProfile(.73),"legacy scalar means equal trims");
        bleSource.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Task.Run(()=>CheckPhysicalWriterAsync(check)).GetAwaiter().GetResult();
    }

    private sealed class UsbReplay : INintendoHidTransport, INintendoUsbCommandChannel
    {
        private readonly Channel<byte[]> input=Channel.CreateUnbounded<byte[]>();
        public readonly Channel<byte[]> Output=Channel.CreateUnbounded<byte[]>();
        public async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token)
        {
            var frame=await input.Reader.ReadAsync(token);
            frame.CopyTo(buffer);
            return frame.Length;
        }
        public Task WriteAsync(ReadOnlyMemory<byte> report,CancellationToken token)
        {
            Output.Writer.TryWrite(report.ToArray());
            return Task.CompletedTask;
        }
        public byte[] Send(byte command,byte sub,byte[] data)
        {
            if(command==3 && sub==13)
            {
                var report=new byte[64];
                report[0]=5;
                report[1]=1;
                report[12]=report[15]=8;
                report[13]=report[16]=128;
                report[54]=16;
                for(int i=0;i<3;i++)input.Writer.TryWrite(report);
            }
            return [command,1,0,sub,0,0xf8,0,0];
        }
        public void Dispose(){}
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }

    private static async Task CheckPhysicalWriterAsync(Action<bool,string> check)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var io=new UsbReplay();
        await using var source=new NintendoPhysicalInputSource(new("replay","replay","usb-precision",NintendoInputKind.Pro2Usb,64,64,"test"));
        source.SetRumbleGain(new RumbleGainProfile(left:0));
        await source.ConnectAsync(timeout.Token,io,io);
        var effect=Pro2OutputPacketMapper.BuildOrdinaryPacket(255,255,"xinput");
        check(source.TryWriteOutputPacket(effect,out _),"USB stereo feedback queued");
        byte[] first=await io.Output.Reader.ReadAsync(timeout.Token);
        check((Read(first,2)&AmplitudeMask)==0 && (Read(first,18)&AmplitudeMask)!=0,"real USB writer applies left mute");
        source.SetRumbleGain(new RumbleGainProfile(right:0));
        byte[] neutral=await io.Output.Reader.ReadAsync(timeout.Token);
        check(!Pro2NativeRumbleEncoder.HasEffect(neutral),"live motor change cancels any held feedback");
        check(source.TryWriteOutputPacket(effect,out _),"USB stereo feedback accepted after live change");
        byte[] second=await io.Output.Reader.ReadAsync(timeout.Token);
        check((Read(second,2)&AmplitudeMask)!=0 && (Read(second,18)&AmplitudeMask)==0,"real USB writer applies right mute");
    }
}
