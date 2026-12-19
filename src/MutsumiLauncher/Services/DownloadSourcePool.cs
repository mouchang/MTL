using System.IO;
using System.Net;
using System.Net.Http;

namespace MutsumiLauncher.Services;

/// <summary>有界主机冷却表；可注入时间，过期淘汰不依赖真实网络。</summary>
internal sealed class DownloadHostHealth(Func<DateTimeOffset>? clock = null, int capacity = 256)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    internal void Fail(string host)
    {
        lock (_sync)
        {
            foreach (var expired in _hosts.Where(pair => pair.Value <= _clock()).Select(pair => pair.Key).ToArray()) _hosts.Remove(expired);
            if (_hosts.Count >= capacity && !_hosts.ContainsKey(host)) _hosts.Remove(_hosts.MinBy(pair => pair.Value).Key);
            _hosts[host] = _clock() + TimeSpan.FromMinutes(2);
        }
    }
    internal bool IsCooling(string host) { lock (_sync) return _hosts.TryGetValue(host, out var until) && until > _clock(); }
    internal int Count { get { lock (_sync) return _hosts.Count; } }
}

/// <summary>单文件源状态与降级策略；线程安全，不拥有 HTTP 客户端或文件。</summary>
internal sealed class DownloadSourcePool
{
    private readonly object _sync = new();
    private readonly Source[] _sources;
    private readonly DownloadHostHealth _health;
    private int _cursor;
    private int _fallbackRounds;
    private static readonly HashSet<string> NoSplitHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "bmclapi2.bangbang93.com", "github.com", "objects.githubusercontent.com", "optifine.net", "mtl.dpdns.org",
    };
    internal DownloadSourcePool(IReadOnlyList<DownloadEndpoint> endpoints, DownloadHostHealth health)
    {
        _health = health;
        _sources = endpoints.Distinct().Select(endpoint =>
        {
            if (!Uri.TryCreate(endpoint.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
                || !string.IsNullOrEmpty(uri.UserInfo)) throw new InvalidDataException("下载地址必须是无凭据的 HTTP/HTTPS URL。");
            return new Source(endpoint, uri.Host);
        }).ToArray();
    }
    internal bool SingleThreadOnly { get { lock (_sync) return _fallbackRounds > 0; } }
    internal bool CanRetryAsOnce { get { lock (_sync) return _fallbackRounds < 2 && _sources.Length > 0; } }
    internal int BeginFallbackRound()
    {
        lock (_sync)
        {
            _fallbackRounds++; _cursor = 0;
            foreach (var source in _sources) { source.Disabled = false; source.FailCount = 0; source.CorruptCount = 0; }
            return _fallbackRounds;
        }
    }
    private static bool Split(Source source) => source.Endpoint.AllowSplit && !source.RangeBroken && !NoSplitHosts.Contains(source.Host);
    internal bool HasSplitSource { get { lock (_sync) return _sources.Any(source => !source.Disabled && Split(source)); } }
    internal IReadOnlyList<DownloadEndpoint> Snapshot() => _sources.Select(source => source.Endpoint).ToArray();
    internal DownloadEndpoint? Next(bool needSplit)
    {
        lock (_sync) return Find(needSplit, true) ?? Find(needSplit, false);
    }
    private DownloadEndpoint? Find(bool needSplit, bool skipCooling)
    {
        // 慢源有实际降优先级效果，但不做域名冷却；全部慢时仍按轮转公平选取。
        var eligible = _sources.Where(source => !source.Disabled && (!needSplit || Split(source))
            && (!skipCooling || !_health.IsCooling(source.Host))).ToArray();
        if (eligible.Length == 0) return null;
        var slow = eligible.Min(source => source.SlowCount);
        for (var i = 0; i < _sources.Length; i++)
        {
            var index = (_cursor + i) % _sources.Length;
            var source = _sources[index];
            if (source.SlowCount != slow || !eligible.Contains(source)) continue;
            _cursor = (index + 1) % _sources.Length; return source.Endpoint;
        }
        return null;
    }
    internal void MarkSlow(DownloadEndpoint endpoint) { lock (_sync) { if (Find(endpoint) is { } source) source.SlowCount++; } }
    internal void MarkRangeBroken(DownloadEndpoint endpoint) { lock (_sync) { if (Find(endpoint) is { } source) source.RangeBroken = true; } }
    private Source? Find(DownloadEndpoint endpoint) => _sources.FirstOrDefault(source => source.Endpoint == endpoint);
    internal void Fail(DownloadEndpoint endpoint, Exception? error = null)
    {
        lock (_sync)
        {
            var source = Find(endpoint); if (source is null) return;
            source.FailCount++;
            if (error is InvalidDataException) { if (++source.CorruptCount >= 2) source.Disabled = true; return; }
            if (source.FailCount >= 3 || Permanent(source.Host, error)) source.Disabled = true;
            if (error is TaskCanceledException or TimeoutException or HttpRequestException { StatusCode: null }) _health.Fail(source.Host);
        }
    }
    private static bool Permanent(string host, Exception? error) => error is HttpRequestException http && http.StatusCode switch
    {
        HttpStatusCode.NotFound or HttpStatusCode.BadGateway or HttpStatusCode.RequestedRangeNotSatisfiable => true,
        HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => !(host.Equals("bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("bmclapi.bangbang93.com", StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };
    private sealed class Source(DownloadEndpoint endpoint, string host)
    {
        internal readonly DownloadEndpoint Endpoint = endpoint;
        internal readonly string Host = host;
        internal int SlowCount, FailCount, CorruptCount;
        internal bool RangeBroken, Disabled;
    }
}
