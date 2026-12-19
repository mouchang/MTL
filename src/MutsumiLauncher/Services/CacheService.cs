using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>本地缓存（版本清单缓存 + 图标缓存）的统计与清理。</summary>
public static class CacheService
{
    public static IReadOnlyList<string> Roots => [AppPaths.CacheDir, IconCache.CacheDir];

    public static long GetSize(CancellationToken cancellationToken = default) => GetSize(Roots, cancellationToken);

    internal static long GetSize(IEnumerable<string> roots, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long total = 0;
        foreach (var path in Files(roots, cancellationToken))
            try { total += new FileInfo(path).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Error(ex, "cache size"); }
        return total;
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / 1073741824.0:0.##} GB",
        >= 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        >= 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes} B",
    };

    /// <summary>删除缓存文件，返回（文件数、释放字节数）。</summary>
    public static (int Files, long Freed) Clear() => Clear(Roots);

    internal static (int Files, long Freed) Clear(IEnumerable<string> roots)
    {
        using var operation = DataOperationGate.EnterOperation();
        var files = 0;
        var freed = 0L;

        foreach (var path in Files(roots, CancellationToken.None))
        {
            try
            {
                var length = new FileInfo(path).Length;
                File.Delete(path);
                files++;
                freed += length;
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "cache clear file");
            }
        }

        return (files, freed);
    }

    private static IEnumerable<string> Files(IEnumerable<string> roots, CancellationToken token)
    {
        var pending = new Stack<(string Root, string Directory)>(roots.Distinct(StringComparer.OrdinalIgnoreCase).Select(root => (root, root)));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out var item))
        {
            token.ThrowIfCancellationRequested();
            string[] entries;
            try
            {
                SafePaths.ResolveFile(item.Directory, ".mtl-probe");
                if (!Directory.Exists(item.Directory) || !visited.Add(Path.GetFullPath(item.Directory))) continue;
                entries = Directory.GetFileSystemEntries(item.Directory);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { AppLog.Error(ex, "cache enumerate"); continue; }
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                bool directory;
                try
                {
                    SafePaths.ResolveFile(item.Root, Path.GetRelativePath(item.Root, entry));
                    directory = Directory.Exists(entry);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                { AppLog.Error(ex, "cache path"); continue; }
                if (directory) pending.Push((item.Root, entry));
                else yield return entry;
            }
        }
    }
}
