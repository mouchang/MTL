using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>Copies selected external versions, fills shared dependencies, and optionally cleans verified sources.</summary>
internal static class MinecraftImportWorkflow
{
    internal static async Task<MinecraftImportService.Result> ExecuteAsync(MinecraftImportPlan plan,
        IProgress<MinecraftImportService.Progress>? progress, CancellationToken cancellationToken,
        Action<string, string>? moveDirectory = null, Action<string>? deleteDirectory = null)
    {
        moveDirectory ??= Directory.Move;
        deleteDirectory ??= DeleteSafely;
        var imported = new List<string>();
        var failed = new List<(string Name, string Reason)>();
        long totalBytes = 0;

        if (plan.Versions.Count == 0)
        {
            progress?.Report(new MinecraftImportService.Progress("完成", 100));
            return new MinecraftImportService.Result(imported, failed, totalBytes);
        }

        Directory.CreateDirectory(plan.VersionsDirectory);
        for (var index = 0; index < plan.Versions.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var version = plan.Versions[index];
            var percent = index * 100.0 / Math.Max(1, plan.Versions.Count);
            progress?.Report(new MinecraftImportService.Progress($"正在导入 {version}…", percent));

            try
            {
                var source = SafePaths.ResolveFile(plan.Root, "versions/" + version);
                var target = SafePaths.ResolveFile(plan.VersionsDirectory, version);
                if (!Directory.Exists(source))
                {
                    failed.Add((version, "源目录不存在"));
                    continue;
                }

                if (Directory.Exists(target) || File.Exists(target))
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

        if (plan.Options.CopySharedFiles && imported.Count > 0)
        {
            progress?.Report(new MinecraftImportService.Progress("补齐 libraries / assets…", 92));
            foreach (var (name, target) in new[]
                     {
                         ("libraries", plan.LibrariesDirectory),
                         ("assets", plan.AssetsDirectory),
                     })
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = SafePaths.ResolveFile(plan.Root, name);
                if (!Directory.Exists(source)) continue;
                var copy = await Task.Run(
                    () => PathMigrator.CopyDirectory(source, target, cancellationToken: cancellationToken), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!copy.Ok) failed.Add((name, copy.Error ?? "共享文件复制失败"));
            }
        }

        // 删除源版本前重新验证每个导入结果，确保共享文件和所有选中版本均成功。
        if (plan.Options.DeleteSourceVersions && failed.Count == 0)
        {
            var verifiedSources = new List<(string Version, string Source)>();
            foreach (var version in imported)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = SafePaths.ResolveFile(plan.Root, "versions/" + version);
                var target = SafePaths.ResolveFile(plan.VersionsDirectory, version);
                var verified = await Task.Run(
                    () => PathMigrator.VerifyDirectory(source, target, cancellationToken), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!verified.Ok)
                {
                    failed.Add((version, "源已变化，未删除：" + verified.Error));
                    break;
                }
                verifiedSources.Add((version, source));
            }

            // 所有源目录先原子移入隔离区。任何一次移动失败都恢复此前移动的源目录。
            if (failed.Count == 0 && verifiedSources.Count > 0)
            {
                var quarantine = Path.Combine(Path.GetDirectoryName(verifiedSources[0].Source)!,
                    ".mtl-import-cleanup-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(quarantine);
                try
                {
                    foreach (var (version, source) in verifiedSources)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                            throw new InvalidDataException("源版本目录已变成链接，停止清理：" + version);
                        var staged = SafePaths.ResolveFile(quarantine, version);
                        moveDirectory(source, staged);
                        if ((File.GetAttributes(staged) & FileAttributes.ReparsePoint) != 0)
                            throw new InvalidDataException("隔离的源版本目录是链接，停止清理：" + version);
                        var target = SafePaths.ResolveFile(plan.VersionsDirectory, version);
                        var stagedVerification = PathMigrator.VerifyDirectory(staged, target, cancellationToken);
                        if (!stagedVerification.Ok)
                            throw new IOException("源版本在清理提交期间发生变化：" + stagedVerification.Error);
                    }
                }
                catch (Exception ex)
                {
                    var rollbackErrors = new List<Exception>();
                    foreach (var (version, source) in verifiedSources.AsEnumerable().Reverse())
                    {
                        var staged = SafePaths.ResolveFile(quarantine, version);
                        if (!Directory.Exists(staged)) continue;
                        try
                        {
                            if (Directory.Exists(source) || File.Exists(source))
                                throw new IOException("源路径已被占用，无法恢复隔离目录：" + source);
                            moveDirectory(staged, source);
                        }
                        catch (Exception rollback) { rollbackErrors.Add(rollback); }
                    }

                    if (rollbackErrors.Count == 0)
                    {
                        try { Directory.Delete(quarantine, recursive: false); }
                        catch (Exception cleanup) { rollbackErrors.Add(cleanup); }
                    }

                    var message = "源版本清理提交失败，已尝试恢复源目录：" + ex.Message;
                    if (rollbackErrors.Count > 0)
                        message += "；恢复不完整，剩余数据保留在 " + quarantine;
                    failed.Add((verifiedSources[0].Version, message));
                    if (rollbackErrors.Count > 0)
                        AppLog.Error(new AggregateException(new[] { ex }.Concat(rollbackErrors)), "rollback imported source cleanup");
                    if (ex is OperationCanceledException && rollbackErrors.Count == 0) throw;
                }

                if (failed.Count == 0)
                {
                    try { deleteDirectory(quarantine); }
                    catch (Exception ex)
                    {
                        // 导入副本已提交；隔离副本保留以便人工恢复，并报告源清理未完成。
                        AppLog.Error(ex, "remove imported source quarantine " + quarantine);
                        failed.Add((verifiedSources[0].Version,
                            $"版本已导入，但源副本清理失败；源数据保留在 {quarantine}：{ex.Message}"));
                    }
                }
            }
        }

        progress?.Report(new MinecraftImportService.Progress("完成", 100));
        return new MinecraftImportService.Result(imported, failed, totalBytes);
    }

    internal static void DeleteSafely(string directory)
    {
        if (!Directory.Exists(directory)) return;
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("源目录已变成链接，停止清理。");

        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (Directory.Exists(entry)) Directory.Delete(entry);
                else File.Delete(entry);
            }
            else if (Directory.Exists(entry)) DeleteSafely(entry);
            else File.Delete(entry);
        }

        Directory.Delete(directory);
    }
}
