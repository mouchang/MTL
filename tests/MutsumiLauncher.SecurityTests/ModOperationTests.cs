using System.IO;
using MutsumiLauncher.Services;

internal static class ModOperationTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        ModUpdateJob Job(string file = "old.jar") => new("original-instance", "fixture", new(Path.Combine(root, "workflow"),
            file, "new.jar", true, ["https://example.com/new.jar"], "hash", 3));
        check("Mod更新捕获下载源与可变模型隔离并保留禁用状态", () =>
        {
            var version = new ModrinthVersion { Files = [new() { Url = "https://example.com/new.jar", Filename = "new.jar", Hashes = new() { Sha1 = "first" }, Size = 3 }] };
            var urls = new List<string> { "https://alternate.example/new.jar" };
            var job = ModUpdateWorkflow.Capture("instance-a", Path.Combine(root, "old.jar.disabled"), "中文名", false, version, urls);
            version.Files[0].Url = "https://example.com/changed"; version.Files[0].Hashes!.Sha1 = "changed"; urls.Clear();
            Assert(job.Instance == "instance-a" && !job.Request.Enabled && job.Request.OldFile == "old.jar.disabled"
                && job.Request.FileName == "[中文名] new.jar" && job.Request.Sha1 == "first" && job.Request.Size == 3
                && job.Request.Urls.Contains("https://alternate.example/new.jar"));
        });
        check("Mod更新拒绝危险文件名和无法下载的版本", () =>
        {
            Reject(() => ModUpdateWorkflow.Capture("fixture", Path.Combine(root, "old.jar"), "fixture", true, new(), []));
            Reject(() => ModUpdateWorkflow.Capture("fixture", Path.Combine(root, "old.jar"), "fixture", true,
                new() { Files = [new() { Filename = "../escape.jar", Url = "https://example.com/mod" }] }, []));
            Reject(() => ModUpdateWorkflow.Capture("fixture", Path.Combine(root, "old.jar"), "bad/name", true,
                new() { Files = [new() { Filename = "mod.jar", Url = "https://example.com/mod" }] }, []));
        });
        check("Mod更新文件名前缀不重复添加", () =>
        {
            ModUpdateJob Capture(string name) => ModUpdateWorkflow.Capture("fixture", Path.Combine(root, "old.jar"), name, true,
                new() { Files = [new() { Filename = "mod.jar", Url = "https://example.com/mod" }] }, []);
            Assert(Capture("mod").Request.FileName == "mod.jar" && Capture("[中文名]").Request.FileName == "mod.jar");
        });
        check("Mod更新缓存快照保留测试版与哈希相同的备用源", () =>
        {
            var version = new ModrinthVersion { VersionType = "beta", Name = "fixture", Files = [new()
                { Url = "https://example.com/new.jar", Filename = "new.jar", Size = 3, Hashes = new() { Sha1 = "hash" } }] };
            var urls = new List<string> { "https://alternate.example/new.jar", "https://alternate.example/new.jar" };
            var entry = ModUpdateCache.Entry.Capture(version, urls)!;
            urls.Clear(); version.VersionType = "release"; version.Files[0].Filename = "changed.jar";
            var restored = entry.Restore();
            Assert(restored.VersionType == "beta" && restored.Files.Single().Filename == "new.jar" && entry.AlternateUrls!.Count == 1);
            restored.Files[0].Hashes!.Sha1 = "changed";
            Assert(entry.Restore().Files[0].Hashes!.Sha1 == "hash");
        });
        check("Mod更新旧缓存仍可读取且无哈希不保存备用源", () =>
        {
            var entry = System.Text.Json.JsonSerializer.Deserialize<ModUpdateCache.Entry>(
                "{\"VersionId\":\"id\",\"Name\":\"fixture\",\"VersionNumber\":\"2\",\"DatePublished\":\"2026-01-01T00:00:00Z\",\"DownloadUrl\":\"https://example.com/new.jar\",\"FileName\":\"new.jar\",\"Size\":3}")!;
            Assert(entry.Restore().VersionType == "release" && entry.AlternateUrls is null);
            Assert(ModUpdateCache.Entry.Capture(entry.Restore(), ["https://alternate.example/new.jar"])!.AlternateUrls!.Count == 0);
        });
        check("Mod批量更新单项失败继续且只清理成功文件的原实例缓存", () =>
        {
            var calls = new List<string>(); var removed = new List<(string, string)>();
            var workflow = new ModUpdateWorkflow((request, _, _) =>
            {
                calls.Add(request.OldFile);
                return request.OldFile == "bad.jar" ? Task.FromException(new IOException("fixture failure")) : Task.CompletedTask;
            }, (instance, file) => removed.Add((instance, file)));
            var task = new DownloadTask { Title = "fixture" };
            var result = workflow.RunAsync(task, [Job(), Job("bad.jar"), Job("last.jar")]).GetAwaiter().GetResult();
            Assert(result.Succeeded == 2 && result.Failures.Count == 1 && !result.Cancelled && result.Error is null
                && calls.Count == 3 && task.State == DownloadTaskState.Failed && removed.SequenceEqual(
                    new[] { ("original-instance", "old.jar"), ("original-instance", "last.jar") }));
        });
        check("Mod批量任务预取消不执行或清缓存", () =>
        {
            var calls = 0;
            var task = new DownloadTask { Title = "fixture" };
            DownloadCenter.Cancel(task);
            var result = new ModUpdateWorkflow((_, _, _) => { calls++; return Task.CompletedTask; }, (_, _) => calls++)
                .RunAsync(task, [Job()]).GetAwaiter().GetResult();
            Assert(result.Cancelled && result.Succeeded == 0 && calls == 0 && task.State == DownloadTaskState.Cancelled);
        });
        check("Mod批量中途取消保留已提交统计并跳过后续文件", () =>
        {
            var calls = 0; var removed = 0;
            var task = new DownloadTask { Title = "fixture" };
            var workflow = new ModUpdateWorkflow((_, _, _) =>
            {
                if (++calls == 1) DownloadCenter.Cancel(task);
                return Task.CompletedTask; // 模拟已经提交的短事务，取消不能把成功文件算成失败。
            }, (_, _) => removed++);
            var result = workflow.RunAsync(task, [Job(), Job("later.jar")]).GetAwaiter().GetResult();
            Assert(result.Cancelled && result.Succeeded == 1 && result.Failures.Count == 0 && calls == 1 && removed == 1);
        });
        check("Mod更新任务取消当前下载时不清理缓存", () =>
        {
            var task = new DownloadTask { Title = "fixture" }; var removed = 0;
            var workflow = new ModUpdateWorkflow((_, _, token) =>
            {
                DownloadCenter.Cancel(task);
                return Task.FromCanceled(token);
            }, (_, _) => removed++);
            var result = workflow.RunAsync(task, [Job()]).GetAwaiter().GetResult();
            Assert(result.Cancelled && result.Succeeded == 0 && removed == 0);
        });
        check("Mod批量排队后修改输入列表不改变后续目标", () =>
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var urls = new List<string> { "https://example.com/original" };
            var jobs = new List<ModUpdateJob> { Job(), Job("second.jar") with { Request = Job("second.jar").Request with { Urls = urls } } };
            var calls = new List<ModUpdateRequest>();
            var workflow = new ModUpdateWorkflow(async (request, _, _) =>
            {
                calls.Add(request);
                if (calls.Count == 1) { reached.SetResult(); await finish.Task; }
            }, (_, _) => { });
            var pending = workflow.RunAsync(new() { Title = "fixture" }, jobs);
            Assert(reached.Task.IsCompleted);
            jobs.Clear(); urls.Clear(); finish.SetResult();
            var result = pending.GetAwaiter().GetResult();
            Assert(result.Succeeded == 2 && calls[1].OldFile == "second.jar" && calls[1].Urls.Single() == "https://example.com/original");
        });
        check("Mod批量整段阻止启动删除与迁移且结束后释放", () =>
        {
            var pendingApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var job = Job();
            var workflow = new ModUpdateWorkflow((_, _, _) => pendingApply.Task, (_, _) => { });
            var pending = workflow.RunAsync(new() { Title = "fixture" }, [job]);
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, job.Request.Directory));
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, job.Request.Directory));
            Reject(() => DataOperationGate.EnterMigration());
            pendingApply.SetResult(); pending.GetAwaiter().GetResult();
            using var running = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, job.Request.Directory);
            using var migration = DataOperationGate.EnterMigration();
        });
        check("Mod批量启动被占用时不执行且不伪造单项失败", () =>
        {
            var job = Job(); var calls = 0;
            using var running = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, job.Request.Directory);
            var task = new DownloadTask { Title = "fixture" };
            var result = new ModUpdateWorkflow((_, _, _) => { calls++; return Task.CompletedTask; }, (_, _) => { })
                .RunAsync(task, [job]).GetAwaiter().GetResult();
            Assert(result.Error is not null && result.Failures.Count == 0 && result.Succeeded == 0 && calls == 0 && task.State == DownloadTaskState.Failed);
        });
        check("Mod批量已提交后缓存故障不把文件误算失败", () =>
        {
            var task = new DownloadTask { Title = "fixture" };
            var result = new ModUpdateWorkflow((_, _, _) => Task.CompletedTask, (_, _) => throw new IOException("fixture cache"))
                .RunAsync(task, [Job()]).GetAwaiter().GetResult();
            Assert(result.Succeeded == 1 && result.Failures.Count == 0 && task.State == DownloadTaskState.Succeeded);
        });
        check("Mod更新结束后迟到进度不再发布", () =>
        {
            var context = new QueuedContext();
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                var published = 0;
                var task = new DownloadTask { Title = "fixture" };
                new ModUpdateWorkflow((_, progress, _) => { progress.Report(new(1, 2, 0)); return Task.CompletedTask; }, (_, _) => { })
                    .RunAsync(task, [Job()], new InlineProgress<ModUpdateProgress>(_ => published++)).GetAwaiter().GetResult();
                var completed = published;
                var status = task.Status;
                context.Drain();
                Assert(published == completed && task.Status == status && task.State == DownloadTaskState.Succeeded);
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        });
        check("Mod启禁规则幂等并兼容大小写扩展名", () =>
        {
            Assert(ModFileOperations.EnabledName("mod.JAR", false) == "mod.JAR.disabled"
                && ModFileOperations.EnabledName("mod.JAR.DISABLED", true) == "mod.JAR"
                && ModFileOperations.EnabledName("mod.jar", true) == "mod.jar"
                && ModFileOperations.EnabledName("mod.jar.disabled", false) == "mod.jar.disabled");
            Reject(() => ModFileOperations.EnabledName("../escape.jar", true));
            Reject(() => ModFileOperations.EnabledName("not-a-mod.txt", false));
        });
        if (memoryOnly) return;

        string DirectoryForTest()
        {
            var directory = Path.Combine(root, "mod-operations-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory); return directory;
        }
        check("Mod批量启禁冲突不覆盖且按实际成功数统计", () =>
        {
            var directory = DirectoryForTest();
            File.WriteAllText(Path.Combine(directory, "one.jar"), "one");
            File.WriteAllText(Path.Combine(directory, "one.jar.disabled"), "other");
            File.WriteAllText(Path.Combine(directory, "two.jar"), "two");
            var result = ModFileOperations.SetEnabledAsync(directory, ["one.jar", "two.jar", "missing.jar"], false).GetAwaiter().GetResult();
            Assert(result.Succeeded == 1 && result.Failures.Count == 2 && File.ReadAllText(Path.Combine(directory, "one.jar.disabled")) == "other"
                && File.Exists(Path.Combine(directory, "one.jar")) && File.Exists(Path.Combine(directory, "two.jar.disabled")));
        });
        check("Mod批量删除缺失项报告失败并拒绝目录穿越", () =>
        {
            var directory = DirectoryForTest();
            File.WriteAllText(Path.Combine(directory, "one.jar"), "one");
            var result = ModFileOperations.DeleteAsync(directory, ["one.jar", "missing.jar", "../outside.jar"]).GetAwaiter().GetResult();
            Assert(result.Succeeded == 1 && result.Failures.Count == 2 && !File.Exists(Path.Combine(directory, "one.jar")));
        });
        check("Mod文件导入不覆盖冲突且不留下暂存文件", () =>
        {
            var source = DirectoryForTest(); var directory = DirectoryForTest();
            File.WriteAllText(Path.Combine(source, "one.jar"), "new");
            File.WriteAllText(Path.Combine(source, "two.jar"), "two");
            File.WriteAllText(Path.Combine(directory, "one.jar"), "old");
            var result = ModFileOperations.ImportAsync(directory,
                [Path.Combine(source, "one.jar"), Path.Combine(source, "two.jar"), Path.Combine(source, "missing.jar")]).GetAwaiter().GetResult();
            Assert(result.Succeeded == 1 && result.Failures.Count == 2 && File.ReadAllText(Path.Combine(directory, "one.jar")) == "old"
                && File.ReadAllText(Path.Combine(directory, "two.jar")) == "two" && Directory.GetFiles(directory).Length == 2);
        });
        check("Mod文件服务拒绝游戏运行中修改且结束后可重试", () =>
        {
            var directory = DirectoryForTest();
            File.WriteAllText(Path.Combine(directory, "one.jar"), "one");
            using (InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, directory))
                Reject(() => ModFileOperations.DeleteAsync(directory, ["one.jar"]).GetAwaiter().GetResult());
            Assert(File.Exists(Path.Combine(directory, "one.jar")));
            Assert(ModFileOperations.SetEnabledAsync(directory, ["one.jar"], false).GetAwaiter().GetResult().Succeeded == 1);
        });
        check("Mod文件服务拒绝另一更新任务期间修改", () =>
        {
            var directory = DirectoryForTest();
            File.WriteAllText(Path.Combine(directory, "one.jar"), "one");
            using (ModUpdateService.EnterMutation(directory))
                Reject(() => ModFileOperations.DeleteAsync(directory, ["one.jar"]).GetAwaiter().GetResult());
            Assert(File.Exists(Path.Combine(directory, "one.jar")));
        });
        check("Mod文件服务迁移期间拒绝导入且不留下文件", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(DirectoryForTest(), "one.jar");
            File.WriteAllText(source, "one");
            using (DataOperationGate.EnterMigration())
                Reject(() => ModFileOperations.ImportAsync(directory, [source]).GetAwaiter().GetResult());
            Assert(Directory.GetFiles(directory).Length == 0 && File.ReadAllText(source) == "one");
        });
        check("Mod文件服务拒绝符号链接文件不影响外部目标", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(DirectoryForTest(), "outside.jar");
            File.WriteAllText(source, "outside");
            var link = Path.Combine(directory, "linked.jar");
            File.CreateSymbolicLink(link, source);
            try
            {
                var toggled = ModFileOperations.SetEnabledAsync(directory, ["linked.jar"], false).GetAwaiter().GetResult();
                var deleted = ModFileOperations.DeleteAsync(directory, ["linked.jar"]).GetAwaiter().GetResult();
                Assert(toggled.Succeeded == 0 && toggled.Failures.Count == 1 && deleted.Succeeded == 0 && deleted.Failures.Count == 1
                    && File.Exists(link) && File.ReadAllText(source) == "outside");
            }
            finally { File.Delete(link); }
        });
        check("Mod更新工作流经真实文件事务保留禁用状态并清理固定缓存身份", () =>
        {
            var directory = DirectoryForTest();
            File.WriteAllText(Path.Combine(directory, "old.jar.disabled"), "old");
            var content = System.Text.Encoding.UTF8.GetBytes("updated-fixture");
            var request = new ModUpdateRequest(directory, "old.jar.disabled", "new.jar", false, [],
                Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(content)), content.Length);
            var removed = new List<(string, string)>();
            var workflow = new ModUpdateWorkflow((input, progress, token) => ModUpdateService.ApplyAsync(input, progress, token,
                (path, ct) => File.WriteAllBytesAsync(path, content, ct)), (instance, file) => removed.Add((instance, file)));
            var result = workflow.RunAsync(new() { Title = "fixture" }, [new("original-instance", "fixture", request)]).GetAwaiter().GetResult();
            Assert(result.Succeeded == 1 && result.Failures.Count == 0 && File.ReadAllText(Path.Combine(directory, "new.jar.disabled")) == "updated-fixture"
                && !File.Exists(Path.Combine(directory, "old.jar.disabled")) && Directory.GetFiles(directory).Length == 1
                && removed.SequenceEqual(new[] { ("original-instance", "old.jar.disabled") }));
        });
    }
    private sealed class InlineProgress<T>(Action<T> action) : IProgress<T> { public void Report(T value) => action(value); }
    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly Queue<Action> _queue = new();
        public override void Post(SendOrPostCallback callback, object? state) => _queue.Enqueue(() => callback(state));
        internal void Drain() { while (_queue.TryDequeue(out var action)) action(); }
    }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException) { return; }
        throw new InvalidOperationException("预期拒绝");
    }
    private static void Assert(bool condition) { if (!condition) throw new InvalidOperationException("Mod操作断言失败"); }
}
