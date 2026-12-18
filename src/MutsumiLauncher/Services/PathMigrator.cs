using System.IO;
using System.Security.Cryptography;

namespace MutsumiLauncher.Services;

/// <summary>
/// 目录迁移：复制并校验，保留旧目录。清理旧版目录由显式调用方另行决定。
/// </summary>
public static class PathMigrator
{
    public sealed record Result(bool Ok, int Files, long Bytes, string? Error);

    /// <summary>
    /// 老版本把配置 / 缓存 / 图标 / 日志写在 %LOCALAPPDATA%\
    /// Mutsumi Launcher。新版本一律放安装目录，首次启动时搬过来并删掉旧目录。
    /// </summary>
    public static void MigrateLegacyDataIfNeeded()
    {
        try
        {
            var legacy = AppPaths.LegacyDataRoot;
            var target = AppPaths.DataRoot;

            if (string.IsNullOrWhiteSpace(legacy) || !Directory.Exists(legacy)) return;
            if (Path.GetFullPath(legacy).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                return;

            // 新目录里已经有配置，说明已经搬过了
            if (File.Exists(Path.Combine(target, "config.json"))) return;

            AppLog.Info($"migrating legacy data: {legacy} -> {target}");

            var result = CopyDirectory(legacy, target, null, CancellationToken.None);

            if (!result.Ok)
            {
                AppLog.Info($"legacy migration failed: {result.Error}");
                return;
            }

            // 确认配置真的落过去了，再删旧目录
            if (!File.Exists(Path.Combine(target, "config.json")) && File.Exists(Path.Combine(legacy, "config.json")))
            {
                AppLog.Info("legacy migration: config.json 没搬过去，保留旧目录");
                return;
            }

            try
            {
                Directory.Delete(legacy, recursive: true);
                AppLog.Info($"legacy data removed: {legacy}");
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "remove legacy data dir");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "migrate legacy data");
        }
    }

