using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace MutsumiLauncher.Services;

internal static class SaveTransactions
{
    private sealed record Snapshot(string Relative, long Size, DateTime Modified, byte[] Hash);

    internal static string WorldPath(string path)
    {
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("世界目录本身是链接，请从实际存档目录操作，避免替换或删除错误的目标。");
        var world = InstanceOperationGate.CanonicalPath(path);
        SafePaths.ResolveFile(world, ".mtl-path-check");
        return world;
    }

    private static List<string> Files(string root, CancellationToken token)
    {
        var result = new List<string>();
        var pending = new Stack<string>();
        var entries = 0;
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (++entries > SafeArchive.MaxEntries) throw new InvalidDataException("存档目录项数量超出安全限制。");
                SafePaths.ResolveFile(root, Path.GetRelativePath(root, entry));
                if (Directory.Exists(entry)) pending.Push(entry);
                else
                {
                    // session.lock 是运行期锁，不是世界数据，不能随备份还原。
                    if (Path.GetRelativePath(root, entry).Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
                    result.Add(entry);
                    if (result.Count > SafeArchive.MaxEntries) throw new InvalidDataException("存档文件数超出安全限制。");
                }
            }
        }
        return result.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static IDisposable? LockSession(string root)
    {
        var path = SafePaths.ResolveFile(root, "session.lock");
        if (!File.Exists(path)) return null;
        try { return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("存档 session.lock 正被使用，请退出其它启动器启动的游戏后重试。", ex); }
    }

    private static void ValidateWorld(string root)
    {
        var level = SafePaths.ResolveFile(root, "level.dat");
        if (!File.Exists(level) || new FileInfo(level).Length == 0)
            throw new InvalidDataException("不是有效的世界目录：缺少非空 level.dat。未修改原存档。");
    }

