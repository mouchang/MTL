using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace MutsumiLauncher.Services;

/// <summary>Worker → 镜像的一次只读请求。路由在调用开始时固定；冷却按完整 endpoint 隔离，不永久禁用。</summary>
internal sealed class CurseForgeTransport(HttpClient http, Func<string> proxy, Func<string> mirror,
    Func<DateTimeOffset>? clock = null, TimeSpan? timeout = null, int maxBytes = 16 * 1024 * 1024)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _cooling = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    internal bool IsProxied => Normalize(proxy()) is { Length: > 0 } endpoint && !Cooling(endpoint);

    private bool Cooling(string endpoint)
    {
        lock (_sync) return _cooling.TryGetValue(endpoint, out var until) && until > _clock();
    }
    private void Cool(string endpoint)
    {
        lock (_sync)
        {
            foreach (var key in _cooling.Where(pair => pair.Value <= _clock()).Select(pair => pair.Key).ToArray()) _cooling.Remove(key);
            if (_cooling.Count >= 8 && !_cooling.ContainsKey(endpoint)) _cooling.Remove(_cooling.MinBy(pair => pair.Value).Key);
            _cooling[endpoint] = _clock() + TimeSpan.FromMinutes(2);
        }
    }
    private static string Normalize(string value) => value.Trim().TrimEnd('/');
    private static string Base(string value)
    {
        value = Normalize(value);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("CurseForge API 地址必须是无凭据、无查询参数的 HTTP/HTTPS 地址。");
        return value;
    }

    internal async Task<JsonDocument> RequestAsync(string path, string? payload, JsonValueKind kind, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!path.StartsWith('/') || path.StartsWith("//") || path.Contains('\\')) throw new ArgumentException("API 路径必须为相对路径。", nameof(path));
        var worker = Normalize(proxy());
        var fallback = Base(mirror());
        var useWorker = worker.Length > 0 && !Cooling(worker);
        if (!useWorker) return await SendAsync(fallback + path, payload, kind, token).ConfigureAwait(false);
        worker = Base(worker);
        try { return await SendAsync(worker + path, payload, kind, token).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested && Recoverable(ex))
        {
            // 404 可能只是单个项目不存在，不能把整个 Worker 的其它路由一起禁用。
            if (ex is not HttpRequestException { StatusCode: HttpStatusCode.NotFound }) Cool(worker);
            AppLog.Info($"curseforge: Worker 请求失败（{ex.GetType().Name}），本次使用社区镜像");
            return await SendAsync(fallback + path, payload, kind, token).ConfigureAwait(false);
        }
    }

    private static bool Recoverable(Exception error) => error is IOException or InvalidDataException or JsonException or TimeoutException
        || error is HttpRequestException http && http.StatusCode is null or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.TooManyRequests or HttpStatusCode.NotImplemented
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
            or HttpStatusCode.InternalServerError;

    private async Task<JsonDocument> SendAsync(string url, string? payload, JsonValueKind kind, CancellationToken token)
    {
        try { return await SendAttemptAsync(url, payload, kind, token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        { throw new TimeoutException("CurseForge 请求超时。", ex); }
    }

    private async Task<JsonDocument> SendAttemptAsync(string url, string? payload, JsonValueKind kind, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        var attempt = budget.Token;
        using var request = new HttpRequestMessage(payload is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (payload is not null) request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("CurseForge 响应过大。");
        await using var stream = await response.Content.ReadAsStreamAsync(attempt).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var bytes = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(bytes, attempt).ConfigureAwait(false)) > 0)
        {
            attempt.ThrowIfCancellationRequested();
            if (buffer.Length + read > maxBytes) throw new InvalidDataException("CurseForge 响应过大。");
            buffer.Write(bytes, 0, read);
        }
        attempt.ThrowIfCancellationRequested();
        var document = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        try
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data)
                || data.ValueKind != kind && !(kind == JsonValueKind.Object && data.ValueKind == JsonValueKind.Null))
                throw new InvalidDataException("CurseForge 响应缺少有效 data，不能作为空结果缓存。");
            attempt.ThrowIfCancellationRequested();
            return document;
        }
        catch { document.Dispose(); throw; }
    }
}
