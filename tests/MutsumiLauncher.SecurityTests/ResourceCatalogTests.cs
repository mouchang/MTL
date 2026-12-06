using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class ResourceCatalogTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        var now = new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
        var key = new ResourceProjectKey(ResourcePlatform.Modrinth, "fixture");
        ModrinthProject Project(string id = "fixture") => new() { Id = id, Title = "original", Body = "body", Categories = ["library"], Loaders = ["fabric"], GameVersions = ["1.20.4"] };
        ModrinthVersion Version() => new()
        {
            Id = "version", ProjectId = "fixture", GameVersions = ["1.20.4"], Loaders = ["fabric"],
            Files = [new() { Filename = "mod.jar", Url = "https://example.invalid/mod.jar", Hashes = new() { Sha1 = "original", Sha512 = "sha512" } }],
            Dependencies = [new() { ProjectId = "dependency", VersionId = "pinned", FileName = "dep.jar", DependencyType = "required" }],
        };
        ResourceCache<ModrinthProject> Cache(int capacity = 2, IResourceCacheStore? store = null) => new(capacity, ResourceModels.Copy, p => p.Id.Length > 0, store, () => now);
        check("资源缓存输入输出深拷贝不共享项目列表", () =>
        {
            var cache = Cache(); var source = Project(); cache.SetAsync("one", source, default).GetAwaiter().GetResult();
            source.Title = "mutated"; source.Categories.Clear(); source.Loaders.Clear(); source.GameVersions.Clear();
            var copy = cache.Peek("one")!; Assert(copy.Title == "original" && copy.Categories.Single() == "library");
            copy.Categories.Clear(); copy.Title = "caller";
            Assert(cache.Peek("one")!.Title == "original" && cache.Peek("one")!.Categories.Count == 1);
        });
        check("资源缓存LRU上限及访问续顺序但不延长到期", () =>
        {
            var cache = Cache();
            foreach (var id in new[] { "one", "two" }) cache.SetAsync(id, Project(id), default).GetAwaiter().GetResult();
            Assert(cache.Peek("one") is not null); cache.SetAsync("three", Project("three"), default).GetAwaiter().GetResult();
            Assert(cache.Peek("two") is null && cache.Peek("one") is not null && cache.Peek("three") is not null);
            now += TimeSpan.FromHours(6); Assert(cache.Peek("one") is null && cache.Peek("three") is null);
        });
        check("资源缓存磁盘重载不延长原始到期时间", () =>
        {
            var store = new Store(); var first = Cache(store: store); first.SetAsync("one", Project(), default).GetAwaiter().GetResult();
            now += TimeSpan.FromHours(5); var second = Cache(store: store);
            Assert(second.GetAsync("one", default).GetAwaiter().GetResult()!.Title == "original");
            now += TimeSpan.FromHours(1); Assert(second.Peek("one") is null && Cache(store: store).GetAsync("one", default).GetAwaiter().GetResult() is null);
        });
        check("资源缓存损坏空值错误身份和未来到期均忽略", () =>
        {
            foreach (var json in new[] { "{broken", "null", "{}", JsonSerializer.Serialize(new { Key = "other", Expires = now.AddHours(1), Value = Project() }),
                JsonSerializer.Serialize(new { Key = "one", Expires = now.AddHours(7), Value = Project() }),
                JsonSerializer.Serialize(new { Key = "one", Expires = now.AddHours(1), Value = new { id = "fixture", categories = (string[]?)null } }) })
            {
                var store = new Store(); store.Values["one"] = json;
                Assert(Cache(store: store).GetAsync("one", default).GetAwaiter().GetResult() is null);
            }
        });
        check("资源缓存持久化失败不改变可用网络结果", () =>
        {
            var store = new Store { FailWrites = true }; var cache = Cache(store: store);
            cache.SetAsync("one", Project(), default).GetAwaiter().GetResult();
            Assert(cache.Peek("one")!.Title == "original");
        });
        check("资源缓存磁盘读取失败作为未命中允许网络重试", () =>
        {
            var catalog = new ResourceCatalog(new Backend { Project = (_, _) => Task.FromResult<ModrinthProject?>(Project()) }, new Store { FailReads = true });
            Assert(catalog.GetProjectAsync(key, default).GetAwaiter().GetResult()!.Id == "fixture");
        });
        check("资源缓存磁盘忽略取消的迟到响应不发布", () =>
        {
            var store = new Store(); Cache(store: store).SetAsync("one", Project(), default).GetAwaiter().GetResult();
            using var cancellation = new CancellationTokenSource();
            var completion = new TaskCompletionSource<string?>(); store.Read = (_, _) => completion.Task;
            var cache = Cache(store: store); var pending = cache.GetAsync("one", cancellation.Token);
            cancellation.Cancel(); completion.SetResult(store.Values["one"]);
            Cancelled(() => pending.GetAwaiter().GetResult()); Assert(cache.Peek("one") is null);
        });
        check("资源缓存慢磁盘不覆盖期间发布的新网络值", () =>
        {
            var store = new Store(); Cache(store: store).SetAsync("one", Project(), default).GetAwaiter().GetResult();
            var old = store.Values["one"]; var completion = new TaskCompletionSource<string?>(); store.Read = (_, _) => completion.Task;
            var cache = Cache(store: store); var pending = cache.GetAsync("one", default);
            var fresh = Project(); fresh.Title = "fresh"; cache.SetAsync("one", fresh, default).GetAwaiter().GetResult();
            completion.SetResult(old);
            Assert(pending.GetAwaiter().GetResult()!.Title == "fresh" && cache.Peek("one")!.Title == "fresh");
        });
        check("资源缓存迟到空磁盘响应也遵守取消", () =>
        {
            using var cancellation = new CancellationTokenSource(); var completion = new TaskCompletionSource<string?>();
            var store = new Store { Read = (_, _) => completion.Task }; var cache = Cache(store: store);
            var pending = cache.GetAsync("one", cancellation.Token); cancellation.Cancel(); completion.SetResult(null);
            Cancelled(() => pending.GetAwaiter().GetResult());
        });
        check("资源缓存预取消连内存命中也拒绝且不写磁盘", () =>
        {
            var store = new Store(); var cache = Cache(store: store); cache.SetAsync("one", Project(), default).GetAwaiter().GetResult();
            Cancelled(() => cache.GetAsync("one", new(true)).GetAwaiter().GetResult());
            Cancelled(() => cache.SetAsync("two", Project(), new(true)).GetAwaiter().GetResult());
            Assert(cache.Peek("two") is null && store.Values.Count == 1);
        });
        check("资源目录项目版本分类预取消均不访问接口", () =>
        {
            var backend = new Backend(); var catalog = new ResourceCatalog(backend);
            Cancelled(() => catalog.GetProjectAsync(key, new(true)).GetAwaiter().GetResult());
            Cancelled(() => catalog.GetProjectsAsync(key.Platform, [key.Id], "mod", new(true)).GetAwaiter().GetResult());
            Cancelled(() => catalog.GetVersionsAsync(key.Platform, key.Id, new(true)).GetAwaiter().GetResult());
            Cancelled(() => catalog.GetCategoriesAsync("mod", new(true)).GetAwaiter().GetResult());
            Assert(backend.Calls == 0);
        });
        check("资源目录忽略取消的项目响应不得发布缓存", () =>
        {
            using var cancellation = new CancellationTokenSource(); var completion = new TaskCompletionSource<ModrinthProject?>();
            var backend = new Backend { Project = (_, _) => completion.Task }; var catalog = new ResourceCatalog(backend);
            var pending = catalog.GetProjectAsync(key, cancellation.Token); cancellation.Cancel(); completion.SetResult(Project());
            Cancelled(() => pending.GetAwaiter().GetResult()); Assert(catalog.PeekProject(key) is null);
        });
        check("资源目录忽略取消的版本与批量响应不得发布缓存", () =>
        {
            using var cancellation = new CancellationTokenSource();
            var versions = new TaskCompletionSource<IReadOnlyList<ModrinthVersion>>();
            var projects = new TaskCompletionSource<IReadOnlyList<ModrinthProject>>();
            var backend = new Backend { Versions = (_, _, _) => versions.Task, Projects = (_, _, _, _) => projects.Task };
            var catalog = new ResourceCatalog(backend);
            var a = catalog.GetVersionsAsync(key.Platform, key.Id, cancellation.Token);
            var b = catalog.GetProjectsAsync(key.Platform, [key.Id], "mod", cancellation.Token);
            cancellation.Cancel(); versions.SetResult([Version()]); projects.SetResult([Project()]);
            Cancelled(() => a.GetAwaiter().GetResult()); Cancelled(() => b.GetAwaiter().GetResult());
            Assert(catalog.PeekProject(key) is null && catalog.PeekVersions(key.Platform, key.Id) is null);
        });
        check("资源目录并发同项目一个调用取消不影响另一个调用", () =>
        {
            using var cancellation = new CancellationTokenSource(); var cancelled = new TaskCompletionSource<ModrinthProject?>();
            var current = new TaskCompletionSource<ModrinthProject?>(); var calls = 0;
            var backend = new Backend { Project = (_, _) => ++calls == 1 ? cancelled.Task : current.Task };
            var catalog = new ResourceCatalog(backend);
            var first = catalog.GetProjectAsync(key, cancellation.Token); var second = catalog.GetProjectAsync(key, default);
            cancellation.Cancel(); current.SetResult(Project()); Assert(second.GetAwaiter().GetResult()!.Title == "original");
            var old = Project(); old.Title = "cancelled"; cancelled.SetResult(old); Cancelled(() => first.GetAwaiter().GetResult());
            Assert(catalog.PeekProject(key)!.Title == "original");
        });
        check("资源目录版本缓存隔离文件哈希依赖和嵌套标签", () =>
        {
            var source = Version(); var backend = new Backend { Versions = (_, _, _) => Task.FromResult<IReadOnlyList<ModrinthVersion>>([source]) };
            var catalog = new ResourceCatalog(backend); var first = catalog.GetVersionsAsync(key.Platform, key.Id, default).GetAwaiter().GetResult().Single();
            source.Files[0].Hashes!.Sha1 = "backend-mutated"; first.Files[0].Hashes!.Sha1 = "caller-mutated";
            first.Dependencies.Clear(); first.Loaders.Clear(); first.GameVersions.Clear();
            var cached = catalog.PeekVersions(key.Platform, key.Id)!.Single();
            Assert(cached.Files[0].Hashes!.Sha1 == "original" && cached.Files[0].Hashes!.Sha512 == "sha512"
                && cached.Dependencies.Single().VersionId == "pinned" && cached.Loaders.Single() == "fabric" && cached.GameVersions.Single() == "1.20.4");
        });
        check("资源目录空版本不缓存允许下一次重试", () =>
        {
            var attempts = 0; var backend = new Backend { Versions = (_, _, _) => Task.FromResult<IReadOnlyList<ModrinthVersion>>(++attempts == 1 ? [] : [Version()]) };
            var catalog = new ResourceCatalog(backend);
            Assert(catalog.GetVersionsAsync(key.Platform, key.Id, default).GetAwaiter().GetResult().Count == 0);
            Assert(catalog.PeekVersions(key.Platform, key.Id) is null);
            Assert(catalog.GetVersionsAsync(key.Platform, key.Id, default).GetAwaiter().GetResult().Count == 1 && attempts == 2);
        });
        check("资源目录平台类型及大小写ID身份相互隔离", () =>
        {
            var backend = new Backend { Project = (input, _) => Task.FromResult<ModrinthProject?>(new() { Id = input.Id, Title = input.Platform + input.ProjectType + input.Id }) };
            var catalog = new ResourceCatalog(backend);
            foreach (var input in new[] { key, key with { Platform = ResourcePlatform.CurseForge }, key with { ProjectType = "modpack" }, key with { Id = "Fixture" } })
                catalog.GetProjectAsync(input, default).GetAwaiter().GetResult();
            Assert(backend.Calls == 4 && catalog.PeekProject(key)!.Title == "Modrinthmodfixture");
        });
        check("资源目录批量去重过滤未请求项目且摘要不遮蔽完整详情", () =>
        {
            var backend = new Backend
            {
                Projects = (_, ids, type, _) => { Assert(ids.SequenceEqual(["fixture"]) && type == "mod"); return Task.FromResult<IReadOnlyList<ModrinthProject>>([new() { Id = "fixture", Title = "summary" }, new() { Id = "unrequested" }]); },
                Project = (_, _) => Task.FromResult<ModrinthProject?>(Project()),
            };
            var catalog = new ResourceCatalog(backend);
            var batch = catalog.GetProjectsAsync(key.Platform, ["fixture", "fixture", " "], "mod", default).GetAwaiter().GetResult();
            Assert(batch.Count == 1 && catalog.PeekProject(key)!.Title == "summary");
            batch["fixture"].Title = "mutated"; Assert(catalog.PeekProject(key)!.Title == "summary");
            Assert(catalog.GetProjectAsync(key, default).GetAwaiter().GetResult()!.Body == "body");
            Assert(catalog.PeekProject(key)!.Title == "original" && backend.Calls == 2);
        });
        check("资源目录批量失败仍返回已缓存项目且下次可补齐", () =>
        {
            var fail = true; var backend = new Backend { Project = (input, _) => Task.FromResult<ModrinthProject?>(Project(input.Id)),
                Projects = (_, ids, _, _) => fail ? throw new IOException("fixture") : Task.FromResult<IReadOnlyList<ModrinthProject>>(ids.Select(id => Project(id)).ToArray()) };
            var catalog = new ResourceCatalog(backend); catalog.GetProjectAsync(key, default).GetAwaiter().GetResult();
            Assert(catalog.GetProjectsAsync(key.Platform, [key.Id, "missing"], "mod", default).GetAwaiter().GetResult().Count == 1);
            fail = false; Assert(catalog.GetProjectsAsync(key.Platform, [key.Id, "missing"], "mod", default).GetAwaiter().GetResult().Count == 2);
        });
        check("资源目录摘要磁盘重载仍允许独立获取完整详情", () =>
        {
            var store = new Store(); var backend = new Backend { Projects = (_, _, _, _) => Task.FromResult<IReadOnlyList<ModrinthProject>>([new() { Id = "fixture", Title = "summary" }]),
                Project = (_, _) => Task.FromResult<ModrinthProject?>(Project()) };
            var first = new ResourceCatalog(backend, store); first.GetProjectsAsync(key.Platform, [key.Id], "mod", default).GetAwaiter().GetResult();
            var second = new ResourceCatalog(backend, store);
            Assert(second.GetProjectsAsync(key.Platform, [key.Id], "mod", default).GetAwaiter().GetResult()[key.Id].Title == "summary" && backend.Calls == 1);
            Assert(second.GetProjectAsync(key, default).GetAwaiter().GetResult()!.Body == "body" && backend.Calls == 2);
        });
        check("资源目录分类列表复制且六小时后重新读取", () =>
        {
            var categories = new List<string> { "library" }; var backend = new Backend { Categories = (_, _) => Task.FromResult<IReadOnlyList<string>>(categories) };
            var catalog = new ResourceCatalog(backend, clock: () => now);
            var result = (List<string>)catalog.GetCategoriesAsync("mod", default).GetAwaiter().GetResult(); result.Clear(); categories.Clear();
            Assert(catalog.GetCategoriesAsync("mod", default).GetAwaiter().GetResult().Single() == "library" && backend.Calls == 1);
            now += TimeSpan.FromHours(6); Assert(catalog.GetCategoriesAsync("mod", default).GetAwaiter().GetResult().Count == 0 && backend.Calls == 2);
        });
        check("资源模型CF摘要保留slug更新时间和项目类型", () =>
        {
            var mod = new CurseForgeMod(12, "name", "real-slug", "summary", "icon", "author", 42, now);
            var project = ResourceModels.Project(mod, "shader"); var hit = ResourceModels.Hit(mod, "shader");
            Assert(project.Slug == "real-slug" && project.Updated == now && project.ProjectType == "shader" && hit.Hit.Author == "author" && hit.Updated == now);
            var detail = ResourceModels.Project(new CurseForgeModDetail(12, "name", "summary", null, "author", 42, now, "https://example.invalid/real-slug/"), "shader");
            Assert(detail.Slug == "real-slug" && detail.SourceUrl!.EndsWith('/'));
        });
        check("资源模型CF文件映射哈希测试版且重复依赖required优先", () =>
        {
            var version = ResourceModels.Version(new(123, "file.jar", "display", "https://example.invalid/file", "sha", 42, "beta", now,
                ["1.20.4"], ["fabric"], [new(1, 2), new(1, 3), new(2, 2), new(3, 1)]));
            Assert(version.Id == "123" && version.VersionType == "beta" && version.DatePublished == now && version.Files.Single().Hashes!.Sha1 == "sha");
            Assert(version.Dependencies.Count == 2 && version.Dependencies[0].DependencyType == "required" && version.Dependencies[1].DependencyType == "optional");
        });
        check("资源缓存并行读写始终返回独立完整快照", () =>
        {
            var cache = Cache(8);
            Parallel.For(0, 500, index =>
            {
                var id = "key" + index % 16; cache.SetAsync(id, Project(id), default).GetAwaiter().GetResult();
                var value = cache.Peek(id); if (value is null) return;
                Assert(value.Id == id && value.Categories.Single() == "library"); value.Categories.Clear();
            });
        });
        if (memoryOnly) return;
        var directory = Path.Combine(root, "resource-disk");
        check("资源磁盘缓存真实往返无临时文件残留且内存到期不被重置", () =>
        {
            var store = new ResourceDiskCache(() => directory); var first = new ResourceCatalog(new Backend { Project = (_, _) => Task.FromResult<ModrinthProject?>(Project()) }, store);
            first.GetProjectAsync(key, default).GetAwaiter().GetResult();
            var backend = new Backend { Project = (_, _) => throw new Exception("不应访问网络") }; var second = new ResourceCatalog(backend, store);
            Assert(second.GetProjectAsync(key, default).GetAwaiter().GetResult()!.Body == "body" && backend.Calls == 0);
            Assert(Directory.GetFiles(directory, "*.tmp").Length == 0);
        });
        check("资源磁盘读写路径解析和文件操作不在调用线程", () =>
        {
            var caller = Environment.CurrentManagedThreadId;
            var store = new ResourceDiskCache(() => { Assert(Environment.CurrentManagedThreadId != caller); return directory; });
            store.WriteAsync("thread", "fixture", default).GetAwaiter().GetResult();
            Assert(store.ReadAsync("thread", default).GetAwaiter().GetResult() == "fixture");
        });
        check("资源磁盘缓存完整键散列避免标点及平台类型碰撞", () =>
        {
            var store = new ResourceDiskCache(() => directory);
            var paths = new[] { "project-Modrinth-ab", "project-Modrinth-a:b", "project-CurseForge-ab", "../escape" }.Select(store.PathFor).ToArray();
            Assert(paths.Distinct().Count() == 4 && paths.All(path => Path.GetDirectoryName(path) == directory));
        });
        check("资源磁盘缓存过期未来时间和超大文件不加载", () =>
        {
            var store = new ResourceDiskCache(() => directory); store.WriteAsync("age", "fixture", default).GetAwaiter().GetResult();
            var path = store.PathFor("age"); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-7));
            Assert(store.ReadAsync("age", default).GetAwaiter().GetResult() is null);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1)); Assert(store.ReadAsync("age", default).GetAwaiter().GetResult() is null);
            using (var stream = new FileStream(path, FileMode.Create)) stream.SetLength(32 * 1024 * 1024 + 1);
            Assert(store.ReadAsync("age", default).GetAwaiter().GetResult() is null);
        });
        check("资源磁盘缓存并发原子写不会产生半份JSON", () =>
        {
            var store = new ResourceDiskCache(() => directory);
            store.WriteAsync("concurrent", "{\"value\":0}", default).GetAwaiter().GetResult();
            Parallel.For(0, 50, index =>
            {
                store.WriteAsync("concurrent", "{\"value\":" + index + "}", default).GetAwaiter().GetResult();
                using var json = JsonDocument.Parse(store.ReadAsync("concurrent", default).GetAwaiter().GetResult()!);
                Assert(json.RootElement.GetProperty("value").GetInt32() >= 0);
            });
            Assert(Directory.GetFiles(directory, "*.tmp").Length == 0);
        });
        check("资源磁盘缓存预取消不创建目录或文件", () =>
        {
            var missing = Path.Combine(root, "resource-cancelled-cache"); var store = new ResourceDiskCache(() => missing);
            Cancelled(() => store.WriteAsync("one", "fixture", new(true)).GetAwaiter().GetResult());
            Cancelled(() => store.ReadAsync("one", new(true)).GetAwaiter().GetResult()); Assert(!Directory.Exists(missing));
        });
        check("资源磁盘缓存迁移期间不读写且内存结果仍可用", () =>
        {
            var missing = Path.Combine(root, "resource-migrating-cache"); var store = new ResourceDiskCache(() => missing);
            var cache = Cache(store: store);
            using var migration = DataOperationGate.EnterMigration();
            cache.SetAsync("one", Project(), default).GetAwaiter().GetResult();
            Assert(cache.Peek("one") is not null && !Directory.Exists(missing));
            Assert(Cache(store: store).GetAsync("one", default).GetAwaiter().GetResult() is null);
        });
        check("资源磁盘缓存拒绝目录及文件符号链接", () =>
        {
            var outside = Path.Combine(root, "resource-outside"); Directory.CreateDirectory(outside);
            var link = Path.Combine(root, "resource-link"); Directory.CreateSymbolicLink(link, outside);
            var store = new ResourceDiskCache(() => link);
            try { Reject(() => store.WriteAsync("one", "bad", default).GetAwaiter().GetResult()); }
            finally { Directory.Delete(link); }
            store = new ResourceDiskCache(() => directory); var target = Path.Combine(outside, "unchanged.json"); File.WriteAllText(target, "original");
            var path = store.PathFor("file-link"); File.CreateSymbolicLink(path, target);
            try
            {
                Reject(() => store.WriteAsync("file-link", "bad", default).GetAwaiter().GetResult());
                Reject(() => store.ReadAsync("file-link", default).GetAwaiter().GetResult());
                Assert(File.ReadAllText(target) == "original");
            }
            finally { File.Delete(path); }
        });
    }

    private sealed class Store : IResourceCacheStore
    {
        internal ConcurrentDictionary<string, string> Values = new();
        internal bool FailWrites;
        internal bool FailReads;
        internal Func<string, CancellationToken, Task<string?>>? Read;
        public Task<string?> ReadAsync(string key, CancellationToken token)
        {
            if (FailReads) throw new IOException("fixture");
            return Read is not null ? Read(key, token) : Task.FromResult(Values.TryGetValue(key, out var value) ? value : null);
        }
        public Task WriteAsync(string key, string json, CancellationToken token) { if (FailWrites) throw new IOException("fixture"); Values[key] = json; return Task.CompletedTask; }
    }
    private sealed class Backend : IResourceCatalogBackend
    {
        internal int Calls;
        internal Func<ResourceProjectKey, CancellationToken, Task<ModrinthProject?>> Project = (_, _) => Task.FromResult<ModrinthProject?>(null);
        internal Func<ResourcePlatform, IReadOnlyList<string>, string, CancellationToken, Task<IReadOnlyList<ModrinthProject>>> Projects = (_, _, _, _) => Task.FromResult<IReadOnlyList<ModrinthProject>>([]);
        internal Func<ResourcePlatform, string, CancellationToken, Task<IReadOnlyList<ModrinthVersion>>> Versions = (_, _, _) => Task.FromResult<IReadOnlyList<ModrinthVersion>>([]);
        internal Func<string, CancellationToken, Task<IReadOnlyList<string>>> Categories = (_, _) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<ModrinthProject?> ProjectAsync(ResourceProjectKey key, CancellationToken token) { Calls++; return Project(key, token); }
        public Task<IReadOnlyList<ModrinthProject>> ProjectsAsync(ResourcePlatform platform, IReadOnlyList<string> ids, string type, CancellationToken token) { Calls++; return Projects(platform, ids, type, token); }
        public Task<IReadOnlyList<ModrinthVersion>> VersionsAsync(ResourcePlatform platform, string id, CancellationToken token) { Calls++; return Versions(platform, id, token); }
        public Task<IReadOnlyList<string>> CategoriesAsync(string type, CancellationToken token) { Calls++; return Categories(type, token); }
    }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("资源目录断言失败"); }
    private static void Cancelled(Action action) { try { action(); } catch (OperationCanceledException) { return; } throw new Exception("未取消"); }
    private static void Reject(Action action) { try { action(); } catch (InvalidDataException) { return; } throw new Exception("未拒绝链接"); }
}