    internal static async Task<SaveBackup> BackupAsync(string backupsDir, SaveWorld world,
        IProgress<double>? progress, CancellationToken token)
    {
        using var operation = DataOperationGate.EnterOperation();
        var root = WorldPath(world.Directory);
        var targetDir = InstanceOperationGate.CanonicalPath(SavesService.BackupDirFor(backupsDir, SafePaths.FileName(world.Folder)));
        if (PathMigrator.Overlaps(root, targetDir)) throw new InvalidDataException("备份目录不能与世界目录重叠。");
        using var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, root, targetDir);
        return await Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            ValidateWorld(root);
            using var session = LockSession(root);
            Directory.CreateDirectory(targetDir);
            var id = Guid.NewGuid().ToString("N");
            var temp = SafePaths.ResolveFile(targetDir, ".mtl-backup-" + id + ".tmp");
            var target = SafePaths.ResolveFile(targetDir, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + id + ".zip");
            try
            {
                var files = Files(root, token);
                long total = 0;
                foreach (var file in files)
                {
                    var size = new FileInfo(file).Length;
                    if (size > SafeArchive.MaxEntryBytes || size > SafeArchive.MaxTotalBytes - total)
                        throw new InvalidDataException("存档大小超出安全限制。");
                    total += size;
                }
                var snapshots = new List<Snapshot>();
                long done = 0;
                var lastReport = System.Diagnostics.Stopwatch.StartNew();
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    foreach (var file in files)
                    {
                        token.ThrowIfCancellationRequested();
                        var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                        SafePaths.ResolveFile(root, relative);
                        var before = new FileInfo(file);
                        var size = before.Length;
                        if (size > SafeArchive.MaxEntryBytes || size > SafeArchive.MaxTotalBytes - done)
                            throw new InvalidDataException("备份期间存档大小超出安全限制。");
                        var modified = before.LastWriteTimeUtc;
                        var entry = archive.CreateEntry(relative, CompressionLevel.Fastest);
                        var timestamp = before.LastWriteTime;
                        entry.LastWriteTime = timestamp.Year is >= 1980 and <= 2107 ? timestamp : new DateTime(1980, 1, 1);
                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var destination = entry.Open();
                        var buffer = new byte[81920];
                        long copied = 0;
                        int read;
                        while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                        {
                            copied += read;
                            if (copied > size) throw new IOException("备份期间源文件发生变化。");
                            hash.AppendData(buffer, 0, read);
                            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                            done += read;
                            if (lastReport.ElapsedMilliseconds >= 150)
                            {
                                progress?.Report(total == 0 ? 0 : done * 0.8 / total);
                                lastReport.Restart();
                            }
                        }
                        if (copied != size) throw new IOException("备份期间源文件大小发生变化。");
                        snapshots.Add(new Snapshot(relative, size, modified, hash.GetHashAndReset()));
                    }
                }
                progress?.Report(0.8);
                // 关闭 ZIP 后重读全部条目，校验可读性及内容，而不是只检查中央目录。
                using (var archive = ZipFile.OpenRead(temp))
                {
                    SafeArchive.Validate(archive);
                    foreach (var snapshot in snapshots)
                    {
                        token.ThrowIfCancellationRequested();
                        using var entry = archive.GetEntry(snapshot.Relative)!.Open();
                        var archiveHash = await SHA256.HashDataAsync(entry, token).ConfigureAwait(false);
                        if (!snapshot.Hash.SequenceEqual(archiveHash))
                            throw new InvalidDataException("备份内容校验失败。");
                    }
                }
                if (!Files(root, token).Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
                    .SequenceEqual(snapshots.Select(s => s.Relative), StringComparer.OrdinalIgnoreCase))
                    throw new IOException("备份期间存档文件列表发生变化。");
                foreach (var snapshot in snapshots)
                {
                    token.ThrowIfCancellationRequested();
                    var file = SafePaths.ResolveFile(root, snapshot.Relative);
                    var info = new FileInfo(file);
                    using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var currentHash = await SHA256.HashDataAsync(source, token).ConfigureAwait(false);
                    if (info.Length != snapshot.Size || info.LastWriteTimeUtc != snapshot.Modified
                        || !snapshot.Hash.SequenceEqual(currentHash))
                        throw new IOException("备份期间源文件发生变化，未提交备份。");
                }
                token.ThrowIfCancellationRequested();
                File.Move(temp, target); // 不覆盖已有备份；提交后不再响应本次取消
                var result = new FileInfo(target);
                progress?.Report(1);
                return new SaveBackup(target, result.LastWriteTime, result.Length);
            }
            finally { CleanupFile(temp); }
        }, token).ConfigureAwait(false);
    }

    internal static async Task<string?> RestoreAsync(SaveBackup backup, string worldDir,
        IProgress<double>? progress, CancellationToken token)
    {
        using var operation = DataOperationGate.EnterOperation();
        var world = WorldPath(worldDir);
        using var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, world, backup.Path);
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(world) ?? throw new InvalidDataException("世界目录不合法。");
            Directory.CreateDirectory(parent);
            var temp = SafePaths.ResolveFile(parent, ".mtl-restore-" + Guid.NewGuid().ToString("N"));
            var old = SafePaths.ResolveFile(parent, Path.GetFileName(world) + ".mtl-old-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var session = Directory.Exists(world) ? LockSession(world) : null;
                using (var archive = ZipFile.OpenRead(backup.Path))
                {
                    SafeArchive.Validate(archive);
                    if (!archive.Entries.Any(e => e.FullName.Equals("level.dat", StringComparison.Ordinal) && e.Length > 0))
                        throw new InvalidDataException("备份缺少非空 level.dat，不能还原为世界。");
                    progress?.Report(0.1);
                    SafeArchive.Extract(archive, "", temp, token,
                        progress is null ? null : new InlineProgress(value => progress.Report(0.1 + value * 0.7)));
                }
                ValidateWorld(temp);
                // 兼容旧备份，但不恢复旧的运行锁。
                var restoredLock = SafePaths.ResolveFile(temp, "session.lock");
                if (File.Exists(restoredLock)) File.Delete(restoredLock);
                progress?.Report(0.9);
                token.ThrowIfCancellationRequested();
                SafePaths.ResolveFile(parent, Path.GetFileName(world));
                session?.Dispose(); // Windows 移动目录前释放自己的句柄；进程内租约仍持续到提交结束
                var previous = Commit(temp, world, old);
                progress?.Report(1);
                return previous;
            }
            finally { CleanupDirectory(temp); }
        }, token).ConfigureAwait(false);
    }

    // 只在短提交阶段忽略取消；保留旧副本，避免清理错误掩盖还原结果。
    internal static string? Commit(string temp, string world, string old,
        Action<string, string>? move = null)
    {
        move ??= Directory.Move;
        var hadWorld = Directory.Exists(world);
        if (hadWorld) move(world, old);
        try { move(temp, world); }
        catch (Exception installError)
        {
            if (hadWorld)
            {
                try { move(old, world); }
                catch (Exception rollbackError)
                {
                    throw new IOException("还原失败且无法自动回滚。原存档保留于：" + old,
                        new AggregateException(installError, rollbackError));
                }
            }
            throw new IOException(hadWorld ? "还原失败，已恢复原存档。" : "还原失败，未创建存档。", installError);
        }
        return hadWorld ? old : null;
    }

    private static void CleanupFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { AppLog.Error(ex, "cleanup backup staging " + path); }
    }
    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
    private static void CleanupDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (Exception ex) { AppLog.Error(ex, "cleanup restore staging " + path); }
    }
}
