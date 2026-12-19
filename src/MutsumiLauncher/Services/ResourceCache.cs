using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MutsumiLauncher.Services;

internal interface IResourceCacheStore
{
    Task<string?> ReadAsync(string key, CancellationToken token);
    Task WriteAsync(string key, string json, CancellationToken token);
}

/// <summary>可丢弃的 API 磁盘缓存。散列完整身份避免过滤字符后键碰撞，安全路径与原子替换避免链接越界和半份 JSON。</summary>
internal sealed class ResourceDiskCache(Func<string> directory, Func<DateTimeOffset>? clock = null) : IResourceCacheStore
{
    private const long MaxBytes = 32 * 1024 * 1024;
    private static readonly object[] WriteGates = Enumerable.Range(0, 32).Select(_ => new object()).ToArray();
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);
    internal string PathFor(string key) => SafePaths.ResolveFile(directory(),
        "v2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");

    public Task<string?> ReadAsync(string key, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        using var operation = DataOperationGate.EnterOperation();
        lock (GateFor(key)) return Read(key, token);
    }, token);

    private string? Read(string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = PathFor(key);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > MaxBytes) return null;
        var age = _clock() - new DateTimeOffset(info.LastWriteTimeUtc);
        if (age < TimeSpan.Zero || age > Lifetime) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        // 文件可被外部替换/增长：不仅检查打开前的 FileInfo，也限制实际读取量。
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (output.Length + read > MaxBytes) return null;
            output.Write(buffer, 0, read);
        }
        token.ThrowIfCancellationRequested();
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    private static object GateFor(string key) => WriteGates[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)WriteGates.Length];

    public Task WriteAsync(string key, string json, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        using var operation = DataOperationGate.EnterOperation();
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes) return;
        lock (GateFor(key))
        {
            token.ThrowIfCancellationRequested();
            // Windows 同一路径的并行 rename 可能报 AccessDenied；固定数量条带锁避免无限增长的键锁表。
            AtomicFile.WriteText(PathFor(key), json);
        }
    }, token);
}

/// <summary>有界 LRU + 六小时到期，后台磁盘读取及序列化。输入、输出都复制，取消的网络结果不发布为共享缓存。</summary>
internal sealed class ResourceCache<T> where T : class
{
    private sealed record Entry(T Value, DateTimeOffset Expires, LinkedListNode<string> Node);
    private sealed record Stored(string Key, DateTimeOffset Expires, T Value);
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _lru = new();
    private readonly int _capacity;
    private readonly Func<T, T> _copy;
    private readonly Func<T, bool> _valid;
    private readonly IResourceCacheStore? _store;
    private readonly Func<DateTimeOffset> _clock;

    internal ResourceCache(int capacity, Func<T, T> copy, Func<T, bool> valid, IResourceCacheStore? store = null, Func<DateTimeOffset>? clock = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity; _copy = copy; _valid = valid; _store = store; _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    internal T? Peek(string key)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var entry)) return null;
            if (entry.Expires <= _clock()) { _entries.Remove(key); _lru.Remove(entry.Node); return null; }
            _lru.Remove(entry.Node); _lru.AddLast(entry.Node);
            return _copy(entry.Value);
        }
    }

    internal async Task<T?> GetAsync(string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Peek(key) is { } cached) return cached;
        if (_store is null) return null;
        try
        {
            var json = await _store.ReadAsync(key, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (json is null) return null;
            var stored = await Task.Run(() => JsonSerializer.Deserialize<Stored>(json), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (stored is null || stored.Key != key || stored.Expires <= _clock() || stored.Expires > _clock() + ResourceDiskCache.Lifetime
                || stored.Value is null || !_valid(stored.Value)) return null;
            var value = _copy(stored.Value);
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                // 慢磁盘返回期间可能已有新网络结果，不用旧文件覆盖新内存值。
                if (Peek(key) is { } current) return current;
                Publish(key, value, stored.Expires);
                return _copy(value);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { AppLog.Error(ex, "read resource cache"); return null; }
    }

    internal async Task SetAsync(string key, T value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_valid(value)) return;
        var snapshot = _copy(value);
        var expires = _clock() + ResourceDiskCache.Lifetime;
        token.ThrowIfCancellationRequested();
        Publish(key, snapshot, expires);
        if (_store is null) return;
        try
        {
            var json = await Task.Run(() => JsonSerializer.Serialize(new Stored(key, expires, snapshot)), token).ConfigureAwait(false);
            await _store.WriteAsync(key, json, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { AppLog.Error(ex, "save resource cache"); }
    }

    private void Publish(string key, T value, DateTimeOffset expires)
    {
        lock (_sync)
        {
            if (_entries.Remove(key, out var previous)) _lru.Remove(previous.Node);
            _entries[key] = new(value, expires, _lru.AddLast(key));
            while (_entries.Count > _capacity)
            {
                var first = _lru.First!; _entries.Remove(first.Value); _lru.RemoveFirst();
            }
        }
    }
}
