using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Y700Switch2V60Viiper;

// One cache entry per server binary, independent of the UI version.
public static class EmbeddedViiper
{
    private static readonly object CacheGate = new();
    private static Stream Resource(string suffix) =>
        typeof(EmbeddedViiper).Assembly.GetManifestResourceStream("Embedded.viiper.haptic." + suffix)
        ?? throw new InvalidDataException("缺少内置 VIIPER 组件，请重新下载完整版本。");

    public static string EnsureAvailable(string cache)
    {
        lock (CacheGate) return ExtractVerified(cache);
    }

    private static string ExtractVerified(string cache)
    {
        using var reader = new StreamReader(Resource("sha256"));
        byte[] expected = Convert.FromHexString(reader.ReadToEnd().Trim());
        if (expected.Length != 32) throw new InvalidDataException("VIIPER 校验信息无效。");
        string directory = Path.Combine(cache, Convert.ToHexString(expected).ToLowerInvariant());
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "viiper-haptic.exe");
        using (var license = Resource("license"))
        {
            byte[] licenseHash = SHA256.HashData(license);
            license.Position = 0;
            if (!Matches(Path.Combine(directory, "LICENSE.txt"), licenseHash))
                Publish(Path.Combine(directory, "LICENSE.txt"), license, licenseHash);
        }
        if (Matches(path, expected)) return path;
        using var archive = new ZipArchive(Resource("zip"), ZipArchiveMode.Read);
        var entry = archive.Entries.Single();
        if (entry.FullName != "viiper-haptic.exe") throw new InvalidDataException("VIIPER 内置文件名无效。");
        using var server = entry.Open();
        Publish(path, server, expected);
        return path;
    }

    private static bool Matches(string path, byte[] expected)
    {
        if (!File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), expected);
    }

    private static void Publish(string destination, Stream source, byte[] expected)
    {
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                source.CopyTo(file);
            if (!Matches(temp, expected)) throw new InvalidDataException("VIIPER 文件校验失败。");
            try { File.Move(temp, destination, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && Matches(destination, expected))
            {
                // Another process already published the exact binary.
            }
        }
        finally { File.Delete(temp); }
    }
}
