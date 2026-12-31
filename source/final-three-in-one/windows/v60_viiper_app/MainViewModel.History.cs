using System.IO;

namespace Y700Switch2V60Viiper;

public sealed partial class MainViewModel
{
    private bool historyBusy;
    private async Task RotateHistoryAsync()
    {
        if (previewOnly || shuttingDown || historyBusy) return;
        historyBusy = true;
        try
        {
            var result = await Task.Run(() => new HistoryStorage(sessionLog.FilePath).RotateLogs());
            if (!shuttingDown && result.Deleted > 0)
                AppendLog($"[LOG_RETENTION] deleted={result.Deleted} bytes={result.Bytes} skipped={result.Skipped}");
        }
        catch (Exception ex)
        {
            if (!shuttingDown) AppendLog("[LOG_RETENTION] skipped=" + ex.GetType().Name);
        }
        finally { historyBusy = false; }
    }

    internal async Task CleanHistoryAsync(Func<string, bool> confirm, Action<string> notify)
    {
        if (previewOnly || shuttingDown || !CanManageRuntime) return;
        if (historyBusy) { notify("正在整理日志，请稍后重试。"); return; }
        historyBusy = true;
        try
        {
            var history = new HistoryStorage(sessionLog.FilePath);
            var preview = await Task.Run(() => history.Preview());
            if (shuttingDown) return;
            if (preview.Items.Length == 0) { notify("没有可安全清理的旧版缓存或过期日志。"); return; }
            if (!CanManageRuntime || !confirm(preview.Summary) || !CanManageRuntime || shuttingDown) return;
            var result = await Task.Run(() => history.Clean(preview));
            if (!shuttingDown) notify(result.Summary);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!shuttingDown) notify("无法清理部分文件。请关闭旧版助手后重试。");
        }
        finally { historyBusy = false; }
    }
}
