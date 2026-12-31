using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Y700Switch2V60Viiper;

// No glob deletes. Only the files of verified, inactive legacy packages and
// generated session logs are eligible. Do not traverse links or unknown trees.
internal sealed class HistoryStorage
{
    internal sealed record Item(string Path, long Bytes, long Modified, string Digest = "")
    {
        public bool IsLog => Digest.Length == 0;
    }
    internal sealed record PreviewResult(Item[] Items)
    {
        public long Bytes => Items.Sum(i => i.Bytes);
        public string Summary => $"旧版运行目录 {Items.Count(i => !i.IsLog)} 个，过期日志 {Items.Count(i => i.IsLog)} 个，合计 {Bytes / 1048576d:N1} MiB。";
    }
    internal sealed record Result(int Deleted, int Skipped, long Bytes)
    {
        public string Summary => $"已清理 {Deleted} 项，释放 {Bytes / 1048576d:N1} MiB。" +
            (Skipped == 0 ? "" : $" 跳过 {Skipped} 项，文件已变化或正在使用。");
    }

    private static readonly Regex LogName = new(
        @"\A(?:manager_\d{8}_\d{6}_[a-f0-9]{8}(?:\.recent)?|viiper_server_\d{8}_\d{6}_api\d+_usb\d+|startup_\d{8}_\d{6}_\d{3}_\d+|startup_guard_\d{8}_\d{6})\.log\z");
    private readonly string root, logs, current, recent;
    internal HistoryStorage(string currentLog)
    {
        current = Path.GetFullPath(currentLog);
        recent = Path.ChangeExtension(current, ".recent.log");
        logs = Path.GetDirectoryName(current)!;
        root = Path.GetDirectoryName(logs)!;
        if (Path.GetFileName(logs) != "v6_logs" || Path.GetFileName(root) != "PRO2WirelessReceiverControlBoard")
            throw new ArgumentException("非助手日志目录。");
    }

    private static bool Safe(string path) =>
        (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) == 0;
    private static bool FileError(Exception error) => error is IOException or UnauthorizedAccessException;
    private IEnumerable<Item> ExpiredLogs()
    {
        if (!Directory.Exists(logs) || !Safe(root) || !Safe(logs)) yield break;
        var now = DateTime.UtcNow;
        long retained = 0;
        foreach (var file in new DirectoryInfo(logs).EnumerateFiles("*.log")
            .Where(f => LogName.IsMatch(f.Name) && (f.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(f => f.LastWriteTimeUtc))
        {
            var age = now - file.LastWriteTimeUtc;
            if (age < TimeSpan.FromDays(1) ||
                file.FullName.Equals(current, StringComparison.OrdinalIgnoreCase) ||
                file.FullName.Equals(recent, StringComparison.OrdinalIgnoreCase) ||
                (age < TimeSpan.FromDays(30) && retained + file.Length <= 128L * 1024 * 1024))
            {
                retained += file.Length;
                continue;
            }
            yield return new(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        }
    }

    private IEnumerable<string> CacheCandidates()
    {
        if (!Directory.Exists(root) || !Safe(root)) yield break;
        var app = Path.Combine(root, "app");
        if (Directory.Exists(app) && Safe(app))
            foreach (var path in Directory.EnumerateDirectories(app))
                if (Regex.IsMatch(Path.GetFileName(path), @"\A(?:2\.9\.0|3\.[0-2](?:\.\d+)?|3\.3\.0)-[0-9a-f]{16}\z"))
                    yield return path;

        var embedded = Path.Combine(root, "embedded");
        if (!Directory.Exists(embedded) || !Safe(embedded)) yield break;
        const string prefix = "pro2-assistant-v";
        var versioned = new List<(string Path, Version Version)>();
        foreach (var path in Directory.EnumerateDirectories(embedded))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith(prefix, StringComparison.Ordinal) &&
                Version.TryParse(name[prefix.Length..], out var version) &&
                version < Version.Parse(SystemBluetoothDiagnostics.CurrentAppVersion))
                versioned.Add((path, version));
        }
        foreach (var item in versioned.OrderByDescending(v => v.Version).Skip(2)) yield return item.Path;
    }

    private static Item? Inspect(string path, List<string> files, List<string> folders)
    {
        long size = 0;
        void Visit(string directory, int depth)
        {
            if (depth > 4 || folders.Count > 50 || !Safe(directory)) throw new IOException();
            folders.Add(directory);
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (!Safe(entry)) throw new IOException();
                if (Directory.Exists(entry)) Visit(entry, depth + 1);
                else
                {
                    size += new FileInfo(entry).Length;
                    if (files.Count >= 512 || size > 320L * 1024 * 1024) throw new IOException();
                    files.Add(entry);
                }
            }
        }
        Visit(path, 0);
        if (files.Count is not (2 or 472 or 473 or 474)) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in files.OrderBy(f => Path.GetRelativePath(path, f).Replace('\\','/'), StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(path, file).Replace('\\', '/') + "\0"));
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
            hash.AppendData(SHA256.HashData(stream));
        }
        string digest = Convert.ToHexString(hash.GetHashAndReset());
        return KnownRuntimeDigests.Matches(digest)
            ? new(path, size, Directory.GetLastWriteTimeUtc(path).Ticks, digest) : null;
    }

    internal PreviewResult Preview(bool includeLogs = true)
    {
        var items = new List<Item>();
        foreach (string path in CacheCandidates())
        {
            try { if (Inspect(path, [], []) is { } item) items.Add(item); }
            catch (Exception error) when (FileError(error)) { /* Skip busy or inaccessible caches. */ }
        }
        if (includeLogs) items.AddRange(ExpiredLogs());
        return new(items.ToArray());
    }

    internal Result RotateLogs() => Clean(new(ExpiredLogs().ToArray()));

    internal Result Clean(PreviewResult preview)
    {
        if (preview.Items.Length == 0) return new(0, 0, 0);
        var logsNow = preview.Items.Any(i => i.IsLog) ? ExpiredLogs().ToHashSet() : [];
        var candidates = preview.Items.Any(i => !i.IsLog) ? CacheCandidates().ToHashSet() : [];
        int count = 0;
        long bytes = 0;
        foreach (var item in preview.Items)
        {
            try
            {
                string path = item.Path;
                if (item.IsLog)
                {
                    if (!logsNow.Contains(item) || !Safe(root) || !Safe(logs) || !Safe(path)) continue;
                    using (var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                        if (held.Length != item.Bytes || File.GetLastWriteTimeUtc(path).Ticks != item.Modified) continue;
                    File.Delete(path);
                }
                else
                {
                    if (!candidates.Contains(path) || !Safe(root) || !Safe(Path.GetDirectoryName(path)!)) continue;
                    var files = new List<string>();
                    var folders = new List<string>();
                    if (Inspect(path, files, folders) != item) continue;
                    foreach (string file in files) File.Delete(file);
                    foreach (string dir in folders.AsEnumerable().Reverse()) Directory.Delete(dir, recursive: false);
                }
                count++;
                bytes += item.Bytes;
            }
            catch (Exception error) when (FileError(error)) { /* Never escalate or force deletion. */ }
        }
        return new(count, preview.Items.Length - count, bytes);
    }
}
