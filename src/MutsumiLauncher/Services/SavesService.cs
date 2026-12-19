using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>saves 目录里的一个世界。</summary>
public sealed record SaveWorld(
    string Folder,
    string Directory,
    string? Name,
    string? GameVersion,
    DateTimeOffset? LastPlayed,
    long SizeBytes,
    string? IconPath)
{
    /// <summary>界面上显示的名字：优先 level.dat 里的 LevelName，读不到就用文件夹名。</summary>
    public string DisplayName => SavesService.CleanName(Name) ?? Folder;
}

/// <summary>一个存档备份（zip）。</summary>
public sealed record SaveBackup(string Path, DateTime CreatedAt, long SizeBytes)
{
    public string FileName => System.IO.Path.GetFileName(Path);
}

/// <summary>
/// 存档管理：列世界、打包备份、还原、删除。
/// 备份放在 &lt;game&gt;/mtl-backups/saves/&lt;世界文件夹&gt;/&lt;时间戳&gt;.zip，
/// 每个世界一个子目录，避免不同世界互相匹配到对方的备份。
/// </summary>
public static class SavesService
{
    /// <summary>备份根目录名（放在游戏目录下，和 saves 平级）。</summary>
    public const string BackupFolderName = "mtl-backups";

    public static string SavesDirFor(string gameDir) => Path.Combine(gameDir, "saves");

    public static string BackupRootFor(string gameDir) => Path.Combine(gameDir, BackupFolderName, "saves");

    public static string BackupDirFor(string backupsDir, string worldFolder)
        => Path.Combine(backupsDir, SafeName(worldFolder));

    /// <summary>扫描存档目录。读不到的单个世界会被跳过，不影响其它世界。</summary>
    public static IReadOnlyList<SaveWorld> List(string savesDir)
    {
        if (!Directory.Exists(savesDir)) return [];

        var worlds = new List<SaveWorld>();

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(savesDir))
            {
                var folder = Path.GetFileName(dir);

                // 还原过程中的临时目录、被替换掉的旧目录都不是存档
                if (folder.StartsWith('.') || folder.Contains(".mtl-old-", StringComparison.OrdinalIgnoreCase))
                    continue;

                long size = 0;
                try
                {
                    size = DirectorySize(dir);
                }
                catch (Exception ex)
                {
                    AppLog.Error(ex, "size of save " + folder);
                }

                Nbt.LevelMeta? meta = null;
                try
                {
                    var levelDat = Path.Combine(dir, "level.dat");
                    if (File.Exists(levelDat)) meta = Nbt.ReadLevelDat(levelDat);
                }
                catch (Exception ex)
                {
                    AppLog.Error(ex, "level.dat of " + folder);
                }

                var icon = Path.Combine(dir, "icon.png");
                var lastPlayed = meta?.LastPlayed
                                 ?? new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir), TimeSpan.Zero);

                worlds.Add(new SaveWorld(
                    folder,
                    dir,
                    meta?.Name,
                    meta?.GameVersion,
                    lastPlayed,
                    size,
                    File.Exists(icon) ? icon : null));
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "scan saves");
        }

        return worlds
            .OrderByDescending(world => world.LastPlayed ?? DateTimeOffset.MinValue)
            .ThenBy(world => world.Folder, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>把这个世界打包成 zip；返回写好的备份。</summary>
    public static Task<SaveBackup> BackupAsync(string backupsDir, SaveWorld world,
        IProgress<double>? progress = null, CancellationToken token = default)
        => SaveTransactions.BackupAsync(backupsDir, world, progress, token);

    /// <summary>某个世界的备份，新的在前。</summary>
    public static IReadOnlyList<SaveBackup> ListBackups(string backupsDir, string worldFolder)
    {
        var dir = BackupDirFor(backupsDir, worldFolder);
        if (!Directory.Exists(dir)) return [];

        var backups = new List<SaveBackup>();

        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.zip"))
            {
                var info = new FileInfo(file);
                backups.Add(new SaveBackup(info.FullName, info.LastWriteTime, info.Length));
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "list save backups");
        }

        return backups.OrderByDescending(backup => backup.CreatedAt).ToList();
    }

    /// <summary>
    /// 校验、暂存解压后替换目录，返回保留的旧副本路径；回滚失败时错误包含恢复路径。
    /// </summary>
    public static Task<string?> RestoreAsync(SaveBackup backup, string worldDir,
        IProgress<double>? progress = null, CancellationToken token = default)
        => SaveTransactions.RestoreAsync(backup, worldDir, progress, token);

    public static void DeleteBackup(SaveBackup backup)
    {
        using var operation = DataOperationGate.EnterOperation();
        using var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, backup.Path);
        if (File.Exists(backup.Path)) File.Delete(backup.Path);
    }

    public static void DeleteWorld(SaveWorld world)
    {
        using var operation = DataOperationGate.EnterOperation();
        var path = SaveTransactions.WorldPath(world.Directory);
        using var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, path);
        using (SaveTransactions.LockSession(path)) { } // 删除前检查其它进程的世界锁
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    public static long DirectorySize(string dir)
    {
        long total = 0;

        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch
            {
                // 单个文件读不到就跳过
            }
        }

        return total;
    }

    /// <summary>去掉存档名里的 § 颜色代码（玩家真的会拿它给世界起名）。</summary>
    public static string? CleanName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var index = value.IndexOf('§');
        if (index < 0) return value.Trim();

        var builder = new System.Text.StringBuilder(value.Length);

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '§' && i + 1 < value.Length)
            {
                i++;  // 跳过 § 和它后面那个字符
                continue;
            }

            builder.Append(value[i]);
        }

        var cleaned = builder.ToString().Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>文件名里去不掉的非法字符换成下划线。</summary>
    private static string SafeName(string name)
        => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

}
