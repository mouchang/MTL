using System.IO;
using System.IO.Compression;

namespace MutsumiLauncher.Services;

/// <summary>只有 Commit 以前的错误会回滚。提交后配置/进度/清理异常只能作为警告，不把完整实例报告为失败。</summary>
internal sealed class PackImportWorkflow(PackImportBackend backend)
{
    internal async Task<string> RunAsync(string filePath, IProgress<InstallProgress>? observer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var progress = new SafeProgress(observer);
        string installed;
        using (var archive = ZipFile.OpenRead(filePath))
        {
            var plan = await PackImportPlan.ReadAsync(archive, filePath, token).ConfigureAwait(false);
            progress.Report(new(2, $"读取整合包：{plan.Name}"));
            using var transaction = new PackImportTransaction(backend.VersionsRoot, backend.SettingsRoot);
            await backend.InstallBase(plan, transaction, progress, token).ConfigureAwait(false);
            transaction.CaptureProfile(SafeName(plan.Name));
            await new PackFileInstaller(backend).InstallAsync(plan, transaction.DirectoryPath, progress, token).ConfigureAwait(false);
            foreach (var prefix in plan.Overrides)
            {
                progress.Report(new(92, "解压整合包文件…"));
                SafeArchive.Extract(archive, prefix, transaction.DirectoryPath, token);
            }
            installed = transaction.Commit(token);
        } // 安装包句柄先关闭，再尝试清理 Windows 上的下载缓存。
        var selected = false;
        try { backend.Select(installed); selected = true; }
        catch (Exception ex) { AppLog.Error(ex, "select committed pack"); }
        progress.Report(new(100, selected ? $"整合包导入完成：{installed}" : $"实例已安装：{installed}；保存选中项失败，请从列表手动选择（安装包已保留）"));
        if (selected)
        {
            try { backend.DeleteInstaller(filePath); }
            catch (Exception ex) { AppLog.Error(ex, "cleanup committed pack installer"); }
        }
        return installed;
    }

    private static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        cleaned = cleaned.Length > 48 ? cleaned[..48].TrimEnd('.', ' ') : cleaned;
        try { return SafePaths.FileName(cleaned); }
        catch (InvalidDataException) { return "整合包"; }
    }
    private sealed class SafeProgress(IProgress<InstallProgress>? observer) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value)
        {
            try { observer?.Report(value); }
            catch (Exception ex) { AppLog.Error(ex, "pack import progress observer"); }
        }
    }
}
