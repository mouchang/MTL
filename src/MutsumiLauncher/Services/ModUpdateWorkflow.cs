using System.IO;

namespace MutsumiLauncher.Services;

internal sealed record ModUpdateJob(string Instance, string DisplayName, ModUpdateRequest Request);
internal sealed record ModUpdateProgress(double Percent, string Message);
internal sealed record ModUpdateFailure(string FileName, string Message);
internal sealed record ModUpdateResult(int Total, int Succeeded, IReadOnlyList<ModUpdateFailure> Failures, bool Cancelled, string? Error = null)
{
    internal string Message => Error is null ? $"已处理 {Succeeded + Failures.Count}/{Total}，成功 {Succeeded}，失败 {Failures.Count}" : "更新失败：" + Error;
}

/// <summary>单条和批量更新共用的执行器。不持有页面模型；实例、路径和下载源在排队前固定。</summary>
internal sealed class ModUpdateWorkflow
{
    private readonly Func<ModUpdateRequest, IProgress<DownloadProgress>, CancellationToken, Task> _apply;
    private readonly Action<string, string> _removeCached;

    internal ModUpdateWorkflow(
        Func<ModUpdateRequest, IProgress<DownloadProgress>, CancellationToken, Task>? apply = null,
        Action<string, string>? removeCached = null)
    {
        _apply = apply ?? ((request, progress, token) => Task.Run(() => ModUpdateService.ApplyAsync(request, progress, token), token));
        _removeCached = removeCached ?? ModUpdateCache.Remove;
    }

    internal async Task<ModUpdateResult> RunAsync(DownloadTask task, IReadOnlyList<ModUpdateJob> jobs,
        IProgress<ModUpdateProgress>? progress = null)
    {
        // 即使调用方随后修改原集合，也不能改变待执行项目和备用下载源。
        var snapshot = jobs.Select(job => job with { Request = job.Request with { Urls = job.Request.Urls.ToArray() } }).ToArray();
        var failures = new List<ModUpdateFailure>();
        var succeeded = 0;
        var phase = 0;
        var leases = new List<IDisposable>();
        try
        {
            task.Token.ThrowIfCancellationRequested();
            leases.Add(DataOperationGate.EnterOperation());
            // 整批持有使用租约，不能在两个文件之间启动游戏、删除实例或迁移数据。
            if (snapshot.Length > 0)
                leases.Add(InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use,
                    snapshot.Select(job => job.Request.Directory).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
            foreach (var job in snapshot)
            {
                task.Token.ThrowIfCancellationRequested();
                var index = succeeded + failures.Count;
                var currentPhase = Interlocked.Increment(ref phase);
                var bytes = new Progress<DownloadProgress>(value =>
                {
                    if (Volatile.Read(ref phase) != currentPhase || task.State != DownloadTaskState.Running) return;
                    var sub = value.Total > 0 ? Math.Clamp(value.Received * 100.0 / value.Total, 0, 100) : 0;
                    var overall = (index + sub / 100) * 100 / snapshot.Length;
                    var message = $"正在更新 {job.DisplayName}（{index + 1}/{snapshot.Length} · {sub:0}%）";
                    DownloadCenter.Report(task, message, overall, value.Received);
                    progress?.Report(new(overall, message));
                });
                try
                {
                    await _apply(job.Request, bytes, task.Token);
                    succeeded++;
                    // 文件已提交后必须清理原实例缓存，不能读取此时页面选择的实例。
                    try { _removeCached(job.Instance, job.Request.OldFile); }
                    catch (Exception ex) { AppLog.Error(ex, "remove committed mod update cache"); }
                }
                catch (OperationCanceledException) when (task.Token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    AppLog.Error(ex, "update mod " + job.Request.OldFile);
                    failures.Add(new(job.Request.OldFile, ex.Message));
                }
                finally { Interlocked.Increment(ref phase); }
                var percent = (succeeded + failures.Count) * 100.0 / snapshot.Length;
                var status = $"已处理 {succeeded + failures.Count}/{snapshot.Length}，成功 {succeeded}，失败 {failures.Count}";
                DownloadCenter.Report(task, status, percent);
                progress?.Report(new(percent, status));
            }
            task.Token.ThrowIfCancellationRequested();
            var result = new ModUpdateResult(snapshot.Length, succeeded, failures.ToArray(), false);
            if (failures.Count == 0) DownloadCenter.Complete(task, $"已更新全部 {succeeded} 个 Mod");
            else DownloadCenter.Fail(task, result.Message);
            return result;
        }
        catch (OperationCanceledException) when (task.Token.IsCancellationRequested)
        {
            var result = new ModUpdateResult(snapshot.Length, succeeded, failures.ToArray(), true);
            DownloadCenter.Cancelled(task, "已取消，" + result.Message);
            return result;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "mod update workflow");
            DownloadCenter.Fail(task, "更新失败：" + ex.Message);
            return new(snapshot.Length, succeeded, failures.ToArray(), false, ex.Message);
        }
        finally
        {
            Interlocked.Increment(ref phase);
            for (var i = leases.Count - 1; i >= 0; i--) leases[i].Dispose();
        }
    }

    internal static ModUpdateJob Capture(string instance, string path, string displayName, bool enabled,
        ModrinthVersion version, IEnumerable<string> alternateUrls)
    {
        var file = version.Files.FirstOrDefault(file => file.Primary) ?? version.Files.FirstOrDefault();
        if (file is null || string.IsNullOrWhiteSpace(file.Url)) throw new InvalidOperationException("这个版本没有可下载的文件。");
        var urls = new[] { file.Url }.Concat(alternateUrls).Concat(DownloadSources.ModFile(file.Url).Select(endpoint => endpoint.Url))
            .Where(url => !string.IsNullOrWhiteSpace(url)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(instance, displayName, new(Path.GetDirectoryName(Path.GetFullPath(path))!, SafePaths.FileName(Path.GetFileName(path)),
            SafePaths.FileName(PrefixedFileName(displayName, SafePaths.FileName(file.Filename))), enabled,
            urls, file.Hashes?.Sha1, file.Size > 0 ? file.Size : null));
    }

    private static string PrefixedFileName(string displayName, string fileName)
    {
        var display = displayName.Trim();
        if (display.Length < 2 || display.StartsWith('[') || fileName.StartsWith(display, StringComparison.OrdinalIgnoreCase)
            || string.Equals(display, Path.GetFileNameWithoutExtension(fileName), StringComparison.OrdinalIgnoreCase)) return fileName;
        return $"[{display}] {fileName}";
    }
}
