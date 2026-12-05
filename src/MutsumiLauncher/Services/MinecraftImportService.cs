using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>
/// 导入外部 .minecraft 的版本：复制到我们自己的 .minecraft\versions，
/// 成功后按用户选择删除源版本目录（或整个源 .minecraft）。
/// </summary>
public static class MinecraftImportService
{
    public sealed record VersionInfo(string Name, long Bytes, int Files);

    public sealed record Options(
        bool CopySharedFiles,
        bool DeleteSourceVersions,
        bool DeleteWholeSource);

    public sealed record Progress(string Message, double Percent);

    public sealed record Result(
        List<string> Imported,
        List<(string Name, string Reason)> Failed,
        long Bytes);

    /// <summary>扫描可导入的版本（带体积）。</summary>
    public static async Task<IReadOnlyList<VersionInfo>> ScanAsync(string root,
        CancellationToken cancellationToken = default)
    {
        var names = ExternalSourceService.ListVersions(root);
        var result = new List<VersionInfo>(names.Count);

        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var dir = Path.Combine(root, "versions", name);

            var (files, bytes) = await Task.Run(() => PathMigrator.Measure(dir), cancellationToken);
            result.Add(new VersionInfo(name, bytes, files));
        }

        return result;
    }

    /// <summary>把选中的版本复制进来；libraries / assets 只补缺失的文件。</summary>
    public static async Task<Result> ImportAsync(string root, IReadOnlyCollection<string> versions,
        Options options, IProgress<Progress>? progress = null,
        CancellationToken cancellationToken = default)
        => await ImportCoreAsync(root, versions, options, GamePaths.VersionsDir,
            GamePaths.LibrariesDir, GamePaths.AssetsDir, progress, cancellationToken);

    internal static async Task<Result> ImportCoreAsync(string root, IReadOnlyCollection<string> versions,
        Options options, string versionsDir, string librariesDir, string assetsDir,
        IProgress<Progress>? progress, CancellationToken cancellationToken)
    {
        using var operation = DataOperationGate.EnterOperation();
        using var instances = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use,
            versions.Select(version => SafePaths.ResolveFile(versionsDir, SafePaths.FileName(version))).Append(root).ToArray());
        // 整个 .minecraft 还可能有未勾选版本、存档、截图等；不能仅凭版本导入成功删除它。
        if (options.DeleteWholeSource)
            throw new InvalidOperationException("为保护未导入的存档和其它文件，不再自动删除整个源 .minecraft；请验证后自行清理。");
        if (options.DeleteSourceVersions && !options.CopySharedFiles)
            throw new InvalidOperationException("删除源版本前必须同时复制并校验共享依赖。");
        if (new[] { versionsDir, librariesDir, assetsDir }.Any(target => PathMigrator.Overlaps(root, target)))
            throw new InvalidDataException("源 .minecraft 不能与目标目录相同或互相包含。");
        var imported = new List<string>();
        var failed = new List<(string, string)>();
        long totalBytes = 0;

        Directory.CreateDirectory(versionsDir);

        var index = 0;

        foreach (var version in versions)
        {
            cancellationToken.ThrowIfCancellationRequested();

            index++;
            var percent = (index - 1) * 100.0 / Math.Max(1, versions.Count);

            progress?.Report(new Progress($"正在导入 {version}…", percent));

            try
            {
                SafePaths.FileName(version);
                var source = SafePaths.ResolveFile(root, "versions/" + version);
                var target = SafePaths.ResolveFile(versionsDir, version);

                if (!Directory.Exists(source))
                {
                    failed.Add((version, "源目录不存在"));
                    continue;
                }

                if (Directory.Exists(target))
                {
                    failed.Add((version, "本地已经有同名版本"));
                    continue;
                }

                var copy = await Task.Run(
                    () => PathMigrator.CopyDirectory(source, target, cancellationToken: cancellationToken), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                if (!copy.Ok)
                {
                    failed.Add((version, copy.Error ?? "复制失败"));
                    continue;
                }

                totalBytes += copy.Bytes;
                imported.Add(version);

            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "import " + version);
                failed.Add((version, ex.Message));
            }
        }

        if (options.CopySharedFiles && imported.Count > 0)
        {
            progress?.Report(new Progress("补齐 libraries / assets…", 92));
            foreach (var (sub, target) in new[] { ("libraries", librariesDir), ("assets", assetsDir) })
            {
                var source = SafePaths.ResolveFile(root, sub);
                if (!Directory.Exists(source)) continue;
                var copy = await Task.Run(() => PathMigrator.CopyDirectory(source, target,
                    cancellationToken: cancellationToken), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!copy.Ok) failed.Add((sub, copy.Error ?? "共享文件复制失败"));
            }
        }

        // 所有复制结束后才清理明确选中的源版本；任何失败或取消都保留源。
        if (options.DeleteSourceVersions && failed.Count == 0)
        {
            foreach (var version in imported)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = SafePaths.ResolveFile(root, "versions/" + version);
                var target = SafePaths.ResolveFile(versionsDir, version);
                // 删除前再校验一遍，源有改动则保留，不覆盖已导入内容。
                var verified = await Task.Run(() => PathMigrator.CopyDirectory(source, target,
                    cancellationToken: cancellationToken), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!verified.Ok) { failed.Add((version, "源已变化，未删除：" + verified.Error)); break; }
                try { SafeDelete(source); }
                catch (Exception ex) { failed.Add((version, "导入成功但源清理失败：" + ex.Message)); break; }
            }
        }

        progress?.Report(new Progress("完成", 100));
        return new Result(imported, failed, totalBytes);
    }

    /// <summary>逐项删除，遇到联接只删链接（和引用模块同一套安全逻辑）。</summary>
    private static void SafeDelete(string dir)
    {
        if (!Directory.Exists(dir)) return;
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("源目录已变成链接，停止清理。");

        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            try
            {
                var attributes = File.GetAttributes(entry);

                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    Directory.Delete(entry);
                    continue;
                }

                if (Directory.Exists(entry)) SafeDelete(entry);
                else File.Delete(entry);
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "delete " + entry);
                throw;
            }
        }

        Directory.Delete(dir);
    }
}
