using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class CurseForgeClientTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Test(string name, Func<Task> action) => check(name, () => action().GetAwaiter().GetResult());
        foreach (var post in new[] { false, true }) Test("CF请求Worker失败镜像保留方法路径与正文 " + post, async () =>
        {
            var calls = new List<(string Url, string Method, string? Body)>();
            using var http = Http(async (request, token) =>
            {
                calls.Add((request.RequestUri!.AbsoluteUri, request.Method.Method, request.Content is null ? null : await request.Content.ReadAsStringAsync(token)));
                return request.RequestUri.Host == "worker.test" ? new(HttpStatusCode.ServiceUnavailable) : Json("{\"data\":[]}");
            });
            var transport = Transport(http); using var result = await transport.RequestAsync("/mods?x=a%26b", post ? "{\"modIds\":[1]}" : null, JsonValueKind.Array, default);
            Assert(calls.Count == 2 && calls[1].Url == "https://mirror.test/v1/mods?x=a%26b" && calls[0].Body == calls[1].Body && calls.All(call => call.Method == (post ? "POST" : "GET")));
            Assert(!transport.IsProxied);
        });
        Test("CF冷却按Worker地址隔离且到期自动恢复", async () =>
        {
            var now = DateTimeOffset.UtcNow; var endpoint = "https://worker.test/v1"; var fail = true; var hosts = new List<string>();
            using var http = Http((request, _) => { hosts.Add(request.RequestUri!.Host); return Task.FromResult(request.RequestUri.Host == "worker.test" && fail ? new HttpResponseMessage(HttpStatusCode.Forbidden) : Json("{\"data\":[]}")); });
            var transport = new CurseForgeTransport(http, () => endpoint, () => "https://mirror.test/v1", () => now);
            using var first = await transport.RequestAsync("/mods", null, JsonValueKind.Array, default);
            using var second = await transport.RequestAsync("/mods", null, JsonValueKind.Array, default); Assert(hosts.SequenceEqual(["worker.test", "mirror.test", "mirror.test"]));
            endpoint = "https://new-worker.test/v2"; Assert(transport.IsProxied);
            using var third = await transport.RequestAsync("/mods", null, JsonValueKind.Array, default); Assert(hosts[^1] == "new-worker.test");
            endpoint = "https://worker.test/v1"; now += TimeSpan.FromMinutes(3); fail = false;
            using var fourth = await transport.RequestAsync("/mods", null, JsonValueKind.Array, default); Assert(hosts[^1] == "worker.test" && transport.IsProxied);
        });
        Test("CF在途失败固定原镜像且不禁用新配置", async () =>
        {
            var endpoint = "https://worker.test/v1"; var mirror = "https://mirror.test/v1"; var hosts = new List<string>();
            using var http = Http((request, _) =>
            {
                hosts.Add(request.RequestUri!.Host);
                if (hosts.Count == 1) { endpoint = "https://new.test/v1"; mirror = "https://new-mirror.test/v1"; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)); }
                return Task.FromResult(Json("{\"data\":[]}"));
            });
            var transport = new CurseForgeTransport(http, () => endpoint, () => mirror);
            using var result = await transport.RequestAsync("/mods", null, JsonValueKind.Array, default);
            Assert(hosts.SequenceEqual(["worker.test", "mirror.test"]) && transport.IsProxied);
        });
        Test("CF单项目404本次回退但不冷却整个Worker", async () =>
        {
            using var http = Http((request, _) => Task.FromResult(request.RequestUri!.Host == "worker.test" ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json("{\"data\":null}")));
            var transport = Transport(http); using var result = await transport.RequestAsync("/mods/1", null, JsonValueKind.Object, default); Assert(transport.IsProxied);
        });
        foreach (var error in new[] { "html", "shape", "connection", "timeout", "large" }) Test("CF异常Worker响应回退但镜像只尝试一次 " + error, async () =>
        {
            var count = 0;
            using var http = Http((request, _) =>
            {
                count++;
                if (request.RequestUri!.Host != "worker.test") return Task.FromResult(Json("{\"data\":[]}"));
                if (error == "connection") throw new HttpRequestException("fixture");
                if (error == "timeout") throw new TaskCanceledException("fixture timeout");
                return Task.FromResult(Json(error switch { "shape" => "{\"error\":\"offline\"}", "large" => "{\"data\":[],\"padding\":\"" + new string('x', 1024) + "\"}", _ => "<html>offline</html>" }));
            });
            var transport = Transport(http, maxBytes: 128); using var result = await transport.RequestAsync("/mods", null, JsonValueKind.Array, default); Assert(count == 2);
        });
        Test("CF镜像失败不返回空结果且无二次同址重试", async () =>
        {
            var count = 0; using var http = Http((_, _) => { count++; return Task.FromResult(Json("{\"error\":true}")); });
            var transport = Transport(http); await Reject<InvalidDataException>(() => transport.RequestAsync("/mods", null, JsonValueKind.Array, default)); Assert(count == 2);
            count = 0; var mirrorOnly = new CurseForgeTransport(http, () => "", () => "https://mirror.test/v1");
            await Reject<InvalidDataException>(() => mirrorOnly.RequestAsync("/mods", null, JsonValueKind.Array, default)); Assert(count == 1);
        });
        Test("CF调用取消不回退且不冷却Worker", async () =>
        {
            using var cancellation = new CancellationTokenSource(); var count = 0;
            using var http = Http((_, token) => { count++; cancellation.Cancel(); token.ThrowIfCancellationRequested(); return Task.FromResult(Json("{\"data\":[]}")); });
            var transport = Transport(http); await Reject<OperationCanceledException>(() => transport.RequestAsync("/mods", null, JsonValueKind.Array, cancellation.Token));
            Assert(count == 1 && transport.IsProxied);
            await Reject<OperationCanceledException>(() => transport.RequestAsync("/mods", null, JsonValueKind.Array, cancellation.Token)); Assert(count == 1);
        });
        Test("CF正文等待有独立超时预算并转到镜像", async () =>
        {
            using var http = Http((request, _) => Task.FromResult(request.RequestUri!.Host == "worker.test"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BlockedStream()) } : Json("{\"data\":[]}")));
            var transport = new CurseForgeTransport(http, () => "https://worker.test/v1", () => "https://mirror.test/v1", timeout: TimeSpan.FromMilliseconds(30));
            using var result = await transport.RequestAsync("/mods", null, JsonValueKind.Array, default).WaitAsync(TimeSpan.FromSeconds(3)); Assert(!transport.IsProxied);
        });
        Test("CF错误配置不发送凭据或非HTTP地址", async () =>
        {
            var count = 0; using var http = Http((_, _) => { count++; return Task.FromResult(Json("{\"data\":[]}")); });
            foreach (var endpoint in new[] { "file:///C:/fixture", "https://user:pass@worker.test", "https://worker.test?secret=x" })
                await Reject<InvalidDataException>(() => new CurseForgeTransport(http, () => endpoint, () => "https://mirror.test/v1").RequestAsync("/mods", null, JsonValueKind.Array, default));
            Assert(count == 0);
        });
        Test("CF镜像超时区别于调用方取消", async () =>
        {
            using var http = Http((_, _) => throw new TaskCanceledException("fixture timeout"));
            await Reject<TimeoutException>(() => Client(http).SearchAsync("", 6, null, null, 0, 20));
        });
        Test("CF无ContentLength正文仍受大小限制", async () =>
        {
            using var http = Http((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new NonSeekStream(Encoding.UTF8.GetBytes("{\"data\":[],\"padding\":\"" + new string('x', 512) + "\"}"))) }));
            var transport = new CurseForgeTransport(http, () => "", () => "https://mirror.test/v1", maxBytes: 128);
            await Reject<InvalidDataException>(() => transport.RequestAsync("/mods", null, JsonValueKind.Array, default));
        });
        Test("CF正文取消与忽略取消的迟到响应都不发布", async () =>
        {
            using var cancellation = new CancellationTokenSource(); var reached = new TaskCompletionSource(); var release = new TaskCompletionSource();
            using var http = Http(async (_, _) => { reached.TrySetResult(); await release.Task; return Json("{\"data\":[]}"); });
            var transport = Transport(http); var request = transport.RequestAsync("/mods", null, JsonValueKind.Array, cancellation.Token);
            await reached.Task; cancellation.Cancel(); release.TrySetResult(); await Reject<OperationCanceledException>(() => request); Assert(transport.IsProxied);
        });
        Test("CF搜索参数编码排序及大页码不发生整数溢出", async () =>
        {
            string? query = null; using var http = Http((request, _) => { query = request.RequestUri!.Query; return Task.FromResult(Json("{\"data\":[{\"id\":1,\"name\":\"test\"}],\"pagination\":{\"totalCount\":5}}")); });
            var client = Client(http); var result = await client.SearchAsync("a&b", 6, "1.21+test", 4, int.MaxValue, 20, 2, "asc");
            Assert(result.Total == 5 && query!.Contains("index=42949672940") && query.Contains("searchFilter=a%26b") && query.Contains("gameVersion=1.21%2Btest") && query.Contains("sortField=2&sortOrder=asc"));
            await Reject<ArgumentOutOfRangeException>(() => client.SearchAsync("", 6, null, null, -1, 20));
            await Reject<ArgumentException>(() => client.SearchAsync("", 6, null, null, 0, 20, sortOrder: "asc&injected=1"));
        });
        foreach (var files in new[] { false, true }) Test("CF批量查询超过100项不截断且过滤无关返回 " + files, async () =>
        {
            var sizes = new List<int>();
            using var http = Http(async (request, token) =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var ids = body.RootElement.GetProperty(files ? "fileIds" : "modIds").EnumerateArray().Select(value => value.GetInt32()).ToArray(); sizes.Add(ids.Length);
                return Json(JsonSerializer.Serialize(new { data = ids.Append(9999).Select(id => new { id, fileName = "fixture.jar", name = "fixture", logo = new { thumbnailUrl = "", url = "https://fixture.test/icon" }, authors = new[] { new { name = "author" } }, links = new { websiteUrl = "https://fixture.test/project" } }) }));
            });
            var client = Client(http); var ids = Enumerable.Range(1, 205).Concat([0, -1, 1]).ToArray();
            if (files) Assert((await client.GetFilesBatchAsync(ids)).Count == 205);
            else { var mods = await client.GetModsWithLatestFilesAsync(ids); Assert(mods.Count == 205 && mods[205].Detail.IconUrl == "https://fixture.test/icon" && mods[205].Detail.Author == "author" && mods[205].Detail.WebsiteUrl.EndsWith("/project")); }
            Assert(sizes.SequenceEqual([100, 100, 5]));
        });
        Test("CF指纹使用fileFingerprint且图标查询复用标准POST项目接口", async () =>
        {
            var paths = new List<string>(); using var http = Http((request, _) =>
            {
                paths.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
                return Task.FromResult(Json(request.RequestUri.AbsolutePath.EndsWith("/fingerprints")
                    ? "{\"data\":{\"exactMatches\":[{\"id\":7,\"file\":{\"id\":9,\"fileFingerprint\":4294967295}},{\"id\":8,\"file\":{\"id\":10,\"fileFingerprint\":-1}}]}}"
                    : "{\"data\":[{\"id\":7,\"logo\":{\"url\":\"https://fixture.test/icon\"}}]}"));
            });
            var result = await Client(http).LookupIconsAsync([uint.MaxValue], default);
            Assert(result[uint.MaxValue] == "https://fixture.test/icon" && paths.SequenceEqual(["POST /v1/fingerprints", "POST /v1/mods"]));
        });
        Test("CF指纹分批1000项且拒绝缺少exactMatches的错误响应", async () =>
        {
            var sizes = new List<int>(); using var http = Http(async (request, token) =>
            {
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token)); sizes.Add(payload.RootElement.GetProperty("fingerprints").GetArrayLength());
                return Json("{\"data\":{\"exactMatches\":[]}}");
            });
            await Client(http).MatchFingerprintsAsync(Enumerable.Range(0, 2005).Select(value => (uint)value).ToArray()); Assert(sizes.SequenceEqual([1000, 1000, 5]));
            using var bad = Http((_, _) => Task.FromResult(Json("{\"data\":{}}"))); await Reject<InvalidDataException>(() => Client(bad).MatchFingerprintsAsync([1]));
        });
        Test("CF文件分页原始计数推进且重试不超过50项", async () =>
        {
            var calls = new List<string>(); var attempts = 0;
            using var http = Http((request, _) =>
            {
                calls.Add(request.RequestUri!.Query); attempts++;
                return Task.FromResult(Json(attempts == 1 ? "{\"data\":[],\"pagination\":{\"totalCount\":3}}"
                    : attempts == 2 ? "{\"data\":[{\"id\":1,\"fileName\":\"f.jar\"},{\"id\":0}],\"pagination\":{\"totalCount\":3}}"
                    : "{\"data\":[{\"id\":3,\"fileName\":\"f.jar\"}],\"pagination\":{\"totalCount\":3}}"));
            });
            var files = await Client(http).GetFilesAsync(1, "1.21", 4);
            Assert(files.Select(file => file.Id).SequenceEqual([1, 3]) && calls.Count == 3 && calls.All(call => call.Contains("pageSize=50")) && calls[^1].Contains("index=2"));
        });
        Test("CF分页缺失重试耗尽抛错不把半份列表作为成功", async () =>
        {
            var calls = 0; using var http = Http((_, _) => { calls++; return Task.FromResult(Json("{\"data\":[],\"pagination\":{\"totalCount\":100}}")); });
            await Reject<InvalidDataException>(() => Client(http).GetFilesAsync(1, null, null)); Assert(calls == 3);
        });
        Test("CF单文件限流备用查询翻页能取到第51项之后", async () =>
        {
            using var http = Http((request, _) =>
            {
                if (!request.RequestUri!.Query.Contains("pageSize")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                return Task.FromResult(Json(request.RequestUri.Query.Contains("index=0")
                    ? "{\"data\":[{\"id\":1,\"fileName\":\"first.jar\"}],\"pagination\":{\"totalCount\":2}}"
                    : "{\"data\":[{\"id\":99,\"fileName\":\"late.jar\"}],\"pagination\":{\"totalCount\":2}}"));
            });
            Assert((await Client(http).GetFileAsync(7, 99))?.FileName == "late.jar");
        });
        foreach (var downloadUrl in new[] { false, true }) Test("CF单文件备用路径取消必须传播 " + downloadUrl, async () =>
        {
            using var cancellation = new CancellationTokenSource(); var calls = 0;
            using var http = Http((request, token) =>
            {
                calls++;
                if (downloadUrl && calls == 1) return Task.FromResult(Json("{\"data\":{\"id\":99,\"fileName\":\"fixture.jar\",\"downloadUrl\":null}}"));
                if (!downloadUrl && calls == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                cancellation.Cancel(); token.ThrowIfCancellationRequested(); return Task.FromResult(Json("{\"data\":[]}"));
            });
            await Reject<OperationCanceledException>(() => Client(http).GetFileAsync(1, 99, cancellation.Token)); Assert(calls == 2);
        });
        Test("CF专用下载地址优先且失败时仍可使用CDN规则", async () =>
        {
            foreach (var success in new[] { true, false })
            {
                using var http = Http((request, _) => Task.FromResult(!request.RequestUri!.AbsolutePath.EndsWith("download-url")
                    ? Json("{\"data\":{\"id\":99,\"fileName\":\"fixture.jar\",\"downloadUrl\":null}}")
                    : success ? Json("{\"data\":\"https://fixture.test/direct.jar\"}") : new HttpResponseMessage(HttpStatusCode.NotFound)));
                var file = await Client(http).GetFileAsync(1, 99); Assert(file is not null && (success ? file.DownloadUrl == "https://fixture.test/direct.jar" : file.DownloadUrl.StartsWith("https://mediafilez.forgecdn.net/")));
            }
        });
        Test("CF备用文件列表网络失败必须传播不能伪装没有文件", async () =>
        {
            using var http = Http((request, _) => Task.FromResult(new HttpResponseMessage(request.RequestUri!.Query.Length == 0 ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable)));
            await Reject<HttpRequestException>(() => Client(http).GetFileAsync(1, 99));
        });
        Test("CF取消后的空批量调用也不返回成功", async () =>
        {
            using var http = Http((_, _) => throw new Exception("不得发请求")); var client = Client(http); var token = new CancellationToken(true);
            await Reject<OperationCanceledException>(() => client.GetModsAsync([], token));
            await Reject<OperationCanceledException>(() => client.GetFilesBatchAsync([], token));
            await Reject<OperationCanceledException>(() => client.MatchFingerprintsAsync([], token));
        });
        check("CF解析可选坏字段不破坏有效项目并统一详情映射", () =>
        {
            using var document = JsonDocument.Parse("{\"id\":7,\"downloadCount\":\"bad\",\"logo\":{\"thumbnailUrl\":\"\",\"url\":\"https://fixture.test/icon\"},\"authors\":[null,{}, {\"name\":\"author\"}],\"links\":{\"websiteUrl\":\"https://fixture.test/project\"},\"fileName\":\"空 格.jar\",\"gameVersions\":[null,\"1.21\",\"NeoForge\",\"Client\",\"Server\"],\"dependencies\":[null,{\"modId\":8,\"relationType\":3}],\"hashes\":[{\"algo\":1,\"value\":\"bad\"}]}" );
            var detail = CurseForgeJson.Detail(document.RootElement)!; var file = CurseForgeJson.File(document.RootElement)!;
            Assert(detail.Downloads == 0 && detail.Author == "author" && detail.IconUrl!.EndsWith("/icon") && detail.WebsiteUrl.EndsWith("/project"));
            Assert(file.Sha1 is null && file.Loaders.SequenceEqual(["neoforge"]) && file.GameVersions.SequenceEqual(["1.21"]) && file.Dependencies.Single().ModId == 8 && file.DownloadUrl.EndsWith("%E7%A9%BA%20%E6%A0%BC.jar"));
            using var invalid = JsonDocument.Parse("{\"id\":\"7\"}"); Assert(CurseForgeJson.Detail(invalid.RootElement) is null && CurseForgeJson.File(invalid.RootElement) is null);
        });
        if (memoryOnly) return;
        Test("CF真实loopback请求完成Worker到镜像POST回退", async () =>
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
            var lines = new List<string>();
            var server = Task.Run(async () =>
            {
                for (var index = 0; index < 2; index++)
                {
                    using var socket = await listener.AcceptTcpClientAsync(); await using var stream = socket.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                    lines.Add((await reader.ReadLineAsync())!); var length = 0; string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line[15..].Trim());
                    var body = new char[length]; var offset = 0;
                    while (offset < length) { var read = await reader.ReadAsync(body.AsMemory(offset)); if (read == 0) throw new EndOfStreamException(); offset += read; }
                    Assert(new string(body) == "{\"modIds\":[7]}");
                    var json = index == 0 ? "{}" : "{\"data\":[{\"id\":7}]}";
                    var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {(index == 0 ? "503 Unavailable" : "200 OK")}\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}");
                    await stream.WriteAsync(bytes);
                }
            });
            using var http = new HttpClient(HttpUtil.NewHandler());
            var transport = new CurseForgeTransport(http, () => origin + "/worker", () => origin + "/mirror");
            using var document = await transport.RequestAsync("/mods", "{\"modIds\":[7]}", JsonValueKind.Array, default).WaitAsync(TimeSpan.FromSeconds(5));
            await server.WaitAsync(TimeSpan.FromSeconds(5)); Assert(lines.SequenceEqual(["POST /worker/mods HTTP/1.1", "POST /mirror/mods HTTP/1.1"]));
        });
        check("CF统一流式指纹与独立Murmur2参考及空白规则一致", () =>
        {
            var path = Path.Combine(root, "cf-fingerprint-fixture.jar");
            foreach (var size in new[] { 0, 1, 2, 3, 4, 81919, 81921, 200000 })
            {
                var data = Enumerable.Range(0, size).Select(i => (byte)(i * 31)).ToArray(); File.WriteAllBytes(path, data);
                var expected = Reference(data); Assert(CurseForgeClient.ComputeFingerprint(path) == expected && CurseForgeFingerprint.OfFile(path) == expected);
            }
        });
    }
    private static uint Reference(byte[] input)
    {
        var data = input.Where(value => value is not (9 or 10 or 13 or 32)).ToArray(); uint h = 1 ^ (uint)data.Length; const uint m = 0x5bd1e995; var offset = 0;
        while (offset + 4 <= data.Length)
        {
            uint k = (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24); k *= m; k ^= k >> 24; k *= m; h *= m; h ^= k; offset += 4;
        }
        if (offset < data.Length) { uint tail = 0; for (var i = offset; i < data.Length; i++) tail |= (uint)data[i] << (8 * (i - offset)); h ^= tail; h *= m; }
        h ^= h >> 13; h *= m; h ^= h >> 15; return h;
    }
    private static HttpClient Http(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => new(new Handler(send));
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static CurseForgeTransport Transport(HttpClient http, int maxBytes = 16 * 1024 * 1024) => new(http, () => "https://worker.test/v1", () => "https://mirror.test/v1", maxBytes: maxBytes);
    private static CurseForgeClient Client(HttpClient http) => new(new CurseForgeTransport(http, () => "", () => "https://mirror.test/v1"));
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token); }
    private sealed class NonSeekStream(byte[] bytes) : MemoryStream(bytes)
    { public override bool CanSeek => false; }
    private sealed class BlockedStream : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { await Task.Delay(Timeout.Infinite, cancellationToken); return 0; }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("CF客户端断言失败"); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new Exception("未拒绝 " + typeof(T).Name); }
}
