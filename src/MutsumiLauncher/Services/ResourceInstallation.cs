namespace MutsumiLauncher.Services;

/// <summary>保存对话框确认后的安装快照；重试不再捕获详情页和可变列表行。</summary>
internal sealed record ResourceInstallRequest(string Title, string Directory, string FileName, bool IsPack,
    string Url, string SourceFileName, long Size, string? Sha1, string? Sha512)
{
    internal static ResourceInstallRequest Capture(string title, ModrinthFile file, string directory, string fileName, bool isPack)
        => new(title, directory, SafePaths.FileName(fileName), isPack, file.Url, file.Filename, file.Size,
            file.Hashes?.Sha1, file.Hashes?.Sha512);
    internal ModrinthFile ToFile() => new()
    {
        Url = Url, Filename = SourceFileName, Size = Size, Primary = true,
        Hashes = new() { Sha1 = Sha1, Sha512 = Sha512 },
    };
}

internal sealed record ResourceInstallResult(bool Succeeded, string? Instance = null, string? Error = null, bool Cancelled = false);
internal sealed record ResourcePackImportRequest(string FilePath);

/// <summary>下载、整合包导入、下载中心状态和重试的编排。不依赖窗口或列表控件。</summary>
internal sealed class ResourceInstallation
{
    internal static event Action<string>? InstanceInstalled;
    private readonly Func<ModrinthFile, string, string, IProgress<DownloadProgress>, CancellationToken, Task<string>> _download;
    private readonly Func<string, IProgress<InstallProgress>, CancellationToken, Task<string>> _import;
    internal ResourceInstallation(
        Func<ModrinthFile, string, string, IProgress<DownloadProgress>, CancellationToken, Task<string>>? download = null,
        Func<string, IProgress<InstallProgress>, CancellationToken, Task<string>>? import = null)
    {
        _download = download ?? ((file, directory, name, progress, token) => ResourceService.DownloadAsync(file, directory, name, progress, token));
        _import = import ?? ((path, progress, token) => Task.Run(() => ModpackImporter.ImportAsync(path, progress, token), token));
    }

    internal async Task<ResourceInstallResult> ImportAsync(DownloadTask task, ResourcePackImportRequest request)
    {
        task.RetryAction = async () => await ImportAsync(DownloadCenter.Begin("导入整合包：" + System.IO.Path.GetFileName(request.FilePath)), request);
        try
        {
            using var operation = DataOperationGate.EnterOperation();
            task.Token.ThrowIfCancellationRequested();
            var instance = await _import(request.FilePath,
                new Progress<InstallProgress>(p => DownloadCenter.Report(task, p.Message, p.Percent)), task.Token);
            return CompletePack(task, instance);
        }
        catch (OperationCanceledException)
        {
            DownloadCenter.Cancelled(task, "已取消导入");
            return new(false, Cancelled: true);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "resource pack import");
            DownloadCenter.Fail(task, "失败：" + ex.Message);
            return new(false, Error: ex.Message);
        }
    }

    private static ResourceInstallResult CompletePack(DownloadTask task, string instance)
    {
        DownloadCenter.Complete(task, $"已安装整合包 {instance}");
        var handlers = InstanceInstalled;
        if (handlers is not null)
            foreach (Action<string> handler in handlers.GetInvocationList())
                try { handler(instance); }
                catch (Exception ex) { AppLog.Error(ex, "notify installed pack"); }
        return new(true, instance);
    }

    internal async Task<ResourceInstallResult> RunAsync(DownloadTask task, ResourceInstallRequest request)
    {
        task.RetryAction = async () => await RunAsync(DownloadCenter.Begin("安装 " + request.Title), request);
        try
        {
            using var operation = DataOperationGate.EnterOperation();
            task.Token.ThrowIfCancellationRequested();
            var progress = new Progress<DownloadProgress>(p =>
            {
                var total = request.Size > 0 ? request.Size : p.Total;
                var percent = total > 0 ? Math.Clamp(p.Received * 100.0 / total, 0, 100) : 0;
                DownloadCenter.Report(task, $"正在下载… {percent:0}%", percent, p.Received);
            });
            var path = await _download(request.ToFile(), request.Directory, request.FileName, progress, task.Token);
            task.Token.ThrowIfCancellationRequested();
            if (!request.IsPack)
            {
                DownloadCenter.Complete(task, "已安装");
                return new(true);
            }
            DownloadCenter.Report(task, "正在安装整合包…", 0);
            var instance = await _import(path, new Progress<InstallProgress>(p => DownloadCenter.Report(task, p.Message, p.Percent)), task.Token);
            return CompletePack(task, instance);
        }
        catch (OperationCanceledException)
        {
            DownloadCenter.Cancelled(task, "已取消安装");
            return new(false, Cancelled: true);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "resource installation");
            DownloadCenter.Fail(task, "失败：" + ex.Message);
            return new(false, Error: ex.Message);
        }
    }
}
