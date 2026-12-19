using System.IO;
using MutsumiLauncher.Services;
using MutsumiLauncher.ViewModels;

internal static class ResourcePresentationTests
{
    internal static void Run(Action<string, Action> check)
    {
        ModrinthVersion Version(string id, string game, string loader, int day = 1) => new()
        {
            Id = id, Name = id, GameVersions = [game], Loaders = [loader], DatePublished = new(2026, 1, day, 0, 0, 0, TimeSpan.Zero),
            Files = [new() { Filename = id + ".jar", Url = "https://example.invalid/" + id, Size = 3, Hashes = new() { Sha1 = "fixture-sha" } }],
        };
        check("资源目录按版本与加载器组合筛选且按发布时间降序", () =>
        {
            var catalog = new ResourceVersionCatalog([Version("old", "1.20.4", "fabric"), Version("new", "1.20.4", "fabric", 3),
                Version("forge", "1.20.4", "forge", 2), Version("other", "1.21", "fabric")], "mod");
            Assert(catalog.Filter("1.20.4", "FABRIC").Select(entry => entry.Version.Id).SequenceEqual(["new", "old"]));
            Assert(catalog.Filter(null, null).Count == 4 && catalog.Filter("1.20.4", "").Count == 3);
            Assert(catalog.Filter("1.20", null).Count == 0 && catalog.Filter(null, "neoforge").Count == 0);
        });
        check("资源目录主文件优先且跳过无文件版本", () =>
        {
            var version = Version("primary", "1.21", "fabric");
            version.Files.Add(new() { Filename = "primary.jar", Primary = true });
            var catalog = new ResourceVersionCatalog([version, new() { GameVersions = ["1.20.4"] }], "mod");
            Assert(catalog.Filter(null, null).Single().File.Filename == "primary.jar" && catalog.Supports("1.20.4"));
        });
        check("资源目录加载器正规化去重排除Quilt且按钮固定顺序", () =>
        {
            var version = Version("loaders", "1.21", " Forge ");
            version.Loaders.AddRange(["FABRIC", "forge", "NeoForge", "Quilt", "", " custom "]);
            var catalog = new ResourceVersionCatalog([version], "mod");
            Assert(catalog.Loaders.SequenceEqual(["fabric", "forge", "neoforge", "custom"]));
            Assert(catalog.Filter(null, "quilt").Count == 0 && catalog.Filter(null, "forge").Count == 1);
        });
        check("资源目录缺失加载器沿用首次声明而非排序后首项", () =>
        {
            var missing = Version("missing", "1.21", "");
            var catalog = new ResourceVersionCatalog([Version("forge", "1.21", "forge"), Version("fabric", "1.21", "fabric"), missing], "modpack");
            Assert(catalog.Filter(null, "forge").Select(entry => entry.Version.Id).Contains("missing"));
            Assert(!catalog.Filter(null, "fabric").Select(entry => entry.Version.Id).Contains("missing"));
        });
        check("资源目录游戏标签保留快照且整包遵循已有单版本口径", () =>
        {
            var versions = new[] { Version("one", "1.20.4", "fabric"), Version("two", "1.21", "fabric"), Version("snapshot", "26w01a", "fabric") };
            Assert(new ResourceVersionCatalog(versions, "mod").GameVersions.SequenceEqual(["26w01a", "1.21", "1.20.4"]));
            Assert(new ResourceVersionCatalog(versions, "modpack").GameVersions.SequenceEqual(["1.21"]));
        });
        check("资源目录隔离接口缓存模型和嵌套列表哈希依赖", () =>
        {
            var version = Version("before", "1.21", "fabric"); version.Dependencies.Add(new() { ProjectId = "original" });
            var catalog = new ResourceVersionCatalog([version], "mod");
            version.Name = "after"; version.Loaders.Clear(); version.GameVersions.Clear(); version.Files[0].Hashes!.Sha1 = "changed";
            version.Files[0].Url = "changed"; version.Dependencies[0].ProjectId = "changed"; version.Files.Clear();
            var entry = catalog.Filter("1.21", "fabric").Single();
            Assert(entry.Version.Name == "before" && entry.File.Hashes!.Sha1 == "fixture-sha" && entry.File.Url.EndsWith("before")
                && entry.Version.Dependencies.Single().ProjectId == "original");
        });
        check("资源目录空响应可安全显示且不同筛选不复用旧结果", () =>
        {
            Assert(ResourceVersionCatalog.Empty.Filter(null, null).Count == 0 && ResourceVersionCatalog.Empty.Loaders.Count == 0);
            var catalog = new ResourceVersionCatalog([Version("fixture", "1.21", "fabric")], "mod");
            var first = catalog.Filter("1.21", "fabric");
            Assert(catalog.Filter("1.20.4", "forge").Count == 0 && first.Count == 1);
        });
        check("资源行共享冻结画刷并保留测试版文案与加载器名称兜底", () =>
        {
            var version = Version("NeoForge fixture", "1.21", ""); version.Loaders.Clear(); version.VersionType = "beta";
            var row = new ModrinthFileRow { Version = version, File = version.Files[0] };
            var other = new ModrinthFileRow { Version = version, File = version.Files[0] };
            Assert(row.LoaderInitial == "N" && row.LoaderBrush.IsFrozen && ReferenceEquals(row.LoaderBrush, other.LoaderBrush) && row.Subtitle.Contains("测试版"));
            Assert(new ModrinthFileRow { Version = new(), File = new(), ProjectType = "modpack" }.LoaderInitial == "包");
        });
        var root = Path.GetFullPath("resource-location-fixture");
        ResourceInstallContext Context(string type, string? target = null, string? selected = null) => new(type, target, selected, root, Path.Combine(root, "downloads"));
        check("安装位置明确实例按资源类型选择目录且不退回当前实例", () =>
        {
            var service = new ResourceInstallLocation(id => Path.Combine(root, id), _ => false);
            foreach (var (type, folder) in new[] { ("mod", "mods"), ("resourcepack", "resourcepacks"), ("shader", "shaderpacks"), ("datapack", "datapacks") })
                Assert(service.Resolve(Context(type, "target", "selected")) == Path.Combine(root, "target", folder));
        });
        check("安装位置当前实例跟随实例解析器隔离规则并保留根目录兜底", () =>
        {
            var service = new ResourceInstallLocation(_ => Path.Combine(root, "resolved-shared"), _ => true);
            Assert(service.Resolve(Context("mod", selected: "selected")) == Path.Combine(root, "resolved-shared", "mods"));
            service = new(_ => Path.Combine(root, "missing"), _ => false);
            Assert(service.Resolve(Context("shader", selected: "selected")) == Path.Combine(root, "shaderpacks"));
        });
        check("安装整合包只选择下载根目录不解析实例", () =>
        {
            var service = new ResourceInstallLocation(_ => throw new Exception("不应读取实例"));
            Assert(service.Resolve(Context("modpack", "target", "selected")) == Path.Combine(root, "downloads"));
        });
        check("搜索卡片切换来源刷新译名标题标签和图标占位通知", () =>
        {
            var card = new SearchResultCard([new(new() { Title = "one", ProjectType = "mod" }, ResourcePlatform.Modrinth, default),
                new(new() { Title = "two", ProjectType = "mod" }, ResourcePlatform.CurseForge, default)], item => "中文-" + item.Title);
            var changed = new HashSet<string?>(); card.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            card.Select(ResourcePlatform.CurseForge);
            Assert(card.PrimaryTitle == "中文-two" && card.SecondaryTitle == "two" && changed.Contains(nameof(card.PrimaryTitle)) && changed.Contains(nameof(card.TagsText)));
            changed.Clear(); card.Current.IconPath = "fixture-icon";
            Assert(changed.Contains(nameof(card.PlaceholderVisibility)));
            card.ChineseTitle = "override"; card.Select(ResourcePlatform.Modrinth);
            Assert(card.PrimaryTitle == "中文-one"); card.Select(ResourcePlatform.CurseForge); Assert(card.PrimaryTitle == "override");
        });
        check("本地整包导入失败重试固定文件不依赖页面且成功通知一次", () =>
        {
            var attempts = 0; var installed = 0;
            void Installed(string id) { Assert(id == "imported"); installed++; }
            var service = new ResourceInstallation(import: (path, _, _) =>
            {
                Assert(path == "fixed-pack"); RejectMigration();
                if (++attempts == 1) throw new IOException("fixture failure");
                return Task.FromResult("imported");
            });
            var task = DownloadCenter.Begin("fixture-local-import");
            ResourceInstallation.InstanceInstalled += Installed;
            var existing = DownloadCenter.Tasks.ToHashSet();
            try
            {
                var result = service.ImportAsync(task, new("fixed-pack")).GetAwaiter().GetResult();
                Assert(!result.Succeeded && task.State == DownloadTaskState.Failed && installed == 0);
                DownloadCenter.RetryAsync(task).GetAwaiter().GetResult();
                Assert(attempts == 2 && installed == 1 && DownloadCenter.Tasks.Except(existing).Single().State == DownloadTaskState.Succeeded);
                using var migration = DataOperationGate.EnterMigration();
            }
            finally
            {
                ResourceInstallation.InstanceInstalled -= Installed;
                foreach (var added in DownloadCenter.Tasks.Except(existing).ToArray()) DownloadCenter.Tasks.Remove(added);
                DownloadCenter.Tasks.Remove(task);
            }
        });
        check("本地整包导入预取消不读取文件或发布成功", () =>
        {
            var calls = 0;
            var service = new ResourceInstallation(import: (_, _, _) => { calls++; return Task.FromResult("bad"); });
            var task = DownloadCenter.Begin("fixture-cancel-import");
            try
            {
                DownloadCenter.Cancel(task);
                var result = service.ImportAsync(task, new("fixed-pack")).GetAwaiter().GetResult();
                Assert(result.Cancelled && calls == 0 && task.State == DownloadTaskState.Cancelled);
            }
            finally { DownloadCenter.Tasks.Remove(task); }
        });
        check("搜索版本筛选优先正式版去重限量且保留手输快照", () =>
        {
            var tags = Enumerable.Range(0, 100).Select(i => new ModrinthGameVersion { Version = "1." + i, VersionType = "release" }).ToList();
            tags.Insert(0, new() { Version = "26w01a", VersionType = "snapshot" });
            var versions = ResourceSearchFilters.Versions(tags, "26w01a");
            Assert(versions.Count == 81 && versions[0] == "1.0" && versions[^1] == "26w01a");
            Assert(ResourceSearchFilters.Versions([new() { Version = "26w01a", VersionType = "snapshot" }], null).Single() == "26w01a");
        });
        check("搜索分类筛选去重且排除隐藏分类", () =>
        {
            var result = ResourceSearchFilters.Categories(["library", "library", "fabric"]);
            Assert(result.Select(option => option.Value).Distinct().Count() == result.Count);
            Assert(result.All(option => CategoryNames.IsVisible(option.Value) && option.Label == CategoryNames.Chinese(option.Value)));
        });
        check("本地整包导入运行中取消释放租约且不发布完成", () =>
        {
            var task = DownloadCenter.Begin("fixture-running-cancel");
            var service = new ResourceInstallation(import: (_, _, token) => Task.FromCanceled<string>(Cancel(token)));
            CancellationToken Cancel(CancellationToken token) { task.Cancellation.Cancel(); return token; }
            try
            {
                var result = service.ImportAsync(task, new("fixed-pack")).GetAwaiter().GetResult();
                Assert(result.Cancelled && task.State == DownloadTaskState.Cancelled);
                using var migration = DataOperationGate.EnterMigration();
            }
            finally { DownloadCenter.Tasks.Remove(task); }
        });
        check("本地整包导入完成后排队旧进度不覆盖终态", () =>
        {
            var previous = SynchronizationContext.Current;
            var queue = new QueuedContext();
            var task = DownloadCenter.Begin("fixture-late-import-progress");
            try
            {
                SynchronizationContext.SetSynchronizationContext(queue);
                var service = new ResourceInstallation(import: (_, progress, _) =>
                {
                    progress.Report(new(10, "late-old-progress")); return Task.FromResult("imported-fixture");
                });
                var result = service.ImportAsync(task, new("fixed-pack")).GetAwaiter().GetResult();
                queue.Drain();
                Assert(result.Succeeded && task.State == DownloadTaskState.Succeeded && task.Percent == 100 && !task.Status.Contains("late-old"));
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); DownloadCenter.Tasks.Remove(task); }
        });
        check("本地整包导入持有租约直到异步提交完成", () =>
        {
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = new ResourceInstallation(import: (_, _, _) => completion.Task);
            var task = DownloadCenter.Begin("fixture-pending-import");
            try
            {
                var pending = service.ImportAsync(task, new("fixed-pack"));
                Assert(!pending.IsCompleted && task.State == DownloadTaskState.Running);
                RejectMigration();
                completion.SetResult("committed-fixture");
                Assert(pending.GetAwaiter().GetResult().Instance == "committed-fixture");
                using var migration = DataOperationGate.EnterMigration();
            }
            finally { completion.TrySetResult("committed-fixture"); DownloadCenter.Tasks.Remove(task); }
        });
        check("本地整包导入在独占迁移期间拒绝开始", () =>
        {
            var calls = 0;
            var service = new ResourceInstallation(import: (_, _, _) => { calls++; return Task.FromResult("bad"); });
            var task = DownloadCenter.Begin("fixture-blocked-import");
            try
            {
                using var migration = DataOperationGate.EnterMigration();
                var result = service.ImportAsync(task, new("fixed-pack")).GetAwaiter().GetResult();
                Assert(!result.Succeeded && calls == 0 && task.State == DownloadTaskState.Failed);
            }
            finally { DownloadCenter.Tasks.Remove(task); }
        });
    }

    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));
        internal void Drain() { while (_queue.TryDequeue(out var work)) work.Callback(work.State); }
    }

    private static void RejectMigration()
    {
        try { using var migration = DataOperationGate.EnterMigration(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("导入必须持有数据租约");
    }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("资源展示断言失败"); }
}
