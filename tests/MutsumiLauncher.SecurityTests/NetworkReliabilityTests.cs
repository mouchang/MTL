using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class NetworkReliabilityTests
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
    private sealed class InterruptedStream(byte[] prefix, Action onRead, bool stall) : Stream
    {
        private bool _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (!_read) { _read = true; prefix.CopyTo(buffer); onRead(); return prefix.Length; }
            if (stall) await Task.Delay(Timeout.Infinite, token);
            throw new IOException("fixture body disconnected");
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private static HttpResponseMessage Response(byte[] bytes, HttpStatusCode code = HttpStatusCode.OK)
        => new(code) { Content = new ByteArrayContent(bytes) };
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA1.HashData(bytes));
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("断言失败"); }
    private static async Task Fails<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("预期失败：" + typeof(T).Name);
    }

    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Test(string name, Func<Task> test) => check(name, () => test().GetAwaiter().GetResult());
        check("直连 handler 禁用系统代理", () => { using var handler = HttpUtil.NewHandler(); Assert(!handler.UseProxy); });
        check("二进制下载 handler 不自动解压 Range 内容", () =>
        {
            using var handler = HttpUtil.NewHandler(false);
            Assert(handler.AutomaticDecompression == DecompressionMethods.None);
        });
        check("Modrinth 域名识别不接受路径和后缀伪造", () =>
        {
            Assert(HttpUtil.IsModrinthResource("https://cdn.modrinth.com/a"));
            Assert(!HttpUtil.IsModrinthResource("https://evil.test/cdn.modrinth.com"));
            Assert(!HttpUtil.IsModrinthResource("https://cdn.modrinth.com.evil.test/a"));
        });
        Test("长期客户端即时切换直连/自定义代理及端口", async () =>
        {
            var settings = new HttpUtil.RouteSettings("direct");
            var directCalls = 0;
            var proxyCalls = new List<int>();
            using var direct = new HttpClient(new Handler((_, _) => { directCalls++; return Task.FromResult(Response([1])); }));
            using var proxy = new HttpClient(new Handler((_, _) => Task.FromResult(Response([2]))));
            using var client = HttpUtil.CreateForTests(() => settings, direct, (current, _) =>
            {
                proxyCalls.Add(current.Port);
                return Task.FromResult<HttpClient?>(proxy);
            }, true);
            Assert((await client.GetByteArrayAsync("https://fixture.test"))[0] == 1);
            settings = new("custom", Port: 8001);
            Assert((await client.GetByteArrayAsync("https://fixture.test"))[0] == 2);
            settings = new("custom", Port: 8002);
            Assert((await client.GetByteArrayAsync("https://fixture.test"))[0] == 2);
            settings = new("direct");
            Assert((await client.GetByteArrayAsync("https://fixture.test"))[0] == 1);
            Assert(directCalls == 2 && proxyCalls.SequenceEqual(new[] { 8001, 8002 }));
        });
        Test("代理失败冷却不污染其它 endpoint", async () =>
        {
            var settings = new HttpUtil.RouteSettings("custom", Port: 1);
            using var direct = new HttpClient(new Handler((_, _) => Task.FromResult(Response([1]))));
            using var broken = new HttpClient(new Handler((_, _) => throw new HttpRequestException("fixture proxy down")));
            using var good = new HttpClient(new Handler((_, _) => Task.FromResult(Response([2]))));
            using var client = HttpUtil.CreateForTests(() => settings, direct,
                (current, _) => Task.FromResult<HttpClient?>(current.Port == 1 ? broken : good), true);
            Assert((await client.GetByteArrayAsync("https://fixture.test"))[0] == 1);
            settings = new("custom", Port: 2);
            Assert((await client.GetByteArrayAsync("https://fixture.test"))[0] == 2);
        });
        Test("代理探测取消原样传播", async () =>
        {
            using var direct = new HttpClient(new Handler((_, _) => throw new Exception("不得发送")));
            using var client = HttpUtil.CreateForTests(() => new("auto"), direct,
                async (_, token) => { await Task.Delay(Timeout.Infinite, token); return null; });
            using var cts = new CancellationTokenSource(50);
            await Fails<OperationCanceledException>(() => client.GetAsync("https://fixture.test", cts.Token));
        });
        if (memoryOnly) return;

        var payload = Enumerable.Range(0, 512 * 1024).Select(i => (byte)(i * 31)).ToArray();
        string Target()
        {
            var directory = Path.Combine(root, "network-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return Path.Combine(directory, "fixture.bin");
        }
        Task<string> Download(HttpClient client, string target, string? hash = null, long? size = null,
            CancellationToken token = default, params DownloadEndpoint[] endpoints)
            => DownloadEngine.DownloadCoreAsync(endpoints.Length == 0 ? [new("https://fixture.test/file")] : endpoints,
                target, hash, size, null, token, client);
        void Clean(string target) => Assert(!Directory.EnumerateFiles(Path.GetDirectoryName(target)!, "*.part").Any());

        Test("真实 loopback HTTP 分段下载和哈希校验", async () =>
        {
            await using var server = new LoopbackServer(payload);
            using var direct = new HttpClient(HttpUtil.NewHandler(false));
            using var client = HttpUtil.CreateForTests(() => new("direct"), direct, (_, _) => throw new Exception("不得探测代理"));
            var target = Target();
            await Download(client, target, Hash(payload), payload.Length, default, new DownloadEndpoint(server.Url));
            Assert(File.ReadAllBytes(target).SequenceEqual(payload) && server.Ranges >= 2);
            Clean(target);
        });
        foreach (var mode in new[] { "missing", "start", "end", "total", "unit", "encoding", "ignored", "416" })
            Test("错误 Range 响应降级完整下载：" + mode, async () =>
            {
                var ranged = 0;
                var singles = 0;
                using var client = new HttpClient(new Handler((request, _) =>
                {
                    if (request.Headers.Range is null) { singles++; return Task.FromResult(Response(payload)); }
                    ranged++;
                    var range = request.Headers.Range.Ranges.Single();
                    var start = range.From!.Value;
                    var end = range.To!.Value;
                    var response = Response(payload[(int)start..((int)end + 1)], mode == "ignored" ? HttpStatusCode.OK : mode == "416" ? HttpStatusCode.RequestedRangeNotSatisfiable : HttpStatusCode.PartialContent);
                    if (mode != "missing") response.Content.Headers.ContentRange = new(start + (mode == "start" ? 1 : 0), end + (mode == "end" ? 1 : 0), payload.Length + (mode is "total" or "end" ? 1 : 0));
                    if (mode == "unit") response.Content.Headers.ContentRange!.Unit = "items";
                    if (mode == "encoding") response.Content.Headers.ContentEncoding.Add("gzip");
                    return Task.FromResult(response);
                }));
                var target = Target();
                await Download(client, target, Hash(payload), payload.Length);
                Assert(ranged > 0 && singles > 0 && File.ReadAllBytes(target).SequenceEqual(payload));
                Clean(target);
            });
        Test("分段正文断流从游标续传并最终验证", async () =>
        {
            var interrupted = 0;
            var resumed = false;
            using var client = new HttpClient(new Handler((request, _) =>
            {
                var range = request.Headers.Range!.Ranges.Single();
                var start = range.From!.Value;
                var end = range.To!.Value;
                HttpResponseMessage response;
                if (Interlocked.Increment(ref interrupted) == 1)
                    response = new(HttpStatusCode.PartialContent) { Content = new StreamContent(new InterruptedStream(payload[..17], () => { }, false)) };
                else
                {
                    if (start == 17) resumed = true;
                    response = Response(payload[(int)start..((int)end + 1)], HttpStatusCode.PartialContent);
                }
                response.Content.Headers.ContentRange = new(start, end, payload.Length);
                response.Content.Headers.ContentLength = end - start + 1;
                return Task.FromResult(response);
            }));
            var target = Target();
            await Download(client, target, Hash(payload), payload.Length);
            Assert(resumed && File.ReadAllBytes(target).SequenceEqual(payload));
            Clean(target);
        });
        Test("AllowSplit=false 禁止分段", async () =>
        {
            using var client = new HttpClient(new Handler((request, _) =>
            {
                Assert(request.Headers.Range is null);
                return Task.FromResult(Response(payload));
            }));
            var target = Target();
            await Download(client, target, Hash(payload), payload.Length, default, new DownloadEndpoint("https://fixture.test/file", AllowSplit: false));
            Clean(target);
        });
        Test("无哈希完整下载不跨源分段", async () =>
        {
            using var client = new HttpClient(new Handler((request, _) =>
            {
                Assert(request.Headers.Range is null);
                return Task.FromResult(Response(payload));
            }));
            var target = Target();
            await Download(client, target, null, payload.Length);
            Assert(File.ReadAllBytes(target).SequenceEqual(payload));
        });
        Test("分段同大小坏内容回退单线程重新校验", async () =>
        {
            using var client = new HttpClient(new Handler((request, _) =>
            {
                if (request.Headers.Range is null) return Task.FromResult(Response(payload));
                var range = request.Headers.Range.Ranges.Single();
                var response = Response(new byte[(int)(range.To!.Value - range.From!.Value + 1)], HttpStatusCode.PartialContent);
                response.Content.Headers.ContentRange = new(range.From.Value, range.To.Value, payload.Length);
                return Task.FromResult(response);
            }));
            var target = Target();
            await Download(client, target, Hash(payload), payload.Length);
            Assert(File.ReadAllBytes(target).SequenceEqual(payload));
            Clean(target);
        });
        Test("单线程内部超时切换下一源而非报告取消", async () =>
        {
            using var client = new HttpClient(new Handler((request, _) => request.RequestUri!.Host == "slow.test"
                ? throw new TaskCanceledException("fixture request timeout") : Task.FromResult(Response([1, 2, 3]))));
            var target = Target();
            await Download(client, target, null, 3, default, new("https://slow.test/file"), new("https://good.test/file"));
            Assert(File.ReadAllBytes(target).SequenceEqual(new byte[] { 1, 2, 3 }));
            Clean(target);
        });
        Test("真实响应头超时按 endpoint 预算切换下一源", async () =>
        {
            using var client = new HttpClient(new Handler(async (request, token) =>
            {
                if (request.RequestUri!.Host == "timeout.test") await Task.Delay(Timeout.Infinite, token);
                return Response([1, 2, 3]);
            }));
            var target = Target();
            await Download(client, target, size: 3, endpoints: [new("https://timeout.test/file", 5), new("https://good.test/file")]);
            Assert(File.ReadAllBytes(target).SequenceEqual(new byte[] { 1, 2, 3 }));
            Clean(target);
        });
        Test("分段失败取消已运行的其它分段后才降级", async () =>
        {
            var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = 0;
            var ranged = 0;
            using var client = new HttpClient(new Handler(async (request, token) =>
            {
                if (request.Headers.Range is null) { Assert(active == 0); return Response(payload); }
                Interlocked.Increment(ref active);
                var number = Interlocked.Increment(ref ranged);
                if (number == 2) both.TrySetResult();
                try
                {
                    await both.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    if (number == 1) return Response([], HttpStatusCode.PartialContent); // 缺少 Content-Range。
                    await Task.Delay(Timeout.Infinite, token);
                    throw new Exception("unreachable");
                }
                finally { Interlocked.Decrement(ref active); }
            }));
            var target = Target();
            await Download(client, target, Hash(payload), payload.Length);
            Assert(ranged == 2 && active == 0 && File.ReadAllBytes(target).SequenceEqual(payload));
            Clean(target);
        });
        Test("正文断流切换下一源重新完整下载", async () =>
        {
            using var client = new HttpClient(new Handler((request, _) =>
            {
                if (request.RequestUri!.Host != "broken.test") return Task.FromResult(Response([1, 2, 3]));
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StreamContent(new InterruptedStream([1], () => { }, false)) };
                response.Content.Headers.ContentLength = 3;
                return Task.FromResult(response);
            }));
            var target = Target();
            await Download(client, target, Hash([1, 2, 3]), 3, default, new("https://broken.test/file"), new("https://good.test/file"));
            Assert(File.ReadAllBytes(target).SequenceEqual(new byte[] { 1, 2, 3 }));
            Clean(target);
        });
        Test("正文停滞超时切源不是用户取消", async () =>
        {
            using var client = new HttpClient(new Handler((request, _) =>
            {
                if (request.RequestUri!.Host != "stalled.test") return Task.FromResult(Response([1, 2, 3]));
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StreamContent(new InterruptedStream([1], () => { }, true)) };
                response.Content.Headers.ContentLength = 3;
                return Task.FromResult(response);
            }));
            var target = Target();
            await Download(client, target, size: 3, endpoints: [new("https://stalled.test/file"), new("https://good.test/file")]);
            Assert(File.ReadAllBytes(target).SequenceEqual(new byte[] { 1, 2, 3 }));
            Clean(target);
        });
        Test("不删除旧固定 part 和其它任务文件", async () =>
        {
            using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Response([1]))));
            var target = Target();
            File.WriteAllText(target + ".part", "unowned");
            File.WriteAllText(target + ".other.part", "unowned-other");
            await Download(client, target, size: 1);
            Assert(File.ReadAllText(target + ".part") == "unowned" && File.ReadAllText(target + ".other.part") == "unowned-other");
        });
        Test("正文已写入后取消清理临时文件并保留旧目标", async () =>
        {
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new HttpClient(new Handler((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StreamContent(new InterruptedStream([1], () => read.TrySetResult(), true)) };
                response.Content.Headers.ContentLength = 3;
                return Task.FromResult(response);
            }));
            var target = Target();
            File.WriteAllText(target, "old");
            using var cts = new CancellationTokenSource();
            var task = Download(client, target, size: 3, token: cts.Token);
            await read.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            await Fails<OperationCanceledException>(() => task);
            Assert(File.ReadAllText(target) == "old");
            Clean(target);
        });
        Test("HEAD 不可用时通过合法 Range 探测大小", async () =>
        {
            var probe = false;
            using var client = new HttpClient(new Handler((request, _) =>
            {
                if (request.Method == HttpMethod.Head) return Task.FromResult(Response([], HttpStatusCode.MethodNotAllowed));
                if (request.Headers.Range is null) return Task.FromResult(Response([1, 2, 3]));
                probe = true;
                var response = Response([1], HttpStatusCode.PartialContent);
                response.Content.Headers.ContentRange = new(0, 0, 3);
                return Task.FromResult(response);
            }));
            var target = Target();
            await Download(client, target);
            Assert(probe && new FileInfo(target).Length == 3);
        });
        Test("取消大小探测不继续请求其它源", async () =>
        {
            var calls = 0;
            using var client = new HttpClient(new Handler(async (_, token) =>
            {
                calls++;
                await Task.Delay(Timeout.Infinite, token);
                throw new Exception("unreachable");
            }));
            using var cts = new CancellationTokenSource(50);
            var target = Target();
            await Fails<OperationCanceledException>(() => Download(client, target, token: cts.Token));
            Assert(calls == 1 && !File.Exists(target));
            Clean(target);
        });
        foreach (var ranged in new[] { false, true })
            Test("取消等待在途任务并清理 " + (ranged ? "分段" : "单线程"), async () =>
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var active = 0;
                using var client = new HttpClient(new Handler(async (_, token) =>
                {
                    Interlocked.Increment(ref active);
                    started.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, token); throw new Exception("unreachable"); }
                    finally { Interlocked.Decrement(ref active); }
                }));
                using var cts = new CancellationTokenSource();
                var target = Target();
                File.WriteAllText(target, "old");
                var task = Download(client, target, ranged ? Hash(payload) : null, payload.Length, cts.Token);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                cts.Cancel(); // 分段的错峰启动 Delay 期间取消。
                await Fails<OperationCanceledException>(() => task);
                Assert(active == 0 && File.ReadAllText(target) == "old");
                Clean(target);
                using var replacement = new HttpClient(new Handler((_, _) => Task.FromResult(Response([7]))));
                await Download(replacement, target, size: 1); // 租约必须已释放。
            });
        Test("同目标并发下载明确拒绝且不触碰在途临时文件", async () =>
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new HttpClient(new Handler(async (_, token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return Response([4, 5]);
            }));
            var target = Target();
            var task = Download(client, target, size: 2);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Fails<IOException>(() => Download(client, target.ToUpperInvariant(), size: 2));
            release.SetResult();
            await task;
            Assert(File.ReadAllBytes(target).SequenceEqual(new byte[] { 4, 5 }));
            Clean(target);
        });
        foreach (var mode in new[] { "truncated", "oversized", "hash", "206", "404" })
            Test("失败保留旧目标并清理临时文件：" + mode, async () =>
            {
                using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Response(
                    mode == "truncated" ? [1] : mode == "oversized" ? [1, 2, 3] : [1, 2],
                    mode == "206" ? HttpStatusCode.PartialContent : mode == "404" ? HttpStatusCode.NotFound : HttpStatusCode.OK))));
                var target = Target();
                File.WriteAllText(target, "old");
                await Fails<DownloadExhaustedException>(() => Download(client, target, mode == "hash" ? Hash([7, 8]) : null, 2));
                Assert(File.ReadAllText(target) == "old");
                Clean(target);
            });
        Test("零字节文件按声明大小与哈希验证", async () =>
        {
            using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Response([]))));
            var target = Target();
            await Download(client, target, Hash([]), 0);
            Assert(FileIntegrity.Matches(target, Hash([]), 0));
            Clean(target);
        });

        AssetTests(Target, Test);
    }

    private static void AssetTests(Func<string> target, Action<string, Func<Task>> test)
    {
        foreach (var mode in new[] { "success", "failed", "corrupt", "cancel", "same-size-local" })
            test("资源安装整体结果与完整性：" + mode, async () =>
            {
                var assets = Path.GetDirectoryName(target())!;
                byte[] data = [1, 2, 3];
                var hash = Hash(data);
                var indexBytes = JsonSerializer.SerializeToUtf8Bytes(new AssetIndexFile { Objects = new() { ["fixture"] = new() { Hash = hash, Size = 3 } } });
                var index = new AssetIndex { Id = "fixture", Url = "https://fixture.test/index", Sha1 = Hash(indexBytes) };
                var behavior = mode;
                var objectPath = ManifestPaths.AssetObject(assets, hash);
                if (mode == "same-size-local")
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(objectPath)!);
                    File.WriteAllBytes(objectPath, [7, 8, 9]);
                }
                using var cts = new CancellationTokenSource();
                var completed = false;
                var objectCalls = 0;
                async Task<string> Fetch(IReadOnlyList<DownloadEndpoint> _, string path, string? sha, long? size, CancellationToken token)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    if (sha == index.Sha1) await File.WriteAllBytesAsync(path, indexBytes, token);
                    else
                    {
                        objectCalls++;
                        if (behavior == "failed") throw new IOException("fixture failed object");
                        if (behavior == "cancel") { cts.Cancel(); token.ThrowIfCancellationRequested(); }
                        await File.WriteAllBytesAsync(path, behavior == "corrupt" ? new byte[] { 7, 8, 9 } : data, token);
                    }
                    return path;
                }
                Task Run() => AssetInstaller.EnsureCoreAsync(assets, index,
                    new InlineProgress<InstallProgress>(p => { if (p.Percent == 100) completed = true; }), cts.Token, Fetch,
                    (_, _) => Task.FromResult<IReadOnlyList<DownloadEndpoint>>([new("https://fixture.test/object")]));
                if (mode is "failed" or "corrupt")
                {
                    await Fails<IOException>(Run);
                    Assert(!completed);
                    behavior = "success";
                    await Run();
                    Assert(completed && objectCalls == 2 && FileIntegrity.Matches(objectPath, hash, 3));
                }
                else if (mode == "cancel") { await Fails<OperationCanceledException>(Run); Assert(!completed); }
                else
                {
                    await Run();
                    Assert(completed && objectCalls == 1 && FileIntegrity.Matches(objectPath, hash, 3));
                    completed = false;
                    await Run();
                    Assert(completed && objectCalls == 1); // 已验证资源不会重下。
                }
                Assert(!Directory.EnumerateFiles(assets, "*.tmp", SearchOption.AllDirectories).Any());
            });
        foreach (var mode in new[] { "bad-hash", "bad-json", "bad-object", "conflicting-size", "missing-objects", "missing-size" })
            test("坏索引不替换旧索引：" + mode, async () =>
            {
                var assets = Path.GetDirectoryName(target())!;
                var indexPath = Path.Combine(assets, "indexes", "fixture.json");
                Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
                File.WriteAllText(indexPath, "old");
                var bytes = Encoding.UTF8.GetBytes(mode == "missing-objects" ? "{}" : mode == "missing-size"
                    ? "{\"objects\":{\"a\":{\"hash\":\"" + new string('a', 40) + "\"}}}"
                    : mode == "bad-json" ? "broken" : mode == "bad-object"
                    ? "{\"objects\":{\"a\":{\"hash\":\"../bad\",\"size\":3}}}"
                    : mode == "conflicting-size"
                        ? "{\"objects\":{\"a\":{\"hash\":\"" + new string('a', 40) + "\",\"size\":3},\"b\":{\"hash\":\"" + new string('a', 40) + "\",\"size\":4}}}"
                        : "{\"objects\":{}}");
                var index = new AssetIndex { Id = "fixture", Url = "https://fixture.test", Sha1 = mode == "bad-hash" ? Hash([0]) : Hash(bytes) };
                await Fails<Exception>(() => AssetInstaller.EnsureCoreAsync(assets, index, null, default,
                    async (_, path, _, _, token) => { await File.WriteAllBytesAsync(path, bytes, token); return path; },
                    (_, _) => throw new Exception("不得下载对象")));
                Assert(File.ReadAllText(indexPath) == "old");
                Assert(!Directory.GetFiles(Path.GetDirectoryName(indexPath)!, "*.tmp").Any());
            });
    }

    /// <summary>真实 TCP/HTTP 服务，仅监听 loopback，不需要 URL ACL；所有连接任务均在 Dispose 收齐。</summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<Task> _connections = [];
        private readonly Task _accept;
        private readonly byte[] _payload;
        private int _ranges;
        internal int Ranges => _ranges;
        internal string Url { get; }
        internal LoopbackServer(byte[] payload)
        {
            _payload = payload;
            _listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/fixture";
            _accept = AcceptAsync();
        }
        private async Task AcceptAsync()
        {
            try
            {
                while (true) _connections.Add(ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
            catch (OperationCanceledException) { }
        }
        private async Task ServeAsync(TcpClient connection)
        {
            using (connection)
            {
                var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                var line = await reader.ReadLineAsync(_stop.Token);
                var head = line?.StartsWith("HEAD ") == true;
                long start = 0, end = _payload.Length - 1;
                var ranged = false;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(_stop.Token)))
                {
                    if (!line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase)) continue;
                    var parts = line[13..].Split('-');
                    start = long.Parse(parts[0]); end = long.Parse(parts[1]);
                    ranged = true; Interlocked.Increment(ref _ranges);
                }
                var headers = $"HTTP/1.1 {(ranged ? "206 Partial Content" : "200 OK")}\r\nContent-Length: {end - start + 1}\r\nConnection: close\r\n"
                              + (ranged ? $"Content-Range: bytes {start}-{end}/{_payload.Length}\r\n" : "") + "\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), _stop.Token);
                if (!head) await stream.WriteAsync(_payload.AsMemory((int)start, (int)(end - start + 1)), _stop.Token);
            }
        }
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel(); _listener.Stop();
            await _accept;
            try { await Task.WhenAll(_connections); } catch (OperationCanceledException) { }
            _stop.Dispose();
        }
    }
}
