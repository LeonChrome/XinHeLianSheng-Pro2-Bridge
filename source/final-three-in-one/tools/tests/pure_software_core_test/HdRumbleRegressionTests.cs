using System.Text.Json;
using Y700Switch2V60Viiper;

internal static class HdRumbleRegressionTests
{
    static ulong Frame(int f0,int a0,int f1,int a1) =>
        (ulong)(uint)f0 | ((ulong)(uint)a0<<10) | ((ulong)(uint)f1<<20) | ((ulong)(uint)a1<<30);
    static ulong Read(byte[] data,int offset)
    {
        ulong value=0;
        for(int i=0;i<5;i++) value|=(ulong)data[offset+i]<<(8*i);
        return value;
    }
    static void Write(byte[] data,int offset,ulong value)
    {
        for(int i=0;i<5;i++) data[offset+i]=(byte)(value>>(8*i));
    }
    public static void Run(Action<bool,string> check)
    {
        var legacy=JsonSerializer.Deserialize<RumbleTuning>("""{"Master":81,"Left":0,"Right":155}""")!;
        check(legacy.Gain()==new RumbleGainProfile(.81,0,1.55),"legacy banks inherit neutral HD parameters");
        var bad=new RumbleTuning { LeftLow=-1,LeftBoost=200,RightHigh=900,RightSoften=-9 }.Normalize();
        check(bad is {LeftLow:0,LeftBoost:100,RightHigh:200,RightSoften:0},"bound HD settings");
        var vm=new MainViewModel(previewOnly:true);
        try
        {
            int index=0;
            foreach(var opt in Pro2SlotModes.Options) vm.Pro2Slots[index++].SelectedMode=opt.Mode;
            index=0;
            foreach(var opt in Pro2SlotModes.Options)
            {
                vm.RumblePicker.Mode=opt.Mode;
                check(vm.RumblePicker.Edit(PresetAction.Copy,"细节"),"independent HD preset");
                vm.LeftLow=107+index; vm.RightHigh=27+index; vm.LeftBoost=55; vm.RightSoften=61;
                var active=vm.Pro2Slots[index].InputSource.RumbleProfile;
                check(active.LeftDetail.Low==(107+index)/100d && active.RightDetail.High==(27+index)/100d &&
                    active.LeftDetail.Boost==.55 && active.RightDetail.Soften==.61,"slot receives all HD values");
                vm.RumblePicker.Current="默认";
                check(!vm.HasHdTuning && vm.Pro2Slots[index].InputSource.RumbleProfile.IsUnity,"defaults reset live slot");
                vm.RumblePicker.Current="细节";
                check(vm.HasHdTuning && vm.LeftLow==107+index && vm.RightHigh==27+index,"preset recall");
                index++;
            }
            var field=typeof(MainViewModel).GetField("userSettings",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!;
            var snapshot=JsonSerializer.Serialize((V60UserSettings)field.GetValue(vm)!);
            var restored=JsonSerializer.Deserialize<V60UserSettings>(snapshot)!;
            restored.InitializePresets();
            check(restored.RumblePresets.Count==4 && restored.RumblePresets.Values.All(b=>b.Current.Value.RightSoften==61)
                && restored.RumblePresets.Values.Select(b=>b.Current.Value.LeftLow).Distinct().Count()==4,"four banks round trip");
        }
        finally { vm.ShutdownAsync().GetAwaiter().GetResult(); }

        for(int i=0;i<=1023;i++)
            check(Pro2RumbleFrequencyPolicy.FromEstimatedHz(Pro2RumbleFrequencyPolicy.ToHz((ushort)i))==i,"log96 pitch round trip");
        var detail=new HdRumbleSide(1,1,1,1);
        double last=-1;
        for(int i=0;i<=1023;i++)
        {
            var tone=detail.Shape(i/1023d,0,1);
            check(tone.High==0 && tone.Low>=last && tone.Low<=1,"monotonic and no crosstalk");
            if(i==0) check(tone.Low==0,"no spontaneous vibration");
            if(i==50) check(tone.Low>i/1023d,"lifts soft effects");
            if(i==450) check(tone.Low<i/1023d,"softens ordinary peaks");
            last=tone.Low;
        }
        var hot=detail.Shape(1,1,3);
        check(hot.Low==hot.High && hot.Low+hot.High<=.981,"blend keeps ratio and headroom");
        var trims=new RumbleGainProfile(leftDetail:new(0,1),rightDetail:new(1,0));
        var input=new byte[64]; input[0]=2;
        for(int count=1;count<=3;count++)
        {
            input[1]=input[17]=(byte)(((count+4)<<4)|9);
            for(int i=0;i<count;i++)
            {
                Write(input,2+i*5,Frame(385,110+i,481,180+i));
                Write(input,18+i*5,Frame(481,180+i,385,110+i));
            }
            var wire=new byte[33]; var usb=new byte[64];
            check(Pro2NativeRumbleEncoder.TryEncode(input,wire,RumbleGainProfile.Unity,out _,out _) &&
                input.AsSpan(1,32).SequenceEqual(wire.AsSpan(1)),"native 100% bytes untouched");
            check(Pro2NativeRumbleEncoder.TryEncode(input,wire,trims,out _,out _) &&
                Pro2NativeRumbleEncoder.TryEncodeUsb(new(input,"test",true,null,true),usb,0,trims,out _) &&
                usb.AsSpan(1,32).SequenceEqual(wire.AsSpan(1)),"BLE/USB same blocks");
            for(int i=0;i<count;i++)
                check(Read(wire,2+i*5)==Frame(385,0,481,180+i) && Read(wire,18+i*5)==Frame(481,0,385,110+i),
                    "all subframes use correct pitch order, independently on both motors");
        }
        foreach(var effect in Enum.GetValues<HdTrial>())
        {
            int length=HdRumbleTrial.DurationMs(effect);
            check(!HdRumbleTrial.Frame(effect,0).Active && !HdRumbleTrial.Frame(effect,length).Active,"bounded trial");
            var test=HdRumbleTrial.Frame(effect,length*.5);
            var wire=new byte[33];
            check(Pro2BleRumblePacketEncoder.TryEncodeRaw02(test.Report,6,wire,out bool active,out _) && active,"test uses real encoder");
            if(effect==HdTrial.Sweep) continue;
            bool left=effect is HdTrial.LeftLow or HdTrial.LeftHigh;
            bool low=effect is HdTrial.LeftLow or HdTrial.RightLow;
            ulong hit=Read(wire,left?2:18),silent=Read(wire,left?18:2);
            check((hit&1023)==481 && ((hit>>20)&1023)==385 && (((hit>>30)&1023)>0)==low &&
                (((hit>>10)&1023)>0)!=low && silent==Frame(481,0,385,0),"test only stimulates named grip and band");
            var one=Pro1PhysicalRumble.FromPro2(test.Report,RumbleGainProfile.Unity);
            var tones=Switch1RumbleConverter.Decode(one.AsSpan(left?0:4,4));
            check(low ? tones.LowHz==160 && tones.LowAmplitude>0 && tones.HighAmplitude==0 :
                tones.HighHz==320 && tones.HighAmplitude>0 && tones.LowAmplitude==0,"Pro1 trial inverse pitch and amplitude");
        }
        int previous=0;
        for(int ms=30;ms<1790;ms+=15)
        {
            var frame=HdRumbleTrial.Frame(HdTrial.Sweep,ms);
            ulong bits=Read(frame.Report,2);
            int pitch=(int)((((bits>>10)&1023)>0 ? bits : bits>>20)&1023);
            check(pitch>=previous && bits==Read(frame.Report,18),"sweep rises on both sides");
            previous=pitch;
        }
        Task.Run(async () =>
        {
            using var cts=new CancellationTokenSource();
            var sink=new TrialSink(cts);
            bool cancelled=false;
            try { await HdRumbleTrial.PlayAsync(sink,HdTrial.Sweep,()=>true,cts.Token); }
            catch(OperationCanceledException) { cancelled=true; }
            check(cancelled && sink.Stops==1 && sink.Count==4,"cancellation always enqueues stop on original sink");
        }).GetAwaiter().GetResult();
    }
    private sealed class TrialSink(CancellationTokenSource cts):IGamepadOutputSink
    {
        public bool IsOutputReady=>true;
        public int Count,Stops;
        public bool TryWriteOutputReport(ReadOnlySpan<byte> bytes,out string error)=>throw new NotSupportedException();
        public bool TryWriteOutputPacket(Pro2OutputPacket packet,out string error)
        {
            error="";
            if(++Count==3) cts.Cancel();
            if(packet.Source=="hd-trial-stop" && !packet.Active) Stops++;
            return true;
        }
    }
}
