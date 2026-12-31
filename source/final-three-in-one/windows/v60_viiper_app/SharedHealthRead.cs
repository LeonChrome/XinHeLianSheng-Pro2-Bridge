using System.Diagnostics;

namespace Y700Switch2V60Viiper;

// Group only read-only health polls. A slot leaving the game cancels its own wait,
// not the bounded process shared with other slots. Never cache repair decisions.
internal sealed class SharedHealthRead<T>(Func<Task<T>> read)
{
    private readonly object gate = new();
    private Task<T>? latest;
    private long started;

    public Task<T> GetAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (latest == null || latest.IsFaulted || latest.IsCanceled ||
                (latest.IsCompleted && Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(1)))
            {
                started = Stopwatch.GetTimestamp();
                latest = Task.Run(read);
            }
            return latest.WaitAsync(token);
        }
    }

    public void Invalidate() { lock (gate) latest = null; }
}
