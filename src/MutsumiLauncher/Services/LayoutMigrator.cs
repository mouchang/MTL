using System.IO;
using System.Security.Cryptography;

namespace MutsumiLauncher.Services;

/// <summary>旧布局迁移：完整暂存和校验后切换；源目录始终保留，冲突不覆盖。</summary>
public static class LayoutMigrator
{
    public sealed record Result(bool Ok, string? Error);
    private static readonly string[] Shared = ["versions", "libraries", "assets"];

    public static (int Files, long Bytes) Measure()
    {
        long bytes = 0;
        var files = 0;
        foreach (var name in Shared)
        {
            var (count, size) = PathMigrator.Measure(Path.Combine(GamePaths.Root, name));
            files += count;
            bytes += size;
        }
        return (files, bytes);
    }

    public static Result Migrate(Action<string>? progress = null)
    {
        var config = AppConfig.Current;
        var previous = config.LayoutVersion;
        var result = MigrateCore(GamePaths.Root, () =>
        {
            config.LayoutVersion = 2;
            try { config.Save(); }
            catch { config.LayoutVersion = previous; throw; }
            GamePaths.CommitLayoutMigration();
        }, progress);
        return result;
    }

    internal static Result MigrateCore(string root, Action commit, Action<string>? progress = null)
    {
        string? staging = null;
        var installed = new List<string>();
        var displaced = new List<string>();
        var snapshots = new Dictionary<string, Dictionary<string, string>>();
        IDisposable? migration = null;
        try
        {
            migration = DataOperationGate.EnterMigration();
            var target = SafePaths.ResolveFile(root, ".minecraft");
            staging = SafePaths.ResolveFile(root, ".mtl-layout-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            foreach (var name in Shared)
            {
                var source = SafePaths.ResolveFile(root, name);
                var destination = SafePaths.ResolveFile(target, name);
                var staged = SafePaths.ResolveFile(staging, "new/" + name);
                if (File.Exists(source) || File.Exists(destination))
                    throw new IOException("迁移目录被同名文件占用：" + name);
                // 先复制目标，再合并源；不同内容同名文件由校验复制拒绝，不覆盖任何一边。
                foreach (var input in new[] { destination, source })
                {
                    if (!Directory.Exists(input)) continue;
                    snapshots[input] = Snapshot(input);
                    progress?.Invoke($"正在复制并校验 {name}…");
                    var copy = PathMigrator.CopyDirectory(input, staged, progress);
                    if (!copy.Ok) throw new IOException(copy.Error);
                }
            }

            // 复制后、提交前复核全部输入，包括之前已复制的目录；外部写入则拒绝切换。
            foreach (var (input, before) in snapshots)
            {
                var after = Snapshot(input);
                if (before.Count != after.Count || before.Any(pair => !after.TryGetValue(pair.Key, out var hash) || hash != pair.Value))
                    throw new IOException("迁移期间目录发生变化，请停止游戏及外部文件操作后重试：" + input);
            }

            Directory.CreateDirectory(target);
            Directory.CreateDirectory(Path.Combine(staging, "old"));
            foreach (var name in Shared)
            {
                var staged = SafePaths.ResolveFile(staging, "new/" + name);
                if (!Directory.Exists(staged)) continue;
                var destination = SafePaths.ResolveFile(target, name);
                if (Directory.Exists(destination))
                {
                    Directory.Move(destination, Path.Combine(staging, "old", name));
                    displaced.Add(name);
                }
                Directory.Move(staged, destination);
                installed.Add(name);
            }
            commit();
            // 不删除源，也保留被替换的目标副本；失败/断电后均有明确的人工恢复入口。
            AppLog.Info($"layout migration complete; 原始目录保留于 {root}；目标旧副本：{staging}");
            return new Result(true, null);
        }
        catch (Exception ex)
        {
            var errors = new List<string>();
            if (staging is not null)
            {
                foreach (var name in installed.AsEnumerable().Reverse())
                {
                    try { Directory.Move(SafePaths.ResolveFile(root, ".minecraft/" + name), SafePaths.ResolveFile(staging, "new/" + name)); }
                    catch (Exception rollback) { errors.Add(rollback.Message); }
                }
                foreach (var name in displaced.AsEnumerable().Reverse())
                {
                    try { Directory.Move(SafePaths.ResolveFile(staging, "old/" + name), SafePaths.ResolveFile(root, ".minecraft/" + name)); }
                    catch (Exception rollback) { errors.Add(rollback.Message); }
                }
            }
            var error = ex.Message + (staging is null ? "" : $"\n源目录未删除；暂存/恢复目录：{staging}")
                        + (errors.Count == 0 ? "" : "\n回滚未完成：" + string.Join("；", errors));
            AppLog.Error(ex, "layout migration");
            return new Result(false, error);
        }
        finally { migration?.Dispose(); }
    }

    private static Dictionary<string, string> Snapshot(string root)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Scan(string directory)
        {
            SafePaths.ResolveFile(root, Path.GetRelativePath(root, directory) == "." ? ".mtl-probe" : Path.GetRelativePath(root, directory));
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var relative = Path.GetRelativePath(root, entry);
                SafePaths.ResolveFile(root, relative);
                if (Directory.Exists(entry)) { result.Add(relative + "/", "directory"); Scan(entry); }
                else
                {
                    using var stream = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read);
                    result.Add(relative, Convert.ToHexString(SHA256.HashData(stream)));
                }
            }
        }
        Scan(root);
        return result;
    }
}
