using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace MutsumiLauncher.Services;

/// <summary>
/// 统一的 HttpClient 工厂。
/// 按当前模式在直连和可用代理间兜底；Modrinth CDN/显式 preferProxy 优先代理，其余优先直连。
/// 代理是**每次请求现查**的（15 秒缓存），所以中途启动 Clash 不用重开启动器也能用上。
/// </summary>
public static class HttpUtil
{
    public static string DefaultUserAgent => $"MutsumiLauncher/{AppInfo.Version} (github.com/mouchang/MTL)";

    public static string Mode => (AppConfig.Current.NetworkMode ?? "auto").Trim().ToLowerInvariant();

    /// <summary>
    /// 直连优先的域名：国内镜像、自家 Cloudflare Worker、以及国内能直连的官方接口
    /// （CurseForge / Modrinth 都挂在 Cloudflare 上）。
    /// 绕代理反而会先失败两次，实测能把一次搜索从 2 秒拖到 23 秒。
    /// </summary>
    /// <summary>
    /// 走代理的资源。现在只代理 Modrinth 的文件 CDN：
    /// 其余（ForgeCDN、Mojang、自家 Worker、BMCLAPI 镜像）都直连，
    /// 直连失败时才退到代理，避免把代理带宽花在本来就能直连的源上。
    /// 图标请求通过 <see cref="Create"/> 的 preferProxy 参数单独强制走代理。
    /// </summary>
    public static bool IsModrinthResource(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>当前配置下是否可能启用代理（auto / system / custom）。</summary>
    public static bool ProxyConfigured => Mode is "auto" or "system" or "custom";

    /// <summary>常见本地代理端口（Clash / v2ray / Shadowsocks 客户端）。</summary>
    private static readonly int[] CommonProxyPorts = [7890, 7897, 10808, 1080];

    private static readonly TimeSpan ProxyTtl = TimeSpan.FromSeconds(15);

    public static HttpClient Create(TimeSpan? timeout = null, string? userAgent = null,
        bool preferProxy = false, bool decompress = true)
    {
        var client = new HttpClient(new RouteHandler(() => new RouteSettings(Mode, AppConfig.Current.ProxyHost, AppConfig.Current.ProxyPort), preferProxy, decompress: decompress))
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(2),
        };

        userAgent ??= DefaultUserAgent;
        if (!string.IsNullOrWhiteSpace(userAgent))
            client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);

