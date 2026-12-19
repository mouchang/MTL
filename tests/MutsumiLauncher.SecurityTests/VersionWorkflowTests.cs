using System.IO;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class VersionWorkflowTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        VersionInstallRequest Request(string id = "fixture", string? loader = null) => VersionInstallRequest.Capture("1.20.4", "https://example.invalid/profile", id,
            loader, loader is null ? null : "1", loader == "optifine" ? new("HD_U", "I7", "OptiFine.jar") : null, null);
        string Target(string id) => Path.Combine(root, "version-workflow", id);
        check("版本安装快照固定文件哈希和加载器且不捕获列表", () =>
        {
            var file = new ModrinthFile { Filename = "api.jar", Url = "https://example.invalid/api", Size = 3, Hashes = new() { Sha1 = "before" } };
            var api = new ModrinthVersion { Files = [file] };
            var request = VersionInstallRequest.Capture("1.20.4", "profile", "fixture", "fabric", "0.20.1", null, api);
            file.Url = "changed"; file.Hashes.Sha1 = "changed"; api.Files.Clear();
            Assert(request.FabricApi!.Sha1 == "before" && request.FabricApi.Url.EndsWith("api") && request.LoaderVersion == "0.20.1");
            Assert(VersionInstallRequest.Capture("1.20.4", "profile", "fixture", "forge", "1", null, new() { Files = [file] }).FabricApi is null);
        });
        check("版本安装准备拒绝非法名称空地址未知加载器及丢失OptiFine构建", () =>
        {
            Reject(() => Request("../escape")); Reject(() => Request("CON")); Reject(() => Request("fixture", "unknown"));
            Reject(() => VersionInstallRequest.Capture("1.20.4", null, "fixture", null, null, null, null));
            Reject(() => VersionInstallRequest.Capture("1.20.4", "profile", "fixture", "optifine", "I7", null, null));
            Assert(VersionInstallRequest.Capture("1.20.4", "profile", "fixture", "fabric", null, null, null).Loader is null);
        });
        check("版本安装预取消不执行后台及选择配置", () =>
        {
            var calls = 0; var task = DownloadCenter.Begin("fixture-pre-cancel"); DownloadCenter.Cancel(task);
            var service = new VersionInstallation((_, _, _) => { calls++; return Task.CompletedTask; }, Target, _ => calls++);
            try { Assert(service.RunAsync(task, Request()).GetAwaiter().GetResult().Cancelled && calls == 0); }
            finally { DownloadCenter.Remove(task); }
        });
        check("版本安装异步期间持有数据和实例使用租约且后台执行", () =>
        {
            var caller = Environment.CurrentManagedThreadId;
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var selected = 0; var notifications = 0;
            void Installed(string id) { Assert(id == "fixture"); notifications++; }
            var service = new VersionInstallation(async (_, _, _) =>
            {
                Assert(caller != Environment.CurrentManagedThreadId); reached.SetResult(); await finish.Task;
            }, Target, _ => selected++);
            var task = DownloadCenter.Begin("fixture-running-install");
            VersionInstallation.InstanceInstalled += Installed;
            try
            {
                var pending = service.RunAsync(task, Request()); reached.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Reject(() => DataOperationGate.EnterMigration());
                Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, Target("fixture")));
                finish.SetResult(); Assert(pending.GetAwaiter().GetResult().Succeeded && selected == 1 && notifications == 1);
                using var migration = DataOperationGate.EnterMigration();
            }
            finally { finish.TrySetResult(); VersionInstallation.InstanceInstalled -= Installed; DownloadCenter.Remove(task); }
        });
        check("版本安装同目标互斥不同目标可并行且失败后可重试", () =>
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var service = new VersionInstallation(async (request, _, _) =>
            {
                Interlocked.Increment(ref calls);
                if (request.InstanceName == "fixture") { reached.TrySetResult(); await finish.Task; }
            }, Target, _ => { });
            var first = DownloadCenter.Begin("fixture-exclusive"); var same = DownloadCenter.Begin("fixture-same"); var other = DownloadCenter.Begin("fixture-other");
            var existing = DownloadCenter.Tasks.ToHashSet();
            try
            {
                var pending = service.RunAsync(first, Request()); reached.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Assert(!service.RunAsync(same, Request("FIXTURE")).GetAwaiter().GetResult().Succeeded);
                Assert(service.RunAsync(other, Request("other")).GetAwaiter().GetResult().Succeeded);
                finish.SetResult(); Assert(pending.GetAwaiter().GetResult().Succeeded);
                DownloadCenter.RetryAsync(same).GetAwaiter().GetResult(); Assert(calls == 3);
                Assert(DownloadCenter.Tasks.Except(existing).Single().State == DownloadTaskState.Succeeded);
            }
            finally
            {
                finish.TrySetResult(); foreach (var added in DownloadCenter.Tasks.Except(existing).ToArray()) DownloadCenter.Remove(added);
                DownloadCenter.Remove(first); DownloadCenter.Remove(same); DownloadCenter.Remove(other);
            }
        });
        check("版本安装失败重试固定请求且不提前选择版本", () =>
        {
            var calls = 0; var selected = 0; var request = Request();
            var service = new VersionInstallation((input, _, _) =>
            {
                Assert(input == request); if (Interlocked.Increment(ref calls) == 1) throw new IOException("fixture failure"); return Task.CompletedTask;
            }, Target, _ => selected++);
            var task = DownloadCenter.Begin("fixture-retry-install"); var existing = DownloadCenter.Tasks.ToHashSet();
            try
            {
                Assert(!service.RunAsync(task, request).GetAwaiter().GetResult().Succeeded && selected == 0);
                DownloadCenter.RetryAsync(task).GetAwaiter().GetResult(); Assert(calls == 2 && selected == 1);
                using var mutation = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, Target("fixture"));
            }
            finally { foreach (var added in DownloadCenter.Tasks.Except(existing).ToArray()) DownloadCenter.Remove(added); DownloadCenter.Remove(task); }
        });
        check("版本安装运行取消释放全部租约", () =>
        {
            var service = new VersionInstallation((_, _, token) => throw new OperationCanceledException(token), Target, _ => throw new Exception("不应选择"));
            var task = DownloadCenter.Begin("fixture-cancel-install");
            try
            {
                Assert(service.RunAsync(task, Request()).GetAwaiter().GetResult().Cancelled);
                using var migration = DataOperationGate.EnterMigration();
                using var mutation = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, Target("fixture"));
            }
            finally { DownloadCenter.Remove(task); }
        });
        check("版本安装被迁移与实例修改保护拒绝且不执行后台", () =>
        {
            var calls = 0; var service = new VersionInstallation((_, _, _) => { calls++; return Task.CompletedTask; }, Target, _ => { });
            foreach (var migration in new[] { true, false })
            {
                var task = DownloadCenter.Begin("fixture-blocked-install");
                try
                {
                    using var gate = migration ? DataOperationGate.EnterMigration() : InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, Target("fixture"));
                    Assert(!service.RunAsync(task, Request()).GetAwaiter().GetResult().Succeeded && calls == 0);
                }
                finally { DownloadCenter.Remove(task); }
            }
        });
        check("已提交版本不因选择配置失败误报安装失败", () =>
        {
            var task = DownloadCenter.Begin("fixture-config-failure");
            var service = new VersionInstallation((_, _, _) => Task.CompletedTask, Target, _ => throw new IOException("fixture save failure"));
            try { Assert(service.RunAsync(task, Request()).GetAwaiter().GetResult().Succeeded && task.State == DownloadTaskState.Succeeded); }
            finally { DownloadCenter.Remove(task); }
        });
        check("版本安装提交后取消和旧进度不覆盖成功终态", () =>
        {
            var previous = SynchronizationContext.Current;
            var context = new QueuedContext(); var task = DownloadCenter.Begin("fixture-committed-cancel");
            var selected = 0;
            var service = new VersionInstallation((_, progress, _) =>
            {
                progress.Report(new(5, "late old progress")); task.Cancellation.Cancel(); return Task.CompletedTask;
            }, Target, _ => selected++);
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                var pending = service.RunAsync(task, Request());
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!pending.IsCompleted && DateTime.UtcNow < deadline) { context.Drain(); Thread.Yield(); }
                Assert(pending.IsCompleted && pending.GetAwaiter().GetResult().Succeeded && selected == 1);
                context.Drain(); Assert(task.State == DownloadTaskState.Succeeded && task.Percent == 100 && !task.Status.Contains("late old"));
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); DownloadCenter.Remove(task); }
        });
        check("安装完成通知订阅失败不把已提交任务改为失败", () =>
        {
            var task = DownloadCenter.Begin("fixture-notify-failure");
            void Broken(string _) => throw new InvalidOperationException("fixture subscriber failure");
            VersionInstallation.InstanceInstalled += Broken;
            try
            {
                var service = new VersionInstallation((_, _, _) => Task.CompletedTask, Target, _ => { });
                Assert(service.RunAsync(task, Request()).GetAwaiter().GetResult().Succeeded && task.State == DownloadTaskState.Succeeded);
            }
            finally { VersionInstallation.InstanceInstalled -= Broken; DownloadCenter.Remove(task); }
        });
        check("加载器目录按固定请求分发且过滤空项去重", () =>
        {
            var service = new VersionLoaderCatalog(fabric: (game, _) =>
            {
                Assert(game == "1.20.4"); return Task.FromResult<IReadOnlyList<FabricLoaderEntry>>([new() { Loader = new() { Version = "0.20.1" } }, new(), new() { Loader = new() { Version = "0.20.1" } }]);
            }, forge: (kind, game, _) =>
            {
                Assert(game == "1.20.4"); return Task.FromResult<IReadOnlyList<string>>([kind.ToString()]);
            });
            Assert(service.LoadAsync(new("1.20.4", "fabric"), default).GetAwaiter().GetResult().Single().Version == "0.20.1");
            foreach (var kind in new[] { "forge", "neoforge" }) Assert(service.LoadAsync(new("1.20.4", kind), default).GetAwaiter().GetResult().Count == 1);
        });
        check("OptiFine优先正式版没有正式版才使用预览版", () =>
        {
            var stable = new OptiFineBuild("HD_U", "I7", "OptiFine.jar"); var preview = new OptiFineBuild("HD_U", "I8", "preview_OptiFine.jar");
            var service = new VersionLoaderCatalog(optiFine: (_, _) => Task.FromResult<IReadOnlyList<OptiFineBuild>>([preview, stable]));
            Assert(service.LoadAsync(new("1.20.4", "optifine"), default).GetAwaiter().GetResult().Single().OptiFine == stable);
            service = new(optiFine: (_, _) => Task.FromResult<IReadOnlyList<OptiFineBuild>>([preview]));
            Assert(service.LoadAsync(new("1.20.4", "optifine"), default).GetAwaiter().GetResult().Single().OptiFine == preview);
        });
        check("加载器接口忽略取消时仍拒绝旧结果且预取消不调用", () =>
        {
            using var cancel = new CancellationTokenSource();
            var completion = new TaskCompletionSource<IReadOnlyList<string>>(); var calls = 0;
            var service = new VersionLoaderCatalog(forge: (_, _, _) => { calls++; return completion.Task; });
            var pending = service.LoadAsync(new("1.20.4", "forge"), cancel.Token); cancel.Cancel(); completion.SetResult(["1"]);
            Cancelled(() => pending.GetAwaiter().GetResult());
            Cancelled(() => service.LoadAsync(new("1.20.4", "forge"), new(true)).GetAwaiter().GetResult()); Assert(calls == 1);
        });
        check("FabricAPI按游戏版本加载器筛选时间排序限量", () =>
        {
            var versions = Enumerable.Range(0, 40).Select(i => new ModrinthVersion { Id = i.ToString(), GameVersions = ["1.20.4"], Loaders = ["fabric"], DatePublished = DateTimeOffset.MinValue.AddDays(i) }).ToList();
            versions.Add(new() { Id = "wrong", GameVersions = ["1.21"], Loaders = ["fabric"] });
            var service = new VersionLoaderCatalog(api: _ => Task.FromResult<IReadOnlyList<ModrinthVersion>>(versions));
            var result = service.FabricApiAsync("1.20.4", default).GetAwaiter().GetResult();
            Assert(result.Count == 30 && result[0].Id == "39" && result[^1].Id == "10");
        });
        check("FabricAPI临时失败允许重试且迟到响应不能越过取消", () =>
        {
            var calls = 0; using var cancel = new CancellationTokenSource();
            var service = new VersionLoaderCatalog(api: _ =>
            {
                if (++calls == 1) throw new IOException("fixture transient"); cancel.Cancel(); return Task.FromResult<IReadOnlyList<ModrinthVersion>>([]);
            });
            Reject(() => service.FabricApiAsync("1.20.4", default).GetAwaiter().GetResult());
            Cancelled(() => service.FabricApiAsync("1.20.4", cancel.Token).GetAwaiter().GetResult()); Assert(calls == 2);
        });
        if (memoryOnly) return;

        foreach (var mode in new[] { "fabric", "forge", "neoforge", "optifine", "api-failure", "loader-failure", "cancel", "occupied", "options-failure", "shared-conflict", "shared", "missing-patched-jar", "commit-conflict" })
            check("版本工作流真实暂存合并提交清理：" + mode, () =>
            {
                var folder = Path.Combine(root, "version-backend-" + Guid.NewGuid().ToString("N"));
                var versions = Path.Combine(folder, "versions"); Directory.CreateDirectory(versions);
                var target = Path.Combine(versions, "fixture");
                var shared = mode.StartsWith("shared");
                if (mode == "occupied") { Directory.CreateDirectory(target); File.WriteAllText(Path.Combine(target, "keep"), "old"); }
                if (mode == "shared-conflict") { Directory.CreateDirectory(Path.Combine(folder, "mods")); File.WriteAllText(Path.Combine(folder, "mods", "api.jar"), "old"); }
                using var cancel = new CancellationTokenSource();
                var loader = mode == "missing-patched-jar" ? "optifine" : mode is "forge" or "neoforge" or "optifine" ? mode : "fabric";
                var api = new ModrinthVersion { Files = [new() { Filename = "api.jar", Url = "fixture", Primary = true }] };
                var request = VersionInstallRequest.Capture("1.20.4", "fixture-profile", "fixture", loader, "1", new("HD_U", "I7", "OptiFine.jar"), api);
                var backend = new VersionInstallBackend(versions, Path.Combine(folder, "settings"), folder)
                {
                    IsIsolated = _ => !shared,
                    InstallVanilla = (_, _, id, options, _, _) =>
                    {
                        Assert(!options); var directory = Path.Combine(versions, id); Directory.CreateDirectory(directory);
                        File.WriteAllText(Path.Combine(directory, id + ".json"), JsonSerializer.Serialize(new { id, mainClass = "vanilla" }));
                        File.WriteAllText(Path.Combine(directory, id + ".jar"), "vanilla-jar"); return Task.CompletedTask;
                    },
                    InstallLoader = (input, baseId, id, _, _) =>
                    {
                        Assert(input.Loader == loader && File.Exists(Path.Combine(versions, baseId, baseId + ".json")));
                        if (mode == "loader-failure") throw new IOException("fixture loader failure");
                        var directory = Path.Combine(versions, id); Directory.CreateDirectory(directory);
                        File.WriteAllText(Path.Combine(directory, id + ".json"), JsonSerializer.Serialize(new { id, inheritsFrom = baseId, mainClass = "loader" }));
                        if (loader == "optifine" && mode != "missing-patched-jar") File.WriteAllText(Path.Combine(directory, id + ".jar"), "patched-jar");
                        if (mode == "cancel") cancel.Cancel(); return Task.FromResult(id);
                    },
                    DownloadApi = (_, directory, _) =>
                    {
                        if (mode == "api-failure") throw new IOException("fixture api failure");
                        File.WriteAllText(Path.Combine(directory, "api.jar"), "new-api"); return Task.CompletedTask;
                    },
                    InitializeOptions = _ =>
                    {
                        if (mode == "options-failure") throw new IOException("fixture options failure");
                        if (mode == "commit-conflict") { Directory.CreateDirectory(target); File.WriteAllText(Path.Combine(target, "keep"), "external"); }
                    },
                };
                var success = mode is "fabric" or "forge" or "neoforge" or "optifine" or "shared";
                var completed = false;
                try { backend.InstallAsync(request, new InlineProgress(), cancel.Token).GetAwaiter().GetResult(); completed = true; }
                catch (Exception) when (!success) { }
                Assert(completed == success);
                Assert(!Directory.GetDirectories(versions).Any(path => Path.GetFileName(path).StartsWith(".mtl-")));
                if (success)
                {
                    var profile = JsonDocument.Parse(File.ReadAllText(Path.Combine(target, "fixture.json")));
                    Assert(profile.RootElement.GetProperty("id").GetString() == "fixture" && profile.RootElement.GetProperty("mtlBaseVersion").GetString() == "1.20.4");
                    Assert(File.ReadAllText(Path.Combine(target, "fixture.jar")) == (loader == "optifine" ? "patched-jar" : "vanilla-jar"));
                    if (loader == "fabric") Assert(File.ReadAllText(Path.Combine(shared ? folder : target, "mods", "api.jar")) == "new-api");
                }
                else Assert(!File.Exists(Path.Combine(target, "fixture.json")));
                if (mode == "occupied") Assert(File.ReadAllText(Path.Combine(target, "keep")) == "old");
                if (mode == "commit-conflict") Assert(File.ReadAllText(Path.Combine(target, "keep")) == "external");
                if (mode == "shared-conflict") Assert(File.ReadAllText(Path.Combine(folder, "mods", "api.jar")) == "old");
            });
        check("原版安装后台走独立分支并传递初始化选项", () =>
        {
            var folder = Path.Combine(root, "vanilla-backend-" + Guid.NewGuid().ToString("N"));
            var calls = 0;
            var backend = new VersionInstallBackend(folder, Path.Combine(folder, "settings"), folder)
            {
                InstallVanilla = (game, url, id, options, _, _) =>
                {
                    Assert(game == "1.20.4" && url == "https://example.invalid/profile" && id == "fixture" && options);
                    calls++; return Task.CompletedTask;
                },
                InstallLoader = (_, _, _, _, _) => throw new Exception("原版不应加载加载器"),
                InitializeOptions = _ => throw new Exception("原版初始化由安装器执行"),
            };
            backend.InstallAsync(Request(), new InlineProgress(), default).GetAwaiter().GetResult();
            Assert(calls == 1 && !Directory.Exists(folder));
        });
        check("版本状态后台扫描不混淆Forge与NeoForge及其他游戏的OptiFine", () =>
        {
            var folder = Path.Combine(root, "loader-status-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
            foreach (var name in new[] { "1.20.4-NeoForge-1", "fabric-loader-1-1.20.4", "1.21-OptiFine-I7", "1.20.40-Forge-1", ".mtl-import-1.20.4-OptiFine" }) Directory.CreateDirectory(Path.Combine(folder, name));
            var found = VersionLoaderCatalog.Installed(folder, "1.20.4", default);
            Assert(found.Contains("fabric") && found.Contains("neoforge") && !found.Contains("forge") && !found.Contains("optifine"));
        });
    }
    private sealed class InlineProgress : IProgress<InstallProgress> { public void Report(InstallProgress value) { } }
    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));
        internal void Drain() { while (_queue.TryDequeue(out var work)) work.Callback(work.State); }
    }
    private static void Cancelled(Action action) { try { action(); } catch (OperationCanceledException) { return; } throw new Exception("预期取消"); }
    private static void Reject(Action action) { try { action(); } catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException) { return; } throw new Exception("预期拒绝"); }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("版本工作流断言失败"); }
}
