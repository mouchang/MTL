using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using MutsumiLauncher.Services;

internal static class DownloadPolicyTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Test(string name, Func<Task> action) => check(name, () => action().GetAwaiter().GetResult());
        Test("下载调度FIFO释放租约不会重复发放", async () =>
        {
            var scheduler = new DownloadScheduler(1); var first = await scheduler.AcquireAsync(default);
            var second = scheduler.AcquireAsync(default); var third = scheduler.AcquireAsync(default);
            Assert(!second.IsCompleted && !third.IsCompleted); first.Dispose();
            var lease = await second.WaitAsync(TimeSpan.FromSeconds(2)); first.Dispose(); Assert(!third.IsCompleted);
            lease.Dispose(); (await third.WaitAsync(TimeSpan.FromSeconds(2))).Dispose();
        });
        Test("下载调度取消等待者不消耗连接预算", async () =>
        {
            var scheduler = new DownloadScheduler(1); using var first = await scheduler.AcquireAsync(default);
            using var cancellation = new CancellationTokenSource(); var cancelled = scheduler.AcquireAsync(cancellation.Token);
            var next = scheduler.AcquireAsync(default); cancellation.Cancel(); await Reject<OperationCanceledException>(() => cancelled);
            first.Dispose(); (await next.WaitAsync(TimeSpan.FromSeconds(2))).Dispose();
            await Reject<OperationCanceledException>(() => scheduler.AcquireAsync(new(true)));
        });
        Test("下载调度动态升降上限不终止在途连接", async () =>
        {
            var scheduler = new DownloadScheduler(2); using var one = await scheduler.AcquireAsync(default); using var two = await scheduler.AcquireAsync(default);
            scheduler.Limit = 1; var waiting = scheduler.AcquireAsync(default); one.Dispose(); Assert(!waiting.IsCompleted);
            two.Dispose(); using var three = await waiting; var four = scheduler.AcquireAsync(default); scheduler.Limit = 2;
            (await four.WaitAsync(TimeSpan.FromSeconds(2))).Dispose(); Assert(scheduler.Limit == 2);
        });
        check("下载调度文件租约计数准确且非法上限不修改旧值", () =>
        {
            var scheduler = new DownloadScheduler(3); var file = scheduler.EnterFile(); Assert(scheduler.ActiveFiles == 1);
            file.Dispose(); file.Dispose(); Assert(scheduler.ActiveFiles == 0);
            foreach (var limit in new[] { 0, -1, 257 }) Throws<ArgumentOutOfRangeException>(() => scheduler.Limit = limit);
            Assert(scheduler.Limit == 3);
        });
        Test("下载调度并发取消与释放无泄漏且总数不超预算", async () =>
        {
            var scheduler = new DownloadScheduler(4); var active = 0;
            await Task.WhenAll(Enumerable.Range(0, 200).Select(async index =>
            {
                using var cancellation = new CancellationTokenSource(); if (index % 3 == 0) cancellation.Cancel();
                try
                {
                    using var lease = await scheduler.AcquireAsync(cancellation.Token);
                    Assert(Interlocked.Increment(ref active) <= 4); await Task.Yield(); Interlocked.Decrement(ref active);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }));
            Assert(active == 0); var all = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => scheduler.AcquireAsync(default)));
            foreach (var lease in all) lease.Dispose();
        });
        check("分段规划覆盖完整文件无重叠空洞且避免long溢出", () =>
        {
            foreach (var proxied in new[] { false, true }) foreach (var size in new[] { 1L, 256 * 1024L, 8 * 1024 * 1024L, long.MaxValue })
            foreach (var cap in new[] { 1, 2, 8 })
            {
                var tuning = DownloadTuning.For(proxied); var pieces = tuning.Plan(size, cap);
                Assert(pieces.Count <= Math.Min(cap, tuning.MaxPieces) && pieces[0].Start == 0 && pieces[^1].End == size - 1);
                for (var i = 0; i < pieces.Count; i++) Assert(pieces[i].Start <= pieces[i].End && (i == 0 || pieces[i].Start == pieces[i - 1].End + 1));
            }
            Assert(DownloadTuning.For(false).PieceCap(1, 10) == 1 && !DownloadTuning.For(true).AggressiveSwitch);
        });
        check("下载源轮转冷却慢源优先级及到期独立可测", () =>
        {
            var now = DateTimeOffset.UtcNow; var health = new DownloadHostHealth(() => now);
            DownloadEndpoint a = new("https://a.test/file"), b = new("https://b.test/file"); var pool = new DownloadSourcePool([a, b], health);
            Assert(pool.Next(false) == a && pool.Next(false) == b); pool.MarkSlow(a); Assert(pool.Next(false) == b);
            pool.Fail(b, new TimeoutException()); Assert(pool.Next(false) == a); now += TimeSpan.FromMinutes(3); Assert(pool.Next(false) == b);
            Assert(new DownloadSourcePool([b], health).Next(false) == b);
        });
        check("下载源失败次数与兜底轮数有界且Range损坏不重启", () =>
        {
            DownloadEndpoint a = new("https://a.test/file"); var pool = new DownloadSourcePool([a], new());
            pool.MarkRangeBroken(a); Assert(!pool.HasSplitSource && pool.Next(true) is null && pool.Next(false) == a);
            pool.Fail(a, new InvalidDataException()); Assert(pool.Next(false) == a); pool.Fail(a, new InvalidDataException()); Assert(pool.Next(false) is null);
            Assert(pool.CanRetryAsOnce && pool.BeginFallbackRound() == 1 && pool.SingleThreadOnly && !pool.HasSplitSource && pool.Next(false) == a);
            pool.BeginFallbackRound(); Assert(!pool.CanRetryAsOnce);
        });
        check("下载冷却表有界清理过期主机且只对真实BMCL主机容忍限流", () =>
        {
            var now = DateTimeOffset.UtcNow; var health = new DownloadHostHealth(() => now, 4);
            for (var i = 0; i < 20; i++) health.Fail("host" + i); Assert(health.Count == 4);
            now += TimeSpan.FromMinutes(3); health.Fail("new"); Assert(health.Count == 1);
            foreach (var host in new[] { "bmclapi2.bangbang93.com", "evil-bmclapi.test" })
            {
                var endpoint = new DownloadEndpoint("https://" + host + "/file"); var pool = new DownloadSourcePool([endpoint], health);
                pool.Fail(endpoint, new HttpRequestException("rate", null, HttpStatusCode.TooManyRequests));
                Assert((pool.Next(false) is not null) == (host == "bmclapi2.bangbang93.com"));
            }
        });
        check("下载源拒绝非HTTP和凭据URL且快照不跟随外部列表", () =>
        {
            foreach (var url in new[] { "file:///C:/secret", "ftp://example.test/file", "https://user:pass@example.test/file", "relative" })
                Throws<InvalidDataException>(() => new DownloadSourcePool([new(url)], new()));
            var endpoints = new List<DownloadEndpoint> { new("https://a.test/file") }; var pool = new DownloadSourcePool(endpoints, new()); endpoints.Clear();
            Assert(pool.Snapshot().Count == 1);
        });
        check("下载慢源阈值须同时低于相对速度与绝对上限且文件间隔离", () =>
        {
            var samples = new DownloadSpeedHistory(); samples.Observe(6000); samples.Observe(6000); Assert(samples.SlowThreshold == 0);
            samples.Observe(6000); Assert(samples.SlowThreshold == 1000);
            for (var i = 0; i < 60; i++) samples.Observe(6 * 1024 * 1024);
            Assert(samples.SlowThreshold == 32 * 1024 && new DownloadSpeedHistory().SlowThreshold == 0);
        });
        check("下载协议探测拒绝压缩错误长度及错误ContentRange", () =>
        {
            using var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([1]) };
            response.Content.Headers.ContentRange = new(0, 0, 10); Assert(DownloadResponseRules.ProbeSize(response) == 10);
            response.Content.Headers.ContentEncoding.Add("gzip"); Assert(DownloadResponseRules.ProbeSize(response) is null);
            Throws<RangeNotSupportedException>(() => DownloadResponseRules.Piece(response, 0, 0, 10));
            response.Content.Headers.ContentEncoding.Clear(); response.Content.Headers.ContentLength = 2; Assert(DownloadResponseRules.ProbeSize(response) is null);
            response.StatusCode = HttpStatusCode.OK; response.Content.Headers.ContentLength = 10; response.Content.Headers.ContentEncoding.Add("IDENTITY");
            Assert(DownloadResponseRules.HeadSize(response) == 10 && DownloadResponseRules.Full(response, 10) == 10);
            Throws<InvalidDataException>(() => DownloadResponseRules.Full(response, 11));
        });
        Test("全局限速并发请求累计消耗同一预算且大块不截断欠额", async () =>
        {
            double now = 0; var limiter = new SpeedLimiter(() => now, async (delay, _) => { await Task.Yield(); now += delay.TotalSeconds; });
            limiter.Configure(1024); await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => limiter.AcquireAsync(81920)));
            // 初始突发额度 32KiB；余下 608KiB 必须按 1KiB/s 结算，旧实现每块最多只等一秒。
            Assert(now >= 607.9 && now <= 608.2);
        });
        Test("全局限速配置解除与等待取消都释放队列", async () =>
        {
            double now = 0; var started = new TaskCompletionSource(); var release = new TaskCompletionSource();
            var limiter = new SpeedLimiter(() => now, async (delay, token) => { started.TrySetResult(); await release.Task.WaitAsync(token); now += delay.TotalSeconds; });
            limiter.Configure(1); using var cancellation = new CancellationTokenSource(); var pending = limiter.AcquireAsync(81920, cancellation.Token);
            await started.Task; var queued = limiter.AcquireAsync(81920); limiter.Configure(0); cancellation.Cancel();
            await Reject<OperationCanceledException>(() => pending); await queued.WaitAsync(TimeSpan.FromSeconds(2)); release.TrySetResult();
            await Reject<OperationCanceledException>(() => limiter.AcquireAsync(1, new(true)));
        });
        Test("全局限速解除后在途请求无需继续偿还旧预算", async () =>
        {
            var reached = new TaskCompletionSource(); var release = new TaskCompletionSource();
            var limiter = new SpeedLimiter(() => 0, async (_, token) => { reached.TrySetResult(); await release.Task.WaitAsync(token); });
            limiter.Configure(1); var first = limiter.AcquireAsync(81920); await reached.Task; var second = limiter.AcquireAsync(81920);
            limiter.Configure(0); release.TrySetResult(); await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2)); Assert(limiter.BytesPerSecond == 0);
        });
        if (memoryOnly) return;
        string Target() => Path.Combine(root, "download-policy-" + Guid.NewGuid().ToString("N"), "fixture.bin");
        foreach (var ranged in new[] { false, true }) Test("下载进度观察者异常不重试已提交文件 " + ranged, async () =>
        {
            var payload = new byte[ranged ? 512 * 1024 : 3]; var requests = 0;
            using var client = new HttpClient(new Handler((request, _) =>
            {
                Interlocked.Increment(ref requests); var range = request.Headers.Range?.Ranges.Single();
                if (range is null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(payload[(int)range.From!.Value..((int)range.To!.Value + 1)]) };
                response.Content.Headers.ContentRange = new(range.From.Value, range.To.Value, payload.Length); return Task.FromResult(response);
            }));
            var target = Target(); await DownloadEngine.DownloadCoreAsync([new("https://fixture.test/file")], target,
                Convert.ToHexString(SHA1.HashData(payload)), payload.Length, new ProgressObserver(_ => throw new InvalidOperationException("fixture observer")), default, client);
            Assert(File.ReadAllBytes(target).SequenceEqual(payload) && requests == (ranged ? 2 : 1));
            Assert(!Directory.GetFiles(Path.GetDirectoryName(target)!, "*.part").Any());
        });
        Test("下载大小探测与正文共享动态全局连接上限", async () =>
        {
            var previous = DownloadEngine.MaxThreads; var entered = new TaskCompletionSource(); var release = new TaskCompletionSource(); var active = 0; var maximum = 0;
            using var client = new HttpClient(new Handler(async (request, token) =>
            {
                var count = Interlocked.Increment(ref active); maximum = Math.Max(maximum, count); entered.TrySetResult();
                try { await release.Task.WaitAsync(token); return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(request.Method == HttpMethod.Head ? [1] : [7]) }; }
                finally { Interlocked.Decrement(ref active); }
            }));
            try
            {
                DownloadEngine.MaxThreads = 1;
                var first = DownloadEngine.DownloadCoreAsync([new("https://fixture.test/file")], Target(), null, null, null, default, client);
                await entered.Task; var second = DownloadEngine.DownloadCoreAsync([new("https://fixture.test/file")], Target(), null, 1, null, default, client);
                Assert(active == 1); release.TrySetResult(); await Task.WhenAll(first, second); Assert(maximum == 1);
            }
            finally { release.TrySetResult(); DownloadEngine.MaxThreads = previous; }
        });
        Test("单连接预算只规划一片且分片重试退避让出槽位", async () =>
        {
            var previous = DownloadEngine.MaxThreads; var payload = new byte[512 * 1024]; var ranges = 0; var otherRan = false;
            using var client = new HttpClient(new Handler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/other") { otherRan = true; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([7]) }); }
                var attempt = Interlocked.Increment(ref ranges);
                if (attempt == 1) throw new HttpRequestException("fixture first attempt");
                Assert(otherRan); var range = request.Headers.Range!.Ranges.Single(); Assert(range.From == 0 && range.To == payload.Length - 1);
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(payload) };
                response.Content.Headers.ContentRange = new(0, payload.Length - 1, payload.Length); return Task.FromResult(response);
            }));
            try
            {
                DownloadEngine.MaxThreads = 1;
                var first = DownloadEngine.DownloadCoreAsync([new("https://fixture.test/file")], Target(), Convert.ToHexString(SHA1.HashData(payload)), payload.Length, null, default, client);
                await DownloadEngine.DownloadCoreAsync([new("https://fixture.test/other")], Target(), null, 1, null, default, client);
                await first; Assert(ranges == 2 && otherRan);
            }
            finally { DownloadEngine.MaxThreads = previous; }
        });
        Test("下载地址快照不随大小探测期间调用方修改", async () =>
        {
            var endpoints = new List<DownloadEndpoint> { new("https://original.test/file") }; var head = new TaskCompletionSource(); var release = new TaskCompletionSource();
            using var client = new HttpClient(new Handler(async (request, token) =>
            {
                Assert(request.RequestUri!.Host == "original.test");
                if (request.Method == HttpMethod.Head) { head.TrySetResult(); await release.Task.WaitAsync(token); }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([7]) };
            }));
            var task = DownloadEngine.DownloadCoreAsync(endpoints, Target(), null, null, null, default, client);
            await head.Task; endpoints.Clear(); endpoints.Add(new("https://changed.test/file")); release.TrySetResult(); await task;
        });
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token); }
    private sealed class ProgressObserver(Action<DownloadProgress> report) : IProgress<DownloadProgress> { public void Report(DownloadProgress value) => report(value); }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("下载策略断言失败"); }
    private static void Throws<T>(Action action) where T : Exception { try { action(); } catch (T) { return; } throw new Exception("未拒绝 " + typeof(T).Name); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new Exception("未拒绝 " + typeof(T).Name); }
}
