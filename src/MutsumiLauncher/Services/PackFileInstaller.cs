using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;

namespace MutsumiLauncher.Services;

/// <summary>先解析CF全部必需文件并检查冲突，再有界并发下载。任何失败等待全部写入退出后才允许回滚。</summary>
internal sealed class PackFileInstaller(PackImportBackend backend)
{
    internal async Task InstallAsync(PackImportPlan plan, string root, IProgress<InstallProgress> progress, CancellationToken token)
    {
        var downloads = new ConcurrentBag<PackDownload>(plan.Downloads);
        await Parallel.ForEachAsync(plan.Projects, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token }, async (project, ct) =>
        {
            var file = await RetryAsync(async () => await backend.GetFile(project.ProjectId, project.FileId, ct)
                ?? throw new IOException($"无法查询必需文件 #{project.ProjectId}/{project.FileId}"), ct);
            if (file.Id != project.FileId) throw new InvalidDataException("CurseForge 返回了错误的文件 ID。");
            downloads.Add(new("mods/" + SafePaths.FileName(file.FileName), [file.DownloadUrl], file.Sha1 ?? "", file.Length));
        }).ConfigureAwait(false);
        var files = downloads.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        long total = 0; var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            SafePaths.ResolveFile(root, file.Path);
            if (!paths.Add(file.Path.Replace('\\', '/'))) throw new InvalidDataException("整合包多个文件使用同一目标路径：" + file.Path);
            if (file.Size < 0 || file.Size > SafeArchive.MaxEntryBytes || file.Size > SafeArchive.MaxTotalBytes - total)
                throw new InvalidDataException("整合包文件总大小超出安全限制。");
            total += file.Size;
            if (file.Urls.Length == 0 || file.Urls.Any(url => !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0))
                throw new InvalidDataException("整合包文件地址必须使用无凭据的 HTTPS。");
            if (file.Sha1.Length != 0 && (file.Sha1.Length != 40 || !file.Sha1.All(Uri.IsHexDigit))) throw new InvalidDataException("整合包 SHA-1 无效。");
        }
        foreach (var path in paths)
        {
            var parent = path;
            while (parent.LastIndexOf('/') is var slash && slash >= 0)
            { parent = parent[..slash]; if (paths.Contains(parent)) throw new InvalidDataException("整合包文件与父目录冲突。"); }
        }
        var done = 0;
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = token }, async (file, ct) =>
        {
            await RetryAsync(async () => { await InstallFileAsync(file, root, ct); return true; }, ct);
            var current = Interlocked.Increment(ref done);
            progress.Report(new(62 + 30.0 * current / Math.Max(1, files.Length), $"整合包文件 {current}/{files.Length}…"));
        }).ConfigureAwait(false);
    }
    private async Task<T> RetryAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await action().ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (attempt < 2 && ex is IOException or System.Net.Http.HttpRequestException or TimeoutException)
            { await backend.Delay(TimeSpan.FromMilliseconds(400 * (attempt + 1)), token).ConfigureAwait(false); }
        }
    }
    private async Task InstallFileAsync(PackDownload file, string root, CancellationToken token)
    {
        var target = SafePaths.ResolveFile(root, file.Path);
        // 同大小不代表同文件；没有校验值绝不复用现有内容。
        if (File.Exists(target) && file.Sha1.Length > 0 && new FileInfo(target).Length == file.Size)
        {
            await using var existing = File.OpenRead(target);
            var hash = await SHA1.HashDataAsync(existing, token).ConfigureAwait(false);
            if (Convert.ToHexString(hash).Equals(file.Sha1, StringComparison.OrdinalIgnoreCase)) return;
        }
        var temp = SafePaths.ResolveFile(root, ".mtl-download-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sources = file.Urls.SelectMany(DownloadSources.ModFile).Distinct().ToArray();
            await backend.Download(sources, temp, file.Sha1.Length == 0 ? null : file.Sha1, file.Size, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            SafePaths.ResolveFile(root, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) { AppLog.Error(ex, "cleanup pack download"); }
        }
    }
}
