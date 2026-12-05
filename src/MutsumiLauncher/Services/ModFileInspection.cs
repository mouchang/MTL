using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>只读 Mod 文件检查；缓存有界并按文件大小和修改时间失效，不由页面保管全局字典。</summary>
internal static class ModFileInspection
{
    internal sealed record Metadata(string Name, string Version, string Loader);
    private sealed record Stamp(long Length, long Modified);
    private sealed record Entry<T>(Stamp Stamp, T Value);
    private const int Capacity = 512;
    private static readonly Dictionary<string, Entry<Metadata>> MetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Entry<(string Sha1, uint Fingerprint)>> HashCache = new(StringComparer.OrdinalIgnoreCase);

    internal static Metadata ReadMetadata(string path)
    {
        try
        {
            return Cached(MetadataCache, path, () =>
            {
                var info = ModMetadata.Read(path);
                var loader = ModMetadata.LoadersOf(path).FirstOrDefault() ?? string.Empty;
                return new Metadata(ModMetadata.DisplayNameFor(info, string.Empty), info?.Version ?? string.Empty,
                    loader switch { "fabric" => "Fabric", "forge" => "Forge", "neoforge" => "NeoForge", "quilt" => "Quilt", _ => loader });
            });
        }
        catch (IOException) { return new Metadata(string.Empty, string.Empty, string.Empty); }
        catch (UnauthorizedAccessException) { return new Metadata(string.Empty, string.Empty, string.Empty); }
    }

    internal static (string Sha1, uint Fingerprint) HashOf(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return Cached(HashCache, path, () => (FileIntegrity.Sha1Of(path, token).ToLowerInvariant(), CurseForgeClient.ComputeFingerprint(path, token)));
    }

    private static T Cached<T>(Dictionary<string, Entry<T>> cache, string path, Func<T> read)
    {
        var file = new FileInfo(path);
        var stamp = new Stamp(file.Length, file.LastWriteTimeUtc.Ticks);
        lock (cache)
            if (cache.TryGetValue(path, out var hit) && hit.Stamp == stamp) return hit.Value;
        var value = read();
        // 扫描期间被替换的文件不进入缓存；下一次请求会重新检查。
        file.Refresh();
        if (!file.Exists || file.Length != stamp.Length || file.LastWriteTimeUtc.Ticks != stamp.Modified) return value;
        lock (cache)
        {
            if (!cache.ContainsKey(path) && cache.Count >= Capacity) cache.Remove(cache.Keys.First());
            cache[path] = new Entry<T>(stamp, value);
        }
        return value;
    }
}
