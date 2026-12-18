using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using MutsumiLauncher.Services;

internal static class TaskAndUpdateTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Assert(bool value) { if (!value) throw new InvalidOperationException("断言失败"); }
        void Fails(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException) { return; }
            throw new Exception("预期失败");
        }
        check("普通操作期间迁移被阻止且租约可重入释放", () =>
        {
            var lease = DataOperationGate.EnterOperation();
            using (DataOperationGate.EnterOperation()) Fails(() => DataOperationGate.EnterMigration());
            lease.Dispose();
            lease.Dispose();
            using var migration = DataOperationGate.EnterMigration();
            Fails(() => DataOperationGate.EnterOperation());
            Fails(() => DataOperationGate.EnterMigration());
        });
        check("失败任务不强制100且迟到进度被忽略", () =>
        {
            var task = new DownloadTask { Title = "fixture", Percent = 23 };
            DownloadCenter.Fail(task, "failed");
            DownloadCenter.Report(task, "late", 99, 1);
            DownloadCenter.Complete(task, "wrong success");
            Assert(task.State == DownloadTaskState.Failed && task.Percent == 23 && task.Status == "failed");
        });
        check("取消任务发出令牌且不再接收进度", () =>
        {
            var task = new DownloadTask { Title = "fixture", Percent = 35 };
            DownloadCenter.Cancel(task);
            Assert(task.State == DownloadTaskState.Cancelling && task.Token.IsCancellationRequested && !task.IsDone);
            DownloadCenter.Report(task, "late", 90, 1);
            DownloadCenter.Cancelled(task);
            Assert(task.State == DownloadTaskState.Cancelled && task.Percent == 35);
        });
        check("成功任务不允许重试或再次取消", () =>
        {
            var task = new DownloadTask { Title = "fixture" };
            var called = false;
            task.RetryAction = () => { called = true; return Task.CompletedTask; };
            DownloadCenter.Complete(task, "ok");
            DownloadCenter.RetryAsync(task).GetAwaiter().GetResult();
            DownloadCenter.Cancel(task);
            Assert(!called && !task.Token.IsCancellationRequested && task.Percent == 100 && task.RetryVisibility == Visibility.Collapsed);
        });
        check("连续重试只启动一次且新任务令牌未取消", () =>
        {
            var task = new DownloadTask { Title = "fixture" };
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            task.RetryAction = async () =>
            {
                calls++;
                using var cancellation = new CancellationTokenSource();
                Assert(!cancellation.Token.IsCancellationRequested);
                await completion.Task;
            };
            DownloadCenter.Cancel(task);
            DownloadCenter.Cancelled(task);
            var first = DownloadCenter.RetryAsync(task);
            DownloadCenter.RetryAsync(task).GetAwaiter().GetResult();
            Assert(calls == 1 && task.RetryVisibility == Visibility.Collapsed);
            completion.SetResult();
            first.GetAwaiter().GetResult();
            Assert(task.RetryVisibility == Visibility.Collapsed);
        });
        if (memoryOnly) return;

        string DirectoryForTest()
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }
        ModUpdateRequest Request(string directory, bool enabled = true)
        {
            File.WriteAllText(Path.Combine(directory, enabled ? "old.jar" : "old.jar.disabled"), "old");
            return new(directory, enabled ? "old.jar" : "old.jar.disabled", "new.jar", enabled,
                [], Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes("new"))), 3);
        }
        Task Download(string path, CancellationToken token) => File.WriteAllTextAsync(path, "new", token);
        check("Mod更新校验后替换旧文件", () =>
        {
            var directory = DirectoryForTest();
            ModUpdateService.ApplyAsync(Request(directory), null, CancellationToken.None, Download).GetAwaiter().GetResult();
            Assert(File.ReadAllText(Path.Combine(directory, "new.jar")) == "new" && !File.Exists(Path.Combine(directory, "old.jar")));
            Assert(Directory.GetFileSystemEntries(directory).Length == 1);
        });
        check("禁用Mod更新后仍禁用", () =>
        {
            var directory = DirectoryForTest();
            ModUpdateService.ApplyAsync(Request(directory, false), null, CancellationToken.None, Download).GetAwaiter().GetResult();
            Assert(File.Exists(Path.Combine(directory, "new.jar.disabled")) && Directory.GetFileSystemEntries(directory).Length == 1);
        });
        check("Mod同名更新保留正确新内容", () =>
        {
            var directory = DirectoryForTest();
            var request = Request(directory) with { FileName = "old.jar" };
            ModUpdateService.ApplyAsync(request, null, CancellationToken.None, Download).GetAwaiter().GetResult();
            Assert(File.ReadAllText(Path.Combine(directory, "old.jar")) == "new" && Directory.GetFileSystemEntries(directory).Length == 1);
        });
        check("Mod下载失败保留旧文件并清理暂存", () =>
        {
            var directory = DirectoryForTest();
            Fails(() => ModUpdateService.ApplyAsync(Request(directory), null, CancellationToken.None,
                (_, _) => throw new IOException("fixture failure")).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(directory, "old.jar")) == "old" && Directory.GetFileSystemEntries(directory).Length == 1);
        });
        check("Mod哈希失败不替换", () =>
        {
            var directory = DirectoryForTest();
            Fails(() => ModUpdateService.ApplyAsync(Request(directory), null, CancellationToken.None,
                (path, token) => File.WriteAllTextAsync(path, "bad", token)).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(directory, "old.jar")) == "old" && Directory.GetFileSystemEntries(directory).Length == 1);
        });
        check("Mod下载后取消不替换旧文件", () =>
        {
            var directory = DirectoryForTest();
            using var cancellation = new CancellationTokenSource();
            try
            {
                ModUpdateService.ApplyAsync(Request(directory), null, cancellation.Token, async (path, token) =>
                {
                    await Download(path, token);
                    cancellation.Cancel();
                }).GetAwaiter().GetResult();
                throw new Exception("预期取消");
            }
            catch (OperationCanceledException) { }
            Assert(File.ReadAllText(Path.Combine(directory, "old.jar")) == "old" && Directory.GetFileSystemEntries(directory).Length == 1);
        });
        check("Mod目标冲突不覆盖其它文件", () =>
        {
            var directory = DirectoryForTest();
            var request = Request(directory);
            File.WriteAllText(Path.Combine(directory, "new.jar"), "other");
            Fails(() => ModUpdateService.ApplyAsync(request, null, CancellationToken.None, Download).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(directory, "new.jar")) == "other" && File.ReadAllText(Path.Combine(directory, "old.jar")) == "old");
        });
        check("Mod原文件下载中变化不替换", () =>
        {
            var directory = DirectoryForTest();
            var request = Request(directory);
            Fails(() => ModUpdateService.ApplyAsync(request, null, CancellationToken.None, async (path, token) =>
            {
                await Download(path, token);
                File.Move(Path.Combine(directory, "old.jar"), Path.Combine(directory, "changed"));
                File.WriteAllText(Path.Combine(directory, "old.jar"), "external");
            }).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(directory, "old.jar")) == "external" && !File.Exists(Path.Combine(directory, "new.jar")));
        });
        check("Mod提交冲突回滚原文件", () =>
        {
            var directory = DirectoryForTest();
            var old = Path.Combine(directory, "old");
            var target = Path.Combine(directory, "target");
            var payload = Path.Combine(directory, "payload");
            File.WriteAllText(old, "old"); File.WriteAllText(target, "other"); File.WriteAllText(payload, "new");
            Fails(() => ModUpdateService.Commit(payload, old, target, Path.Combine(directory, "backup")));
            Assert(File.ReadAllText(old) == "old" && File.ReadAllText(target) == "other" && !File.Exists(Path.Combine(directory, "backup")));
        });
        check("Mod文件被占用时保持旧文件", () =>
        {
            var directory = DirectoryForTest();
            var request = Request(directory);
            using (File.Open(Path.Combine(directory, "old.jar"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Fails(() => ModUpdateService.ApplyAsync(request, null, CancellationToken.None, Download).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(directory, "old.jar")) == "old" && Directory.GetFileSystemEntries(directory).Length == 1);
        });
        check("Mod更新中拒绝启禁删除及第二任务等待可取消", () =>
        {
            var directory = DirectoryForTest();
            var request = Request(directory);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = ModUpdateService.ApplyAsync(request, null, CancellationToken.None, async (path, token) =>
            {
                reached.SetResult();
                await finish.Task;
                await Download(path, token);
            });
            reached.Task.GetAwaiter().GetResult();
            Fails(() => ModUpdateService.EnterMutation(directory));
            using var cancellation = new CancellationTokenSource();
            var second = ModUpdateService.ApplyAsync(request, null, cancellation.Token, Download);
            cancellation.Cancel();
            try { second.GetAwaiter().GetResult(); throw new Exception("预期取消"); }
            catch (OperationCanceledException) { }
            finish.SetResult();
            first.GetAwaiter().GetResult();
            using var mutation = ModUpdateService.EnterMutation(directory);
            Assert(File.ReadAllText(Path.Combine(directory, "new.jar")) == "new");
        });
        check("迁移期间禁止Mod更新且保留原文件", () =>
        {
            var directory = DirectoryForTest();
            var request = Request(directory);
            using (DataOperationGate.EnterMigration())
                Fails(() => ModUpdateService.ApplyAsync(request, null, CancellationToken.None, Download).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(directory, "old.jar")) == "old");
        });
        check("外部导入共享文件冲突保留源版本及目标", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(directory, "source");
            var versions = Path.Combine(directory, "versions");
            var libraries = Path.Combine(directory, "libraries");
            Directory.CreateDirectory(Path.Combine(source, "versions", "fixture"));
            File.WriteAllText(Path.Combine(source, "versions", "fixture", "fixture.json"), "{}");
            Directory.CreateDirectory(Path.Combine(source, "libraries"));
            Directory.CreateDirectory(libraries);
            File.WriteAllText(Path.Combine(source, "libraries", "same.jar"), "source");
            File.WriteAllText(Path.Combine(libraries, "same.jar"), "target");
            var result = MinecraftImportService.ImportCoreAsync(source, ["fixture"], new(true, true, false),
                versions, libraries, Path.Combine(directory, "assets"), null, CancellationToken.None).GetAwaiter().GetResult();
            Assert(result.Imported.Count == 1 && result.Failed.Count == 1);
            Assert(File.Exists(Path.Combine(source, "versions", "fixture", "fixture.json")));
            Assert(File.ReadAllText(Path.Combine(libraries, "same.jar")) == "target");
        });
        check("外部导入拒绝自动删除整个源目录", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(directory, "source");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "keep"), "keep");
            Fails(() => MinecraftImportService.ImportCoreAsync(source, [], new(true, true, true),
                Path.Combine(directory, "versions"), Path.Combine(directory, "libraries"), Path.Combine(directory, "assets"),
                null, CancellationToken.None).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(source, "keep")) == "keep");
        });
        check("外部导入只清理已校验选中版本并保留源存档", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(directory, "source");
            Directory.CreateDirectory(Path.Combine(source, "versions", "fixture"));
            File.WriteAllText(Path.Combine(source, "versions", "fixture", "fixture.json"), "{}");
            Directory.CreateDirectory(Path.Combine(source, "versions", "fixture", "saves", "world"));
            File.WriteAllText(Path.Combine(source, "versions", "fixture", "saves", "world", "level.dat"), "world");
            Directory.CreateDirectory(Path.Combine(source, "versions", "not-selected"));
            File.WriteAllText(Path.Combine(source, "versions", "not-selected", "keep"), "unselected");
            Directory.CreateDirectory(Path.Combine(source, "saves"));
            File.WriteAllText(Path.Combine(source, "saves", "keep"), "keep");
            var versions = Path.Combine(directory, "versions");
            var result = MinecraftImportService.ImportCoreAsync(source, ["fixture"], new(true, true, false),
                versions, Path.Combine(directory, "libraries"), Path.Combine(directory, "assets"), null,
                CancellationToken.None).GetAwaiter().GetResult();
            Assert(result.Failed.Count == 0 && File.Exists(Path.Combine(versions, "fixture", "fixture.json")));
            Assert(!Directory.Exists(Path.Combine(source, "versions", "fixture")));
            Assert(File.ReadAllText(Path.Combine(versions, "fixture", "saves", "world", "level.dat")) == "world");
            Assert(File.ReadAllText(Path.Combine(source, "versions", "not-selected", "keep")) == "unselected");
            Assert(File.ReadAllText(Path.Combine(source, "saves", "keep")) == "keep");
        });
        check("外部导入取消保留全部源数据", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(directory, "source");
            Directory.CreateDirectory(Path.Combine(source, "versions", "fixture"));
            File.WriteAllText(Path.Combine(source, "versions", "fixture", "fixture.json"), "{}");
            try
            {
                MinecraftImportService.ImportCoreAsync(source, ["fixture"], new(true, true, false),
                    Path.Combine(directory, "versions"), Path.Combine(directory, "libraries"), Path.Combine(directory, "assets"), null,
                    new CancellationToken(true)).GetAwaiter().GetResult();
                throw new Exception("预期取消");
            }
            catch (OperationCanceledException) { }
            Assert(File.Exists(Path.Combine(source, "versions", "fixture", "fixture.json")));
        });
        check("外部导入同名失败保留目标其它文件", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(directory, "source");
            var versions = Path.Combine(directory, "versions");
            Directory.CreateDirectory(Path.Combine(source, "versions", "fixture"));
            Directory.CreateDirectory(Path.Combine(versions, "fixture"));
            File.WriteAllText(Path.Combine(versions, "fixture", "keep"), "keep");
            var result = MinecraftImportService.ImportCoreAsync(source, ["fixture"], new(true, true, false),
                versions, Path.Combine(directory, "libraries"), Path.Combine(directory, "assets"), null,
                CancellationToken.None).GetAwaiter().GetResult();
            Assert(result.Failed.Count == 1 && File.ReadAllText(Path.Combine(versions, "fixture", "keep")) == "keep");
            Assert(Directory.Exists(Path.Combine(source, "versions", "fixture")));
        });
        check("外部导入固定版本请求且拒绝重复名称", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(directory, "source");
            var versions = Path.Combine(directory, "versions");
            Directory.CreateDirectory(Path.Combine(source, "versions", "fixture"));
            File.WriteAllText(Path.Combine(source, "versions", "fixture", "fixture.json"), "{}");
            var selected = new List<string> { "fixture" };
            var progress = new CallbackProgress<MinecraftImportService.Progress>(_ => selected.Clear());
            var result = MinecraftImportService.ImportCoreAsync(source, selected, new(false, false, false),
                versions, Path.Combine(directory, "libraries"), Path.Combine(directory, "assets"), progress,
                CancellationToken.None).GetAwaiter().GetResult();
            Assert(result.Imported.SequenceEqual(["fixture"]) && File.Exists(Path.Combine(versions, "fixture", "fixture.json")));

            var duplicate = MinecraftImportService.ImportCoreAsync(source, ["fixture", "FIXTURE"], new(false, false, false),
                Path.Combine(directory, "other-versions"), Path.Combine(directory, "other-libraries"),
                Path.Combine(directory, "other-assets"), null, CancellationToken.None);
            try { duplicate.GetAwaiter().GetResult(); throw new Exception("重复版本名称未被拒绝"); }
            catch (InvalidDataException) { }

            var emptyTarget = Path.Combine(directory, "empty-target");
            try
            {
                MinecraftImportService.ImportCoreAsync(source, [], new(false, false, false), emptyTarget,
                    Path.Combine(directory, "empty-libraries"), Path.Combine(directory, "empty-assets"), null,
                    new CancellationToken(true)).GetAwaiter().GetResult();
                throw new Exception("预取消空导入未被取消");
            }
            catch (OperationCanceledException) { }
            Assert(!Directory.Exists(emptyTarget));
        });
        check("外部导入全部源版本校验通过后才开始清理", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(directory, "source");
            var versions = Path.Combine(directory, "versions");
            foreach (var version in new[] { "first", "second" })
            {
                Directory.CreateDirectory(Path.Combine(source, "versions", version));
                File.WriteAllText(Path.Combine(source, "versions", version, version + ".json"), "{}");
            }

            var progress = new CallbackProgress<MinecraftImportService.Progress>(item =>
            {
                if (item.Message == "补齐 libraries / assets…")
                    File.WriteAllText(Path.Combine(source, "versions", "second", "changed.txt"), "changed");
            });
            var result = MinecraftImportService.ImportCoreAsync(source, ["first", "second"], new(true, true, false),
                versions, Path.Combine(directory, "libraries"), Path.Combine(directory, "assets"), progress,
                CancellationToken.None).GetAwaiter().GetResult();

            Assert(result.Imported.Count == 2 && result.Failed.Count == 1);
            Assert(Directory.Exists(Path.Combine(source, "versions", "first")));
            Assert(Directory.Exists(Path.Combine(source, "versions", "second")));
        });
        check("外部导入源清理移动失败回滚已隔离目录", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(directory, "source");
            var versions = Path.Combine(directory, "versions");
            foreach (var version in new[] { "first", "second" })
            {
                Directory.CreateDirectory(Path.Combine(source, "versions", version));
                File.WriteAllText(Path.Combine(source, "versions", version, version + ".json"), "{}");
            }

            var moveCount = 0;
            void MoveDirectory(string from, string to)
            {
                if (Interlocked.Increment(ref moveCount) == 2) throw new IOException("injected move failure");
                Directory.Move(from, to);
            }

            var plan = MinecraftImportPlan.Create(source, ["first", "second"], new(true, true, false), versions,
                Path.Combine(directory, "libraries"), Path.Combine(directory, "assets"));
            using var operation = DataOperationGate.EnterOperation();
            using var lease = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, plan.LeasePaths.ToArray());
            var result = MinecraftImportWorkflow.ExecuteAsync(plan, null, CancellationToken.None, MoveDirectory).GetAwaiter().GetResult();

            Assert(result.Imported.Count == 2 && result.Failed.Count == 1);
            Assert(File.Exists(Path.Combine(source, "versions", "first", "first.json")));
            Assert(File.Exists(Path.Combine(source, "versions", "second", "second.json")));
            Assert(!Directory.EnumerateDirectories(Path.Combine(source, "versions"), ".mtl-import-cleanup-*", SearchOption.TopDirectoryOnly).Any());
        });
        check("外部导入隔离区清理失败报告并保留源数据", () =>
        {
            var directory = DirectoryForTest();
            var source = Path.Combine(directory, "source");
            var versions = Path.Combine(directory, "versions");
            Directory.CreateDirectory(Path.Combine(source, "versions", "fixture"));
            File.WriteAllText(Path.Combine(source, "versions", "fixture", "fixture.json"), "{}");
            var plan = MinecraftImportPlan.Create(source, ["fixture"], new(true, true, false), versions,
                Path.Combine(directory, "libraries"), Path.Combine(directory, "assets"));
            using var operation = DataOperationGate.EnterOperation();
            using var lease = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, plan.LeasePaths.ToArray());
            var result = MinecraftImportWorkflow.ExecuteAsync(plan, null, CancellationToken.None,
                deleteDirectory: _ => throw new IOException("injected delete failure")).GetAwaiter().GetResult();

            var quarantine = Directory.EnumerateDirectories(Path.Combine(source, "versions"), ".mtl-import-cleanup-*", SearchOption.TopDirectoryOnly).Single();
            Assert(result.Imported.SequenceEqual(["fixture"]) && result.Failed.Count == 1);
            Assert(File.Exists(Path.Combine(quarantine, "fixture", "fixture.json")));
            Assert(File.Exists(Path.Combine(versions, "fixture", "fixture.json")));
        });
    }

    private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
