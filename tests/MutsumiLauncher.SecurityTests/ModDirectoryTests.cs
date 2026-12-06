using System.IO;
using System.Windows.Threading;
using MutsumiLauncher.Controls;
using MutsumiLauncher.Services;
using MutsumiLauncher.ViewModels;

internal static class ModDirectoryTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        var directory = Path.Combine(root, "catalog", "mods");
        var request = new ModDirectoryRequest("fixture", directory);
        InstanceInfo Info(string id) => new() { Name = id, VersionId = id, GameVersion = "1.20.4", Loader = "Fabric", Path = directory, ModCount = 0 };
        ModDirectoryCatalog Catalog(IEnumerable<string> names, Dictionary<string, ModUpdateCache.Entry>? cache = null)
            => new(_ => names.Select(name => Path.Combine(directory, name)), _ => cache ?? [], Info);
        ModUpdateCache.Entry Entry(string? sha = "fixture-sha") => new("id", "update", "2", DateTimeOffset.UtcNow,
            "https://example.invalid/mod.jar", "new.jar", 1, sha, "beta", ["https://example.invalid/alternate.jar"]);

        check("Mod目录快照筛选扩展名大小写保留禁用并排序", () =>
        {
            var result = Catalog(["z.JAR", "a.jar.disabled", "b.JAR.DISABLED", "ignore.jar.tmp", "notes.txt"]).LoadAsync(request, default).GetAwaiter().GetResult();
            Assert(result.Request == request && result.GameVersion == "1.20.4" && result.Loader == "Fabric");
            Assert(result.Files.Select(entry => entry.DisplayName).SequenceEqual(["a", "b", "z"]));
            Assert(!result.Files[0].Enabled && result.Files[2].Enabled);
        });
        check("Mod目录读取实例缓存及枚举均不占用调用线程", () =>
        {
            var caller = Environment.CurrentManagedThreadId;
            var service = new ModDirectoryCatalog(_ => { Assert(Environment.CurrentManagedThreadId != caller); return []; },
                _ => { Assert(Environment.CurrentManagedThreadId != caller); return []; }, id => { Assert(Environment.CurrentManagedThreadId != caller); return Info(id); });
            Assert(service.LoadAsync(request, default).GetAwaiter().GetResult().Files.Count == 0);
        });
        check("Mod目录预取消不访问实例缓存或文件", () =>
        {
            var service = new ModDirectoryCatalog(_ => throw new Exception("files"), _ => throw new Exception("cache"), _ => throw new Exception("info"));
            Cancelled(() => service.LoadAsync(request, new(true)).GetAwaiter().GetResult());
        });
        check("Mod目录枚举中取消不发布部分结果", () =>
        {
            using var cancellation = new CancellationTokenSource();
            IEnumerable<string> Files() { yield return Path.Combine(directory, "one.jar"); cancellation.Cancel(); yield return Path.Combine(directory, "two.jar"); }
            var service = new ModDirectoryCatalog(_ => Files(), _ => [], Info);
            Cancelled(() => service.LoadAsync(request, cancellation.Token).GetAwaiter().GetResult());
        });
        check("Mod目录缓存读取期间取消不再启动枚举", () =>
        {
            using var cancellation = new CancellationTokenSource();
            var service = new ModDirectoryCatalog(_ => throw new Exception("不应枚举"), _ => { cancellation.Cancel(); return []; }, Info);
            Cancelled(() => service.LoadAsync(request, cancellation.Token).GetAwaiter().GetResult());
        });
        check("Mod目录旧扫描晚于新扫描完成不取得发布权", () =>
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var operations = new LatestOperation();
            var service = new ModDirectoryCatalog(_ => [], _ => [], id =>
            {
                if (id == "old") { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException(); }
                return Info(id);
            });
            var old = operations.Begin();
            var pending = service.LoadAsync(request with { Instance = "old" }, old.Token);
            try
            {
                Assert(entered.Wait(TimeSpan.FromSeconds(5)));
                var current = operations.Begin();
                Assert(service.LoadAsync(request with { Instance = "new" }, current.Token).GetAwaiter().GetResult().Request.Instance == "new");
                Assert(current.IsCurrent && !old.IsCurrent);
            }
            finally { release.Set(); }
            Cancelled(() => pending.GetAwaiter().GetResult());
        });
        check("Mod目录缓存按完整禁用文件名匹配且快照复制备用源", () =>
        {
            var urls = new List<string> { "https://example.invalid/original" };
            var cache = new Dictionary<string, ModUpdateCache.Entry> { ["a.jar.disabled"] = Entry() with { AlternateUrls = urls } };
            var result = Catalog(["a.jar", "a.jar.disabled"], cache).LoadAsync(request, default).GetAwaiter().GetResult();
            urls.Clear(); cache.Clear();
            Assert(result.Files.Single(entry => entry.Enabled).Update is null);
            var item = ModListPresentation.Create(result.Files.Single(entry => !entry.Enabled));
            Assert(item.Update?.VersionType == "beta" && item.Update.Files.Single().Hashes?.Sha1 == "fixture-sha"
                && item.ExtraDownloadUrls.Single().EndsWith("original"));
        });
        check("Mod目录无哈希更新不合并备用源且空下载地址不恢复", () =>
        {
            var result = Catalog(["a.jar", "b.jar"], new() { ["a.jar"] = Entry(null), ["b.jar"] = Entry() with { DownloadUrl = " " } })
                .LoadAsync(request, default).GetAwaiter().GetResult();
            Assert(ModListPresentation.Create(result.Files[0]).ExtraDownloadUrls.Count == 0 && result.Files[1].Update is null);
        });
        foreach (var name in new[] { "../escape.jar", "CON.jar", "sub/child.jar" })
            check("Mod目录拒绝越界或别名 " + name, () => Reject(() => Catalog([name]).LoadAsync(request, default).GetAwaiter().GetResult()));
        check("Mod目录读取失败显式传播不伪装空目录", () =>
        {
            var service = new ModDirectoryCatalog(_ => throw new IOException("fixture-read-failed"), _ => [], Info);
            try { service.LoadAsync(request, default).GetAwaiter().GetResult(); }
            catch (IOException ex) when (ex.Message == "fixture-read-failed") { return; }
            throw new Exception("扫描错误被吞掉");
        });
        check("Mod目录访问被拒绝显式传播而不是空列表", () =>
        {
            var service = new ModDirectoryCatalog(_ => throw new UnauthorizedAccessException("fixture-denied"), _ => [], Info);
            try { service.LoadAsync(request, default).GetAwaiter().GetResult(); }
            catch (UnauthorizedAccessException) { return; }
            throw new Exception("权限错误被吞掉");
        });
        check("Mod目录枚举期间消失丢弃不完整快照", () =>
        {
            IEnumerable<string> Files() { yield return Path.Combine(directory, "one.jar"); throw new DirectoryNotFoundException(); }
            var service = new ModDirectoryCatalog(_ => Files(), _ => [], Info);
            Assert(service.LoadAsync(request, default).GetAwaiter().GetResult().Files.Count == 0);
        });
        check("Mod筛选可同时匹配元数据名称和原始文件名且保留模型选择", () =>
        {
            var items = Catalog(["original.jar", "disabled.jar.disabled"]).LoadAsync(request, default).GetAwaiter().GetResult().Files.Select(ModListPresentation.Create).ToList();
            var enabled = items.Single(item => item.Enabled); enabled.DisplayName = "中文名称"; enabled.IsSelected = true;
            Assert(ReferenceEquals(ModListPresentation.Filter(items, "enabled", "ORIGINAL").Single(), enabled));
            Assert(ModListPresentation.Filter(items, "all", "中文").Single().IsSelected);
            Assert(ModListPresentation.Filter(items, "disabled", "original").Count == 0);
            Assert(ModListPresentation.Filter(items, "updates", "").Count == 0);
            enabled.SetUpdate(new()); Assert(ModListPresentation.Filter(items, "updates", "").Single() == enabled);
        });
        check("Mod筛选元数据后补后能从零命中变为命中", () =>
        {
            var item = ModListPresentation.Create(new("file.jar", Path.Combine(directory, "file.jar"), "file", true, null));
            Assert(ModListPresentation.Filter([item], "all", "中文").Count == 0);
            item.DisplayName = "中文名称";
            Assert(ModListPresentation.Filter([item], "all", "中文").Single() == item);
        });
        Sta(check, "Mod监听事件风暴合并并隔离已释放旧监听", () =>
        {
            Action? oldEvent = null; Action? newEvent = null;
            var refreshes = 0; var released = 0;
            var old = new ModDirectoryMonitor(Dispatcher.CurrentDispatcher, () => refreshes += 100,
                (_, changed) => { oldEvent = changed; return new Cleanup(() => released++); });
            Await(old.StartAsync(directory)); old.Dispose();
            using var current = new ModDirectoryMonitor(Dispatcher.CurrentDispatcher, () => refreshes++,
                (_, changed) => { newEvent = changed; return new Cleanup(() => released++); });
            Await(current.StartAsync(directory));
            Task.Run(() => { for (var i = 0; i < 10000; i++) { oldEvent!(); newEvent!(); } }).GetAwaiter().GetResult();
            Pump(650); Assert(refreshes == 1 && released == 1);
            current.Dispose(); newEvent!(); Pump(500); Assert(refreshes == 1 && released == 2);
        });
        Sta(check, "Mod监听释放时尚未建立的订阅完成后立即释放", () =>
        {
            using var release = new ManualResetEventSlim();
            var disposed = 0;
            var monitor = new ModDirectoryMonitor(Dispatcher.CurrentDispatcher, () => throw new Exception("旧通知"),
                (_, changed) => { release.Wait(); changed(); return new Cleanup(() => disposed++); });
            var pending = monitor.StartAsync(directory);
            monitor.Dispose(); release.Set(); Await(pending); Pump(500); Assert(disposed == 1);
        });
        if (memoryOnly) return;
        check("Mod目录不存在时只读返回空列表不创建目录", () =>
        {
            var service = new ModDirectoryCatalog(cache: _ => [], info: Info);
            Assert(service.LoadAsync(request, default).GetAwaiter().GetResult().Files.Count == 0 && !Directory.Exists(directory));
        });
        check("Mod目录真实扫描只展示直接文件并恢复缓存", () =>
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "a.jar"), "fixture");
            File.WriteAllText(Path.Combine(directory, "b.jar.disabled"), "fixture");
            File.WriteAllText(Path.Combine(directory, "ignored.txt"), "fixture");
            Directory.CreateDirectory(Path.Combine(directory, "nested")); File.WriteAllText(Path.Combine(directory, "nested", "hidden.jar"), "fixture");
            var service = new ModDirectoryCatalog(cache: _ => new() { ["a.jar"] = Entry() }, info: Info);
            var result = service.LoadAsync(request, default).GetAwaiter().GetResult();
            Assert(result.Files.Count == 2 && result.Files[0].Update is not null && !result.Files[1].Enabled);
        });
        Sta(check, "Mod监听不存在目录创建后接续文件变化及目录重建", () =>
        {
            var parent = Path.Combine(root, "watcher-fixture"); Directory.CreateDirectory(parent);
            var target = Path.Combine(parent, "mods"); var refreshes = 0;
            using var monitor = new ModDirectoryMonitor(Dispatcher.CurrentDispatcher, () => refreshes++);
            Await(monitor.StartAsync(target)); Assert(!Directory.Exists(target));
            Directory.CreateDirectory(target); Until(() => refreshes > 0);
            var before = refreshes; File.WriteAllText(Path.Combine(target, "one.jar"), "fixture"); Until(() => refreshes > before);
            Directory.Delete(target, true); Pump(650); before = refreshes;
            Directory.CreateDirectory(target); Until(() => refreshes > before);
            before = refreshes; File.WriteAllText(Path.Combine(target, "two.jar"), "fixture"); Until(() => refreshes > before);
            before = refreshes; File.WriteAllText(Path.Combine(parent, "unrelated.txt"), "fixture"); Pump(650); Assert(refreshes == before);
        });
        check("Mod目录快照拒绝目录链接和文件链接", () =>
        {
            var outside = Path.Combine(root, "catalog-outside"); Directory.CreateDirectory(outside);
            var externalFile = Path.Combine(outside, "outside.jar"); File.WriteAllText(externalFile, "fixture");
            var directoryLink = Path.Combine(root, "catalog-directory-link"); Directory.CreateSymbolicLink(directoryLink, outside);
            var service = new ModDirectoryCatalog(cache: _ => [], info: Info);
            try { Reject(() => service.LoadAsync(request with { Directory = directoryLink }, default).GetAwaiter().GetResult()); }
            finally { Directory.Delete(directoryLink); }
            var fileLink = Path.Combine(directory, "linked.jar"); File.CreateSymbolicLink(fileLink, externalFile);
            try { Reject(() => service.LoadAsync(request, default).GetAwaiter().GetResult()); }
            finally { File.Delete(fileLink); }
            Assert(File.ReadAllText(externalFile) == "fixture");
        });
    }

    private sealed class Cleanup(Action cleanup) : IDisposable { public void Dispose() => cleanup(); }
    private static void Sta(Action<string, Action> check, string name, Action test) => check(name, () =>
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { test(); } catch (Exception ex) { failure = ex; } finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); } }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(15))) throw new TimeoutException(name);
        if (failure is not null) throw new InvalidOperationException(name, failure);
    });
    private static void Await(Task task) { Until(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
    private static void Until(Func<bool> ready)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!ready()) { if (DateTime.UtcNow > end) throw new TimeoutException(); Pump(20); }
    }
    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame(); var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; }; timer.Start(); Dispatcher.PushFrame(frame);
    }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("Mod目录断言失败"); }
    private static void Cancelled(Action action) { try { action(); } catch (OperationCanceledException) { return; } throw new Exception("未取消"); }
    private static void Reject(Action action) { try { action(); } catch (InvalidDataException) { return; } throw new Exception("未拒绝越界路径"); }
}
