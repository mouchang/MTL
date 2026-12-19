using System.IO;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class ReliabilityTests
{
    internal static void Run(string root, Action<string, Action> check)
    {
        void Assert(bool value) { if (!value) throw new InvalidOperationException("断言失败"); }
        void Fails(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            throw new InvalidOperationException("预期 IO 失败");
        }
        (string Source, string Target) Pair()
        {
            var parent = Path.Combine(root, Guid.NewGuid().ToString("N"));
            var source = Path.Combine(parent, "source");
            Directory.CreateDirectory(source);
            return (source, Path.Combine(parent, "target"));
        }
        check("迁移校验复制并保留源及空目录", () =>
        {
            var (source, target) = Pair();
            Directory.CreateDirectory(Path.Combine(source, "empty"));
            File.WriteAllText(Path.Combine(source, "config.json"), "fixture");
            var result = PathMigrator.CopyDirectory(source, target);
            Assert(result.Ok && result.Files == 1 && Directory.Exists(Path.Combine(target, "empty")));
            Assert(File.ReadAllText(Path.Combine(source, "config.json")) == File.ReadAllText(Path.Combine(target, "config.json")));
            Assert(!Directory.EnumerateDirectories(target, ".mtl-migration-*").Any());
        });
        check("迁移冲突不覆盖目标且不留下新增文件", () =>
        {
            var (source, target) = Pair();
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(source, "new"), "new");
            File.WriteAllText(Path.Combine(source, "existing"), "source");
            File.WriteAllText(Path.Combine(target, "existing"), "target");
            var result = PathMigrator.CopyDirectory(source, target);
            Assert(!result.Ok && File.ReadAllText(Path.Combine(target, "existing")) == "target");
            Assert(Directory.GetFileSystemEntries(target).Length == 1);
        });
        check("迁移允许相同内容并保留目标额外文件", () =>
        {
            var (source, target) = Pair();
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(source, "same"), "same");
            File.WriteAllText(Path.Combine(target, "same"), "same");
            File.WriteAllText(Path.Combine(target, "extra"), "extra");
            Assert(PathMigrator.CopyDirectory(source, target).Ok);
            Assert(File.ReadAllText(Path.Combine(target, "extra")) == "extra");
        });
        check("迁移拒绝相同或互相包含目录", () =>
        {
            var (source, target) = Pair();
            Assert(!PathMigrator.CopyDirectory(source, source).Ok);
            Assert(!PathMigrator.CopyDirectory(source, Path.Combine(source, "child")).Ok);
            Assert(!PathMigrator.CopyDirectory(source, Path.GetDirectoryName(source)!).Ok);
            Assert(!Directory.Exists(target));
        });
        check("迁移取消清理暂存且不切换数据", () =>
        {
            var (source, target) = Pair();
            File.WriteAllText(Path.Combine(source, "fixture"), "fixture");
            using var cancellation = new CancellationTokenSource();
            var result = PathMigrator.CopyDirectory(source, target, _ => cancellation.Cancel(), cancellation.Token);
            Assert(!result.Ok && result.Error == "已取消" && !Directory.Exists(target));
            Assert(File.Exists(Path.Combine(source, "fixture")));
        });
        check("迁移检测复制期间源文件变化", () =>
        {
            var (source, target) = Pair();
            var file = Path.Combine(source, "fixture");
            File.WriteAllText(file, "old");
            var result = PathMigrator.CopyDirectory(source, target, _ => File.WriteAllText(file, "new"));
            Assert(!result.Ok && !Directory.Exists(target) && File.ReadAllText(file) == "new");
        });
        check("迁移拒绝源目录符号链接", () =>
        {
            var (source, target) = Pair();
            var external = Path.Combine(Path.GetDirectoryName(source)!, "external");
            Directory.CreateDirectory(external);
            var link = Path.Combine(source, "link");
            Directory.CreateSymbolicLink(link, external);
            try { Assert(!PathMigrator.CopyDirectory(source, target).Ok && !Directory.Exists(target)); }
            finally { Directory.Delete(link); }
        });
        check("迁移拒绝目标目录符号链接", () =>
        {
            var (source, target) = Pair();
            var external = Path.Combine(Path.GetDirectoryName(source)!, "external");
            Directory.CreateDirectory(external);
            Directory.CreateSymbolicLink(target, external);
            try { Assert(!PathMigrator.CopyDirectory(source, target).Ok && !Directory.EnumerateFileSystemEntries(external).Any()); }
            finally { Directory.Delete(target); }
        });
        check("原子写失败保留旧配置", () =>
        {
            var (source, _) = Pair();
            var path = Path.Combine(source, "config.json");
            File.WriteAllText(path, "old");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Fails(() => AtomicFile.WriteText(path, "new"));
            Assert(File.ReadAllText(path) == "old" && Directory.GetFiles(source).Length == 1);
        });
        check("配置保存同步待生效目录", () =>
        {
            var (source, target) = Pair();
            var active = Path.Combine(source, "config.json");
            var pending = Path.Combine(target, "config.json");
            AppConfig.WriteSnapshot(active, pending, "new");
            Assert(File.ReadAllText(active) == "new" && File.ReadAllText(pending) == "new");
        });
        check("旧配置写入失败回滚待生效配置", () =>
        {
            var (source, target) = Pair();
            Directory.CreateDirectory(target);
            var active = Path.Combine(source, "config.json");
            var pending = Path.Combine(target, "config.json");
            File.WriteAllText(active, "old");
            File.WriteAllText(pending, "old");
            using (File.Open(active, FileMode.Open, FileAccess.Read, FileShare.Read))
                Fails(() => AppConfig.WriteSnapshot(active, pending, "new"));
            Assert(File.ReadAllText(active) == "old" && File.ReadAllText(pending) == "old");
        });
        check("目录指针保存失败不覆盖目标原配置", () =>
        {
            var (source, target) = Pair();
            Directory.CreateDirectory(target);
            var pointer = Path.Combine(source, "data-root.txt");
            var config = Path.Combine(target, "config.json");
            File.WriteAllText(pointer, "old-pointer");
            File.WriteAllText(config, "old-config");
            using (File.Open(pointer, FileMode.Open, FileAccess.Read, FileShare.Read))
                Fails(() => AppPaths.PrepareSwitch(target, pointer, "new-config"));
            Assert(File.ReadAllText(pointer) == "old-pointer" && File.ReadAllText(config) == "old-config");
        });
        check("目录指针提交最新配置但不更改当前路径", () =>
        {
            var (source, target) = Pair();
            var before = AppPaths.DataRoot;
            var pointer = Path.Combine(source, "data-root.txt");
            AppPaths.PrepareSwitch(target, pointer, "fixture-config");
            Assert(AppPaths.DataRoot == before && File.ReadAllText(pointer) == target);
            Assert(File.ReadAllText(Path.Combine(target, "config.json")) == "fixture-config");
        });
        void Stage(PackImportTransaction transaction, string name)
        {
            File.WriteAllText(Path.Combine(transaction.DirectoryPath, transaction.Id + ".json"),
                "{\"id\":\"fixture\",\"mtlBaseVersion\":\"1.20.1\"}");
            File.WriteAllText(Path.Combine(transaction.DirectoryPath, transaction.Id + ".jar"), "fixture-jar");
            transaction.CaptureProfile(name);
        }
        check("整合包失败仅清理本次暂存目录", () =>
        {
            var (versions, settings) = Pair();
            var existing = Path.Combine(versions, "existing");
            Directory.CreateDirectory(existing);
            File.WriteAllText(Path.Combine(existing, "keep"), "keep");
            string temporary;
            using (var transaction = new PackImportTransaction(versions, settings))
            {
                Stage(transaction, "pack");
                transaction.ReserveTemporaryVersion();
                temporary = transaction.DirectoryPath;
            }
            Assert(!Directory.Exists(temporary) && Directory.GetDirectories(versions).Length == 1);
            Assert(File.ReadAllText(Path.Combine(existing, "keep")) == "keep");
        });
        check("整合包同名实例独立提交并强制初始隔离", () =>
        {
            var (versions, settings) = Pair();
            var existing = Path.Combine(versions, "pack");
            Directory.CreateDirectory(existing);
            File.WriteAllText(Path.Combine(existing, "keep"), "keep");
            using (var transaction = new PackImportTransaction(versions, settings))
            {
                Stage(transaction, "pack");
                Assert(transaction.Commit(CancellationToken.None) == "pack-2");
            }
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(versions, "pack-2", "pack-2.json")));
            Assert(json.RootElement.GetProperty("id").GetString() == "pack-2");
            Assert(File.ReadAllText(Path.Combine(existing, "keep")) == "keep");
            Assert(File.Exists(Path.Combine(versions, "pack-2", "pack-2.jar")));
            Assert(JsonSerializer.Deserialize<InstanceSettings>(File.ReadAllText(Path.Combine(settings, "pack-2.json")))!.VersionIsolation == true);
            Assert(!Directory.EnumerateDirectories(versions, PackImportTransaction.Prefix + "*").Any());
        });
        check("整合包取消提交保留已有实例及设置", () =>
        {
            var (versions, settings) = Pair();
            using (var transaction = new PackImportTransaction(versions, settings))
            {
                Stage(transaction, "pack");
                try { transaction.Commit(new CancellationToken(true)); throw new InvalidOperationException(); }
                catch (OperationCanceledException) { }
            }
            Assert(!Directory.EnumerateDirectories(versions).Any() && !Directory.Exists(settings));
        });
        check("整合包暂存实例不进入可启动列表", () =>
        {
            var (versions, settings) = Pair();
            using var transaction = new PackImportTransaction(versions, settings);
            Stage(transaction, "pack");
            Assert(GameLauncher.InstalledVersions(versions).Count == 0);
            transaction.Commit(CancellationToken.None);
            Assert(GameLauncher.InstalledVersions(versions).SequenceEqual(new[] { "pack" }));
        });
        check("整合包提交失败回滚设置且清理暂存", () =>
        {
            var (versions, settings) = Pair();
            using (var transaction = new PackImportTransaction(versions, settings))
            {
                Stage(transaction, "pack");
                var locked = Path.Combine(transaction.DirectoryPath, "locked");
                File.WriteAllText(locked, "fixture");
                using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
                    Fails(() => transaction.Commit(CancellationToken.None));
                Assert(!File.Exists(Path.Combine(settings, "pack.json")));
            }
            Assert(!Directory.EnumerateDirectories(versions).Any());
        });
        check("迁移提交中途失败回滚新增文件", () =>
        {
            var (source, target) = Pair();
            Directory.CreateDirectory(Path.Combine(source, "folder"));
            File.WriteAllText(Path.Combine(source, "first"), "fixture");
            File.WriteAllText(Path.Combine(source, "folder", "second"), "fixture");
            var locked = Path.Combine(source, "folder", "second");
            var result = PathMigrator.CopyDirectory(source, target, _ =>
            {
                // 目标目录变成文件，使提交失败；迁移不得删改这份外部内容。
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "folder"), "external");
            });
            Assert(!result.Ok && File.ReadAllText(Path.Combine(target, "folder")) == "external");
            Assert(!File.Exists(Path.Combine(target, "first")) && File.Exists(locked));
        });
        check("原版克隆不复用游戏文件且记录基础版本", () =>
        {
            var (source, target) = Pair();
            File.WriteAllText(Path.Combine(source, "1.20.1.json"), "{\"id\":\"1.20.1\",\"mainClass\":\"fixture.Main\"}");
            File.WriteAllText(Path.Combine(source, "1.20.1.jar"), "fixture");
            File.WriteAllText(Path.Combine(source, "options.txt"), "keep");
            InstanceMerger.CloneVanilla(source, "1.20.1", target, "pack");
            Assert(!File.Exists(Path.Combine(target, "options.txt")) && File.ReadAllText(Path.Combine(source, "options.txt")) == "keep");
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(target, "pack.json")));
            Assert(json.RootElement.GetProperty("id").GetString() == "pack" && json.RootElement.GetProperty("mtlBaseVersion").GetString() == "1.20.1");
        });
    }
}
