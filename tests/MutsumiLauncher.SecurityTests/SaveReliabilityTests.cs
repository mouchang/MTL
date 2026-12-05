using System.IO;
using System.IO.Compression;
using MutsumiLauncher.Services;

internal static class SaveReliabilityTests
{
    private sealed class Progress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Assert(bool value) { if (!value) throw new InvalidOperationException("断言失败"); }
        void Reject(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException) { return; }
            throw new Exception("预期操作被拒绝");
        }
        void Cancelled(Action action)
        {
            try { action(); }
            catch (OperationCanceledException) { return; }
            throw new Exception("预期取消");
        }
        var instancePath = Path.Combine(root, "gate-instance");
        check("运行租约阻止存档破坏及实例改名删除", () =>
        {
            using var running = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, instancePath);
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, Path.Combine(instancePath, "saves", "world")));
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, instancePath));
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, Path.Combine(instancePath, "mods")));
            using var other = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, instancePath + "-other");
        });
        check("安装可嵌套但不允许启动和删除同一实例", () =>
        {
            using var install = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, instancePath);
            using var nested = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, instancePath);
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, instancePath));
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, instancePath));
        });
        check("实际路径大小写及点段不会绕过租约", () =>
        {
            using var install = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, instancePath);
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, Path.Combine(instancePath.ToUpperInvariant(), ".")));
        });
        check("运行租约转交进程退出前不提前释放", () =>
        {
            var running = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, instancePath);
            var process = running.Retain();
            running.Dispose(); running.Dispose();
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, instancePath));
            process.Dispose(); process.Dispose();
            using var deletion = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, instancePath);
        });
        check("共享存档目录阻止另一实例启动", () =>
        {
            var shared = Path.Combine(root, "shared-saves");
            using var running = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, instancePath, shared);
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, instancePath + "-other", shared));
            Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, Path.Combine(shared, "world")));
        });
        if (memoryOnly) return;

        string Fixture()
        {
            var path = Path.Combine(root, "saves-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }
        SaveWorld World(string path)
        {
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "level.dat"), "fixture-level");
            Directory.CreateDirectory(Path.Combine(path, "region"));
            File.WriteAllText(Path.Combine(path, "region", "r.0.0.mca"), "fixture-region");
            return new SaveWorld(Path.GetFileName(path), path, null, null, null, 0, null);
        }
        SaveBackup Zip(string dir, params (string Name, string Content)[] files)
        {
            var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".zip");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                foreach (var file in files)
                {
                    using var writer = new StreamWriter(archive.CreateEntry(file.Name).Open());
                    writer.Write(file.Content);
                }
            return new SaveBackup(path, DateTime.Now, new FileInfo(path).Length);
        }
        check("备份校验后提交且暂存不出现在备份列表", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var backups = Path.Combine(dir, "backups");
            var seen = false;
            var result = SavesService.BackupAsync(backups, world, new Progress(value =>
            {
                if (value >= 1) return;
                seen = true;
                Assert(SavesService.ListBackups(backups, world.Folder).Count == 0);
            })).GetAwaiter().GetResult();
            Assert(seen && SavesService.ListBackups(backups, world.Folder).Count == 1);
            using var zip = ZipFile.OpenRead(result.Path);
            using var reader = new StreamReader(zip.GetEntry("region/r.0.0.mca")!.Open());
            Assert(reader.ReadToEnd() == "fixture-region");
            Assert(Directory.GetFiles(Path.GetDirectoryName(result.Path)!).Length == 1);
        });
        check("备份取消清理临时文件且保留源", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var backups = Path.Combine(dir, "backups");
            using var cts = new CancellationTokenSource();
            Cancelled(() => SavesService.BackupAsync(backups, world, new Progress(_ => cts.Cancel()), cts.Token).GetAwaiter().GetResult());
            Assert(File.Exists(Path.Combine(world.Directory, "level.dat")));
            Assert(Directory.GetFiles(SavesService.BackupDirFor(backups, world.Folder)).Length == 0);
        });
        check("源文件同大小改动也拒绝提交备份", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var backups = Path.Combine(dir, "backups");
            Reject(() => SavesService.BackupAsync(backups, world, new Progress(value =>
            {
                if (value == 0.8) File.WriteAllText(Path.Combine(world.Directory, "level.dat"), "changed-level");
            })).GetAwaiter().GetResult());
            Assert(SavesService.ListBackups(backups, world.Folder).Count == 0);
        });
        check("源文件新增拒绝提交备份", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            Reject(() => SavesService.BackupAsync(Path.Combine(dir, "backups"), world, new Progress(value =>
            {
                if (value == 0.8) File.WriteAllText(Path.Combine(world.Directory, "new"), "new");
            })).GetAwaiter().GetResult());
        });
        check("源文件占用导致备份失败而非半成品", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var backups = Path.Combine(dir, "backups");
            using (File.Open(Path.Combine(world.Directory, "level.dat"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                Reject(() => SavesService.BackupAsync(backups, world).GetAwaiter().GetResult());
            Assert(SavesService.ListBackups(backups, world.Folder).Count == 0);
        });
        check("运行中服务拒绝备份还原删除存档", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var zip = Zip(dir, ("level.dat", "new"));
            using (InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, dir))
            {
                Reject(() => SavesService.BackupAsync(Path.Combine(dir, "backups"), world).GetAwaiter().GetResult());
                Reject(() => SavesService.RestoreAsync(zip, world.Directory).GetAwaiter().GetResult());
                Reject(() => SavesService.DeleteWorld(world));
            }
            Assert(File.ReadAllText(Path.Combine(world.Directory, "level.dat")) == "fixture-level");
        });
        check("其它进程占用session.lock时禁止存档操作", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var zip = Zip(dir, ("level.dat", "new"));
            using (File.Open(Path.Combine(world.Directory, "session.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                Reject(() => SavesService.BackupAsync(Path.Combine(dir, "backups"), world).GetAwaiter().GetResult());
                Reject(() => SavesService.RestoreAsync(zip, world.Directory).GetAwaiter().GetResult());
                Reject(() => SavesService.DeleteWorld(world));
            }
            Assert(File.ReadAllText(Path.Combine(world.Directory, "level.dat")) == "fixture-level");
        });
        check("新备份不包含session.lock且兼容旧备份还原", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            File.WriteAllText(Path.Combine(world.Directory, "session.lock"), "old-lock");
            var backup = SavesService.BackupAsync(Path.Combine(dir, "backups"), world).GetAwaiter().GetResult();
            using (var archive = ZipFile.OpenRead(backup.Path)) Assert(archive.GetEntry("session.lock") is null);
            SavesService.RestoreAsync(Zip(dir, ("level.dat", "new"), ("session.lock", "stale")), world.Directory).GetAwaiter().GetResult();
            Assert(!File.Exists(Path.Combine(world.Directory, "session.lock")));
        });
        check("还原拒绝重复路径并保留原存档", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var backup = Zip(dir, ("level.dat", "new"), ("LEVEL.DAT", "other"));
            Reject(() => SavesService.RestoreAsync(backup, world.Directory).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(world.Directory, "level.dat")) == "fixture-level");
        });
        check("备份目录不能位于世界内部", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            Reject(() => SavesService.BackupAsync(Path.Combine(world.Directory, "backups"), world).GetAwaiter().GetResult());
            Assert(!Directory.Exists(Path.Combine(world.Directory, "backups")));
        });
        check("Mod更新期间实例不能被删除或启动", () =>
        {
            var dir = Fixture();
            var mods = Path.Combine(dir, "mods"); Directory.CreateDirectory(mods);
            using (ModUpdateService.EnterMutation(mods))
            {
                Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, dir));
                Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, dir));
            }
            using var deletion = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, dir);
        });
        check("还原成功保留完整旧副本", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var zip = Zip(dir, ("level.dat", "new"), ("region/new.mca", "new-region"));
            var old = SavesService.RestoreAsync(zip, world.Directory).GetAwaiter().GetResult();
            Assert(old is not null && File.ReadAllText(Path.Combine(old, "level.dat")) == "fixture-level");
            Assert(File.ReadAllText(Path.Combine(world.Directory, "level.dat")) == "new");
            Assert(!File.Exists(Path.Combine(world.Directory, "region", "r.0.0.mca")));
            Assert(!SavesService.List(dir).Any(w => w.Directory == old));
        });
        check("同秒多次备份不覆盖已有正式文件", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var backups = Path.Combine(dir, "backups");
            var first = SavesService.BackupAsync(backups, world).GetAwaiter().GetResult();
            var original = File.ReadAllBytes(first.Path);
            var second = SavesService.BackupAsync(backups, world).GetAwaiter().GetResult();
            Assert(first.Path != second.Path && original.SequenceEqual(File.ReadAllBytes(first.Path)));
            Assert(SavesService.ListBackups(backups, world.Folder).Count == 2);
        });
        check("预取消备份和还原均不修改原数据", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var backup = Zip(dir, ("level.dat", "new"));
            var token = new CancellationToken(true);
            Cancelled(() => SavesService.BackupAsync(Path.Combine(dir, "backups"), world, token: token).GetAwaiter().GetResult());
            Cancelled(() => SavesService.RestoreAsync(backup, world.Directory, token: token).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(world.Directory, "level.dat")) == "fixture-level");
            Assert(!Directory.Exists(Path.Combine(dir, "backups")));
        });
        check("还原到缺失世界不会伪造旧副本", () =>
        {
            var dir = Fixture();
            var target = Path.Combine(dir, "new-world");
            var previous = SavesService.RestoreAsync(Zip(dir, ("level.dat", "new")), target).GetAwaiter().GetResult();
            Assert(previous is null && File.ReadAllText(Path.Combine(target, "level.dat")) == "new");
        });
        check("备份拒绝缺失level.dat而保留其它数据", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            File.Delete(Path.Combine(world.Directory, "level.dat"));
            Reject(() => SavesService.BackupAsync(Path.Combine(dir, "backups"), world).GetAwaiter().GetResult());
            Assert(File.Exists(Path.Combine(world.Directory, "region", "r.0.0.mca")));
        });
        check("还原提交前取消保留原世界并清理暂存", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var zip = Zip(dir, ("level.dat", "new"));
            using var cts = new CancellationTokenSource();
            Cancelled(() => SavesService.RestoreAsync(zip, world.Directory, new Progress(value =>
            {
                if (value >= 0.9) cts.Cancel();
            }), cts.Token).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(world.Directory, "level.dat")) == "fixture-level");
            Assert(Directory.GetDirectories(dir).Length == 1);
        });
        check("还原期间禁止删除原实例和备份文件", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var zip = Zip(dir, ("level.dat", "new"));
            SavesService.RestoreAsync(zip, world.Directory, new Progress(value =>
            {
                if (value != 0.1) return;
                Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, dir));
                Reject(() => SavesService.DeleteBackup(zip));
            })).GetAwaiter().GetResult();
        });
        foreach (var name in new[] { "../escape", "region/../../escape", "CON", "level.dat:stream" })
            check("还原拒绝不安全路径 " + name, () =>
            {
                var dir = Fixture();
                var world = World(Path.Combine(dir, "world"));
                var zip = Zip(dir, ("level.dat", "new"), (name, "bad"));
                Reject(() => SavesService.RestoreAsync(zip, world.Directory).GetAwaiter().GetResult());
                Assert(File.ReadAllText(Path.Combine(world.Directory, "level.dat")) == "fixture-level");
            });
        check("还原拒绝非世界ZIP及空level.dat", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            foreach (var zip in new[] { Zip(dir, ("other", "not-world")), Zip(dir, ("level.dat", "")), Zip(dir) })
                Reject(() => SavesService.RestoreAsync(zip, world.Directory).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(world.Directory, "level.dat")) == "fixture-level");
        });
        check("损坏ZIP失败不改原存档", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var zip = Zip(dir, ("level.dat", "new"));
            File.WriteAllText(zip.Path, "not a zip");
            Reject(() => SavesService.RestoreAsync(zip, world.Directory).GetAwaiter().GetResult());
            Assert(File.Exists(Path.Combine(world.Directory, "level.dat")));
        });
        check("还原提交失败自动回滚", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var temp = Path.Combine(dir, "temp"); Directory.CreateDirectory(temp);
            var old = Path.Combine(dir, "old");
            Reject(() => SaveTransactions.Commit(temp, world.Directory, old, (from, to) =>
            {
                if (from == temp) throw new IOException("injected commit failure");
                Directory.Move(from, to);
            }));
            Assert(File.Exists(Path.Combine(world.Directory, "level.dat")) && !Directory.Exists(old));
        });
        check("回滚失败保留旧副本并报告恢复路径", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var temp = Path.Combine(dir, "temp"); Directory.CreateDirectory(temp);
            var old = Path.Combine(dir, "old");
            try
            {
                SaveTransactions.Commit(temp, world.Directory, old, (from, to) =>
                {
                    if (from != world.Directory) throw new IOException("injected failure");
                    Directory.Move(from, to);
                });
                throw new Exception("预期回滚失败");
            }
            catch (IOException ex) { Assert(ex.Message.Contains(old)); }
            Assert(File.ReadAllText(Path.Combine(old, "level.dat")) == "fixture-level");
        });
        check("目录链接别名不能绕过运行租约", () =>
        {
            var dir = Fixture();
            var target = Path.Combine(dir, "target"); Directory.CreateDirectory(target);
            var link = Path.Combine(dir, "link");
            Directory.CreateSymbolicLink(link, target);
            try
            {
                using var running = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, link);
                Reject(() => InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, target));
            }
            finally { Directory.Delete(link); }
        });
        check("备份拒绝世界内部链接且不读取外部数据", () =>
        {
            var dir = Fixture();
            var world = World(Path.Combine(dir, "world"));
            var outside = Path.Combine(dir, "outside"); Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "private"), "keep");
            var link = Path.Combine(world.Directory, "link"); Directory.CreateSymbolicLink(link, outside);
            try { Reject(() => SavesService.BackupAsync(Path.Combine(dir, "backups"), world).GetAwaiter().GetResult()); }
            finally { Directory.Delete(link); }
            Assert(File.ReadAllText(Path.Combine(outside, "private")) == "keep");
        });
        check("世界目录链接拒绝删除与还原而保留实际世界", () =>
        {
            var dir = Fixture();
            var actual = World(Path.Combine(dir, "actual"));
            var link = Path.Combine(dir, "link"); Directory.CreateSymbolicLink(link, actual.Directory);
            try
            {
                var world = actual with { Directory = link, Folder = "link" };
                Reject(() => SavesService.DeleteWorld(world));
                Reject(() => SavesService.RestoreAsync(Zip(dir, ("level.dat", "new")), link).GetAwaiter().GetResult());
                Assert(File.ReadAllText(Path.Combine(actual.Directory, "level.dat")) == "fixture-level");
            }
            finally { Directory.Delete(link); }
        });
    }
}
