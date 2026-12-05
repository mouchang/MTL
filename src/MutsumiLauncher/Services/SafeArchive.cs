using System.IO;
using System.IO.Compression;

namespace MutsumiLauncher.Services;

public static class SafeArchive
{
    public const int MaxEntries = 100_000;
    public const long MaxEntryBytes = 4L * 1024 * 1024 * 1024;
    public const long MaxTotalBytes = 20L * 1024 * 1024 * 1024;

    /// <summary>在安装/下载开始之前校验整个压缩包，不写入任何文件。</summary>
    public static void Validate(ZipArchive archive)
    {
        if (archive.Entries.Count > MaxEntries)
            throw new InvalidDataException("整合包文件数量超出安全限制。");

        long total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/').TrimEnd('/');
            SafePaths.ValidateRelative(name);
            if (!seen.Add(name)) throw new InvalidDataException("整合包包含重复路径。");
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType == 0xA000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("整合包不能包含符号链接。");
            if (entry.Length > MaxEntryBytes || entry.Length > MaxTotalBytes - total)
                throw new InvalidDataException("整合包解压大小超出安全限制。");
            total += entry.Length;
        }
    }

    public static void Extract(ZipArchive archive, string prefix, string root, CancellationToken token,
        IProgress<double>? progress = null)
    {
        Validate(archive);
        // 先解析所有目标，避免后面的恶意条目让前面的文件先被覆盖。
        var files = archive.Entries
            .Where(e => e.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\'))
            .Select(e => (Entry: e, Target: SafePaths.ResolveFile(root, e.FullName[prefix.Length..])))
            .ToList();

        var total = files.Sum(file => file.Entry.Length);
        long done = 0;
        var lastReport = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (entry, target) in files)
        {
            token.ThrowIfCancellationRequested();
            SafePaths.ResolveFile(root, entry.FullName[prefix.Length..]);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // 先写同目录临时文件，再替换目标；不会跟随已有文件硬链接覆盖其它位置。
            var temp = SafePaths.ResolveFile(root, entry.FullName[prefix.Length..] + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var input = entry.Open())
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long written = 0;
                    int count;
                    while ((count = input.Read(buffer)) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        written += count;
                        if (written > entry.Length || written > MaxEntryBytes)
                            throw new InvalidDataException("解压内容超出声明大小。");
                        output.Write(buffer, 0, count);
                        done += count;
                        if (lastReport.ElapsedMilliseconds >= 150)
                        {
                            progress?.Report(total == 0 ? 0 : (double)done / total);
                            lastReport.Restart();
                        }
                    }
                    if (written != entry.Length) throw new InvalidDataException("整合包文件不完整。");
                }
                SafePaths.ResolveFile(root, entry.FullName[prefix.Length..]);
                File.Move(temp, target, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
    }
}
