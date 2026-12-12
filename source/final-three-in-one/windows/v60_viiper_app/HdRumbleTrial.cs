using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Y700Switch2V60Viiper;

public enum HdTrial { LeftLow, LeftHigh, RightLow, RightHigh, Sweep }

/// <summary>One short, bounded effect sent through the normal physical writer.
/// Never claim playback success from a queue acknowledgement.</summary>
public static class HdRumbleTrial
{
    public static int DurationMs(HdTrial effect) => effect == HdTrial.Sweep ? 1800 : 540;
    public static Pro2OutputPacket Frame(HdTrial effect, double elapsedMs)
    {
        bool sweep = effect == HdTrial.Sweep;
        bool left = sweep || effect is HdTrial.LeftLow or HdTrial.LeftHigh;
        bool right = sweep || effect is HdTrial.RightLow or HdTrial.RightHigh;
        double t = Math.Clamp(elapsedMs / DurationMs(effect),0,1);
        // Gentle ramps avoid introducing a step at the start or end of a test.
        double ramp = Math.Clamp(Math.Min(t,1-t)*12,0,1);
        ushort amp = (ushort)Math.Round((sweep ? 7500 : 5400 + 12500*t) * ramp);
        double hz = sweep ? 80*Math.Pow(6,t) : effect is HdTrial.LeftLow or HdTrial.RightLow ? 160 : 320;
        bool low = hz < 230;
        ushort f0 = Pro2RumbleFrequencyPolicy.FromEstimatedHz(low ? hz : 160);
        ushort f1 = Pro2RumbleFrequencyPolicy.FromEstimatedHz(low ? 320 : hz);
        return Pro2OutputPacketMapper.BuildRaw02Packet(f0,left && low ? amp : (ushort)0,
            f1,left && !low ? amp : (ushort)0, f0,right && low ? amp : (ushort)0,
            f1,right && !low ? amp : (ushort)0,"hd-trial");
    }

    public static async Task<int> PlayAsync(IGamepadOutputSink sink,HdTrial effect,Func<bool> stillSelected,CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        int sent = 0;
        try
        {
            while (clock.Elapsed.TotalMilliseconds < DurationMs(effect))
            {
                token.ThrowIfCancellationRequested();
                if (!stillSelected() || !sink.IsOutputReady) throw new OperationCanceledException();
                if (!sink.TryWriteOutputPacket(Frame(effect,clock.Elapsed.TotalMilliseconds),out var error))
                    throw new InvalidOperationException(error);
                sent++;
                await Task.Delay(15,token);
            }
        }
        finally
        {
            // Only ever stop the sink captured at the start, even if slot routing changed.
            if (sent>0 && sink.IsOutputReady &&
                !sink.TryWriteOutputPacket(Pro2OutputPacketMapper.BuildOrdinaryPacket(0,0,"hd-trial-stop"),out var error))
                throw new InvalidOperationException("停止指令未入队 "+error);
        }
        return sent;
    }
}
