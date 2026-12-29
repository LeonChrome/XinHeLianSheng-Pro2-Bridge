using System.Diagnostics;

namespace Y700Switch2V60Viiper;

// A system resume is not permission to restart a radio. Only delay new
// connections while Windows brings its existing Bluetooth interfaces back.
public sealed class BleHostResumeGate
{
    private readonly Func<long> now;
    private long readyAt;
    private int suspended;
    private CancellationTokenSource watcherEpoch = new();
    public BleHostResumeGate(Func<long>? timestamp=null)=>now=timestamp??Stopwatch.GetTimestamp;
    public void Suspend()
    {
        Volatile.Write(ref suspended,1);
        InvalidateWatchers();
    }
    public void Resume()
    {
        Interlocked.Exchange(ref readyAt,now()+3*Stopwatch.Frequency);
        Volatile.Write(ref suspended,0);
        // Modern Standby may deliver resume without a preceding suspend.
        InvalidateWatchers();
    }
    private void InvalidateWatchers()
    {
        var previous = Interlocked.Exchange(ref watcherEpoch, new CancellationTokenSource());
        previous.Cancel();
        previous.Dispose();
    }

    // A watcher created before suspend can stay silent without a Stopped event.
    // Join its cleanup before opening the replacement. Never turn cancellation
    // or an advertisement from an earlier power cycle into a connection.
    public async Task<Pro2WakeAdvertisement?> ListenAsync(
        Func<CancellationToken, Task<Pro2WakeAdvertisement?>> listen, CancellationToken token)
    {
        while (true)
        {
            await WaitAsync(token);
            var epoch = Volatile.Read(ref watcherEpoch);
            CancellationToken tick;
            try { tick = epoch.Token; }
            catch (ObjectDisposedException) { continue; }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, tick);
            if (Remaining != TimeSpan.Zero || tick.IsCancellationRequested) continue;
            try
            {
                var observed = await listen(linked.Token);
                token.ThrowIfCancellationRequested();
                if (!tick.IsCancellationRequested && ReferenceEquals(epoch, Volatile.Read(ref watcherEpoch)))
                    return observed;
            }
            catch (OperationCanceledException) when (tick.IsCancellationRequested && !token.IsCancellationRequested) { }
        }
    }
    public TimeSpan Remaining=>Volatile.Read(ref suspended)!=0?Timeout.InfiniteTimeSpan:
        TimeSpan.FromSeconds(Math.Max(0,Interlocked.Read(ref readyAt)-now())/(double)Stopwatch.Frequency);
    public async Task WaitAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        while(Remaining is var delay&&delay!=TimeSpan.Zero)
            await Task.Delay(delay==Timeout.InfiniteTimeSpan?TimeSpan.FromMilliseconds(250):
                TimeSpan.FromMilliseconds(Math.Min(250,delay.TotalMilliseconds)),token);
    }
}