        return client;
    }

    internal static SocketsHttpHandler NewHandler(bool decompress = true) => new()
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),

        // 连接复用：下载是一批一批来的，任务间隙别把连接回收掉，
        // 否则每个文件都要重新握手（走代理时代价尤其大）
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 8,

        AutomaticDecompression = decompress ? DecompressionMethods.All : DecompressionMethods.None,
    };

    /// <summary>从系统代理设置里读一个 endpoint；没配置时返回 null。</summary>
    /// <summary>
    /// 给子进程（Forge 安装器这类 Java 程序）找一个可用的代理端点。
    /// 先看系统代理，再看本机常见端口；都连不上返回 null。
    /// </summary>
    public static async Task<(string Host, int Port)?> DetectProxyAsync(
        CancellationToken cancellationToken = default)
    {
        if (SystemProxyEndpoint() is { } system
            && await CanConnectAsync(system.Host, system.Port, 400, cancellationToken))
            return system;

        foreach (var port in CommonProxyPorts)
        {
            if (await CanConnectAsync("127.0.0.1", port, 250, cancellationToken))
                return ("127.0.0.1", port);
        }

        return null;
    }

    private static (string Host, int Port)? SystemProxyEndpoint()
    {
        try
        {
            var proxy = WebRequest.GetSystemWebProxy().GetProxy(new Uri("https://www.example.com"));

            if (proxy is null || proxy.Port <= 0) return null;

            // 没配置系统代理时，GetProxy 会把原地址返回
            if (proxy.Host.Contains("example.com", StringComparison.OrdinalIgnoreCase)) return null;

            return (proxy.Host, proxy.Port);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>试连一下，能连上才算可用（避免配置了代理但没开的情况）。</summary>
    private static async Task<bool> CanConnectAsync(string host, int port, int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(timeoutMs);
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return false;
        }
    }

    /// <summary>按当前模式找一个可用代理；找不到返回 null（只用直连）。</summary>
    private static async Task<(string Host, int Port)?> FindProxyAsync(RouteSettings settings,
        CancellationToken cancellationToken)
    {
        var mode = settings.Mode;
        if (mode is "auto" or "system")
        {
            if (SystemProxyEndpoint() is { } system
                && await CanConnectAsync(system.Host, system.Port, 400, cancellationToken))
                return system;
        }

        if (mode == "custom")
        {
            var host = string.IsNullOrWhiteSpace(settings.Host) ? "127.0.0.1" : settings.Host.Trim();
            var port = settings.Port <= 0 ? 7890 : settings.Port;

            return await CanConnectAsync(host, port, 500, cancellationToken) ? (host, port) : null;
        }

        if (mode == "auto")
        {
            foreach (var port in CommonProxyPorts)
            {
                if (await CanConnectAsync("127.0.0.1", port, 200, cancellationToken))
                    return ("127.0.0.1", port);
            }
        }

        return null;
    }

    internal sealed record RouteSettings(string Mode, string Host = "127.0.0.1", int Port = 7890);

    internal static HttpClient CreateForTests(Func<RouteSettings> settings, HttpClient direct,
        Func<RouteSettings, CancellationToken, Task<HttpClient?>> proxy, bool preferProxy = false)
        => new(new RouteHandler(settings, preferProxy, direct, proxy));

    /// <summary>单次尝试的上限：一条路卡死时不要拖垮整个请求，好歹给另一条路一次机会。</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(25);

    /// <summary>按顺序尝试直连 / 代理，前者失败自动换后者。</summary>
    private sealed class RouteHandler : HttpMessageHandler
    {
        private readonly Func<RouteSettings> _settings;
        private readonly Func<RouteSettings, CancellationToken, Task<HttpClient?>>? _resolveProxy;
        private readonly ConcurrentDictionary<string, HttpClient> _proxyClients = new(StringComparer.OrdinalIgnoreCase);
        private readonly HttpClient _direct;
        private readonly object _sync = new();

        private HttpClient? _proxyClient;
        private string? _proxyKey;
        private DateTime _proxyResolvedAt = DateTime.MinValue;
        private bool _proxyProbeFailed;
        private RouteSettings? _resolvedSettings;

        /// <summary>本客户端按代理 endpoint 独立冷却，不污染其他代理/客户端。</summary>
        private readonly ConcurrentDictionary<HttpClient, long> _proxyDownUntilTicks = new();

        private readonly bool _preferProxy;
        private readonly bool _decompress;

        public RouteHandler(Func<RouteSettings> settings, bool preferProxy = false, HttpClient? direct = null,
            Func<RouteSettings, CancellationToken, Task<HttpClient?>>? resolveProxy = null, bool decompress = true)
        {
            _settings = settings;
            _resolveProxy = resolveProxy;
            _preferProxy = preferProxy;
            _decompress = decompress;
            _direct = direct ?? new HttpClient(NewHandler(decompress))
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }

        /// <summary>现查一次代理（15 秒内复用），中途开 Clash 也能用上。</summary>
        private async Task<HttpClient?> ProxyAsync(RouteSettings settings, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (settings.Mode is not ("auto" or "system" or "custom")) return null;
            if (_resolveProxy is not null) return await _resolveProxy(settings, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                if (settings == _resolvedSettings && DateTime.UtcNow - _proxyResolvedAt < ProxyTtl) return _proxyClient;
            }

            (string Host, int Port)? endpoint = null;

            endpoint = await FindProxyAsync(settings, cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                _proxyResolvedAt = DateTime.UtcNow;
                _resolvedSettings = settings;

                if (endpoint is { } found)
                {
                    var key = found.Host + ":" + found.Port;
                    if (!string.Equals(key, _proxyKey, StringComparison.OrdinalIgnoreCase))
                    {
                        _proxyClient = _proxyClients.GetOrAdd(key, _ =>
                        {
                            var handler = NewHandler(_decompress);
                            handler.UseProxy = true;
                            handler.Proxy = new WebProxy(found.Host, found.Port);
                            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                        });
                        _proxyKey = key;
                    }

                    _proxyProbeFailed = false;
                }
                else
                {
                    _proxyClient = null;
                    _proxyKey = null;

                    if (!_proxyProbeFailed)
                    {
                        _proxyProbeFailed = true;
                        AppLog.Info("代理：没找到可用的系统代理 / 本机端口，先只用直连");
                    }
                }

                return _proxyClient;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            var settings = _settings(); // 每条请求重新读取模式和 endpoint，旧客户端也立即生效。
            var proxy = await ProxyAsync(settings, cancellationToken).ConfigureAwait(false);

            // 本机代理刚失败过就先用直连，别让每个请求都先白等一次握手超时
            var proxyCooling = proxy is not null && _proxyDownUntilTicks.TryGetValue(proxy, out var until) && DateTime.UtcNow.Ticks < until;

            var routes = BuildRoutes(url, proxyCooling ? null : proxy);

            var body = request.Content is null
                    ? null
                    : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);

            Exception? last = null;

            foreach (var route in routes)
            {
                using var clone = Clone(request, body);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(AttemptTimeout);

                try
                {
                    // 这里只限制响应头等待；正文由调用方的读取 token/停滞超时管理。
                    var response = await route.SendAsync(clone, HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token).ConfigureAwait(false);

                    // 这条路通了，把冷却清掉
                    if (ReferenceEquals(route, proxy))
                        _proxyDownUntilTicks.TryRemove(proxy!, out _);

                    return response;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;

                    var label = ReferenceEquals(route, proxy) ? "代理" : "直连";

                    AppLog.Info($"网络失败，换下一条路（{label}）：{url} -> {ex.Message}");

                    // 挂掉的代理先冷静一会儿，别让每个请求都先白等一遍
                    if (ReferenceEquals(route, proxy))
                        _proxyDownUntilTicks[proxy!] = DateTime.UtcNow.AddSeconds(15).Ticks;
                }
            }

            throw new HttpRequestException(BuildFailureMessage(last, proxy), last);
        }

        private string BuildFailureMessage(Exception? last, HttpClient? proxy)
        {
            var message = $"请求失败（直连 / 代理都试过了）：{last?.Message}";

            if (proxy is null)
            {
                message += Environment.NewLine +
                           "提示：没检测到可用代理（系统代理没开，本机 7890 / 7897 / 10808 / 1080 也连不上）。" +
                           "这类域名在国内通常直连不通，打开自己的代理后重试即可。";
            }

            return message;
        }

        private List<HttpClient> BuildRoutes(string url, HttpClient? proxy)
        {
            var routes = new List<HttpClient>(2);

            if (proxy is null)
            {
                routes.Add(_direct);
                return routes;
            }

            // 只有 Modrinth 的文件 CDN、以及需要联网取图标的请求（_preferProxy）才优先代理；
            // 其余一律直连优先 —— 代理带宽只花在真正需要的资源上
            if (_preferProxy || IsModrinthResource(url))
            {
                routes.Add(proxy);
                routes.Add(_direct);
                return routes;
            }

            routes.Add(_direct);
            routes.Add(proxy);
            return routes;
        }

        private static HttpRequestMessage Clone(HttpRequestMessage source, byte[]? body)
        {
            var clone = new HttpRequestMessage(source.Method, source.RequestUri)
            {
                Version = source.Version,
                VersionPolicy = source.VersionPolicy,
            };

            foreach (var header in source.Headers)
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);

            if (body is not null)
            {
                clone.Content = new ByteArrayContent(body);

                foreach (var header in source.Content!.Headers)
                    clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            return clone;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _direct.Dispose();
                foreach (var client in _proxyClients.Values) client.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