    /// <summary>把 <paramref name="source"/> 整棵复制到 <paramref name="target"/>（可跨盘）。</summary>
    public static Result CopyDirectory(string source, string target, Action<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string? staging = null;
        var createdFiles = new List<string>();
        var createdDirectories = new List<string>();
        try
        {
            source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
            if (Overlaps(source, target))
                throw new InvalidDataException("源目录与目标目录不能相同或互相包含。");
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(source)) return new Result(false, 0, 0, "源目录不存在");
            // 先完整扫描，拒绝联接，避免复制外部数据或递归循环。
            var directories = new List<string>();
            var files = new List<string>();
            Scan(source, "", directories, files, cancellationToken);
            foreach (var relative in directories.Concat(files))
                SafePaths.ResolveFile(target, relative);
            SafePaths.ResolveFile(target, ".mtl-probe");
            staging = Path.Combine(target, ".mtl-migration-" + Guid.NewGuid().ToString("N"));
            EnsureDirectory(target, createdDirectories);
            Directory.CreateDirectory(staging);
            long bytes = 0;
            var hashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var relative in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var input = SafePaths.ResolveFile(source, relative);
                var staged = SafePaths.ResolveFile(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                using (var from = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var to = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = from.Read(buffer)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        to.Write(buffer, 0, read);
                        bytes += read;
                    }
                    to.Flush(flushToDisk: true);
                }
                var hash = Hash(input, cancellationToken);
                if (!hash.SequenceEqual(Hash(staged, cancellationToken)))
                    throw new IOException("复制校验失败或源文件在复制期间发生变化：" + relative);
                hashes.Add(relative, hash);
                var destination = SafePaths.ResolveFile(target, relative);
                if (Directory.Exists(destination)
                    || File.Exists(destination) && !hash.SequenceEqual(Hash(destination, cancellationToken)))
                    throw new IOException("目标存在不同内容，未覆盖：" + relative);
                progress?.Invoke($"已复制并校验 {hashes.Count}/{files.Count} 个文件 / {FormatSize(bytes)}");
            }
            // 提交前再检查源目录，避免在复制期间新增/删除文件后错误地报告完整迁移。
            var finalDirectories = new List<string>();
            var finalFiles = new List<string>();
            Scan(source, "", finalDirectories, finalFiles, cancellationToken);
            if (!files.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(finalFiles)
                || !directories.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(finalDirectories))
                throw new IOException("源目录在迁移期间发生变化，请停止游戏及下载后重试。");
            foreach (var (relative, hash) in hashes)
                if (!hash.SequenceEqual(Hash(SafePaths.ResolveFile(source, relative), cancellationToken)))
                    throw new IOException("源文件在迁移期间发生变化：" + relative);
            foreach (var relative in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureDirectory(SafePaths.ResolveFile(target, relative), createdDirectories);
            }
            foreach (var relative in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = SafePaths.ResolveFile(target, relative);
                if (File.Exists(destination))
                {
                    if (!hashes[relative].SequenceEqual(Hash(destination, cancellationToken)))
                        throw new IOException("目标文件在迁移期间发生变化：" + relative);
                    continue;
                }
                EnsureDirectory(Path.GetDirectoryName(destination)!, createdDirectories);
                File.Move(Path.Combine(staging, relative), destination); // 绝不覆盖现有文件
                createdFiles.Add(destination);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // 成功后 finally 不回滚正式文件。
            createdFiles.Clear();
            createdDirectories.Clear();
            return new Result(true, files.Count, bytes, null);
        }
        catch (OperationCanceledException)
        {
            return new Result(false, 0, 0, "已取消");
        }
        catch (Exception ex)
        {
            return new Result(false, 0, 0, ex.Message);
        }
        finally
        {
            foreach (var file in createdFiles.AsEnumerable().Reverse())
                TryCleanup(() => File.Delete(file));
            if (staging is not null && Directory.Exists(staging))
                TryCleanup(() => Directory.Delete(staging, recursive: true));
            foreach (var directory in createdDirectories.AsEnumerable().Reverse())
                TryCleanup(() => Directory.Delete(directory)); // 仅删空目录，保留外部新增内容
        }
    }

    internal static Result VerifyDirectory(string source, string target, CancellationToken cancellationToken = default)
    {
        try
        {
            source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
            if (Overlaps(source, target))
                throw new InvalidDataException("源目录与目标目录不能相同或互相包含。");
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(source) || !Directory.Exists(target))
                return new Result(false, 0, 0, "源目录或目标目录不存在");

            var sourceDirectories = new List<string>();
            var sourceFiles = new List<string>();
            Scan(source, "", sourceDirectories, sourceFiles, cancellationToken);
            var targetDirectories = new List<string>();
            var targetFiles = new List<string>();
            Scan(target, "", targetDirectories, targetFiles, cancellationToken);

            if (!sourceDirectories.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(targetDirectories)
                || !sourceFiles.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(targetFiles))
                return new Result(false, 0, 0, "源目录与导入副本的文件结构不同");

            long bytes = 0;
            foreach (var relative in sourceFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceFile = SafePaths.ResolveFile(source, relative);
                var targetFile = SafePaths.ResolveFile(target, relative);
                var sourceInfo = new FileInfo(sourceFile);
                var targetInfo = new FileInfo(targetFile);
                if (sourceInfo.Length != targetInfo.Length
                    || !Hash(sourceFile, cancellationToken).SequenceEqual(Hash(targetFile, cancellationToken)))
                    return new Result(false, 0, 0, "源文件与导入副本内容不同：" + relative);
                bytes += sourceInfo.Length;
            }

            return new Result(true, sourceFiles.Count, bytes, null);
        }
        catch (OperationCanceledException)
        {
            return new Result(false, 0, 0, "已取消");
        }
        catch (Exception ex)
        {
            return new Result(false, 0, 0, ex.Message);
        }
    }

    private static void TryCleanup(Action action)
    {
        try { action(); }
        catch (Exception ex) { AppLog.Error(ex, "migration cleanup"); }
    }

    internal static bool Overlaps(string a, string b)
    {
        a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)) + Path.DirectorySeparatorChar;
        b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)) + Path.DirectorySeparatorChar;
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureDirectory(string path, List<string> created)
    {
        if (Directory.Exists(path)) return;
        var parent = Path.GetDirectoryName(path);
        if (parent is not null) EnsureDirectory(parent, created);
        Directory.CreateDirectory(path);
        created.Add(path);
    }

    private static byte[] Hash(string path, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        return hash.GetHashAndReset();
    }

    private static void Scan(string root, string relative, List<string> directories, List<string> files,
        CancellationToken token)
    {
        SafePaths.ResolveFile(root, ".mtl-probe");
        foreach (var entry in Directory.EnumerateFileSystemEntries(Path.Combine(root, relative)))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetRelativePath(root, entry);
            SafePaths.ResolveFile(root, name);
            if (Directory.Exists(entry))
            {
                directories.Add(name);
                Scan(root, name, directories, files, token);
            }
            else files.Add(name);
        }
    }

    /// <summary>迁移前估算体积，界面用来提示。</summary>
    public static (int Files, long Bytes) Measure(string source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!Directory.Exists(source)) return (0, 0);

            var directories = new List<string>();
            var files = new List<string>();
            Scan(source, "", directories, files, cancellationToken);
            long bytes = 0;
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bytes += new FileInfo(Path.Combine(source, file)).Length;
            }
            return (files.Count, bytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return (0, 0);
        }
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024 / 1024:0.#} GB",
        >= 1024L * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        >= 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes} B",
    };

}
