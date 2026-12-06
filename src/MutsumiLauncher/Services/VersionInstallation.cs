using System.Collections.Concurrent;
using System.IO;
using System.Text.Json.Nodes;

namespace MutsumiLauncher.Services;

internal sealed record VersionInstallRequest(string GameVersion, string ManifestUrl, string InstanceName,
    string? Loader, string? LoaderVersion, OptiFineBuild? OptiFine, ResourceInstallRequest? FabricApi)
{
    internal static VersionInstallRequest Capture(string gameVersion, string? url, string instanceName,
        string? loader, string? loaderVersion, OptiFineBuild? optiFine, ModrinthVersion? api)
    {
        SafePaths.FileName(instanceName);
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("缺少这个版本的下载地址，请刷新版本清单后重试。");
        if (string.IsNullOrEmpty(loaderVersion)) { loader = null; loaderVersion = null; }
        else if (loader is not ("fabric" or "forge" or "neoforge" or "optifine")) throw new InvalidOperationException("未知加载器。");
        if (loader == "optifine" && optiFine is null) throw new InvalidOperationException("OptiFine 版本信息丢失，请重新选择。");
        var file = loader == "fabric" ? api?.Files.FirstOrDefault(file => file.Primary) ?? api?.Files.FirstOrDefault() : null;
        return new(gameVersion, url, instanceName, loader, loaderVersion, optiFine,
            file is null ? null : ResourceInstallRequest.Capture("Fabric API", file, "", file.Filename, false));
    }

    internal string Title => LoaderVersion is null ? $"安装 {GameVersion}" : $"安装 {GameVersion} + {VersionLoaderCatalog.DisplayName(Loader!)} {LoaderVersion}";
}

internal sealed record VersionInstallResult(bool Succeeded, string? Error = null, bool Cancelled = false);

/// <summary>版本安装任务与重试编排。不持有页面；一批任务固定目标并持有数据及实例使用租约。</summary>
internal sealed class VersionInstallation
{
    internal static event Action<string>? InstanceInstalled;
    private static readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<VersionInstallRequest, IProgress<InstallProgress>, CancellationToken, Task> _install;
    private readonly Func<string, string> _directory;
    private readonly Action<string> _select;

    internal VersionInstallation(Func<VersionInstallRequest, IProgress<InstallProgress>, CancellationToken, Task>? install = null,
        Func<string, string>? directory = null, Action<string>? select = null)
    {
        _install = install ?? ((request, progress, token) => new VersionInstallBackend(GamePaths.VersionsDir, InstanceSettings.Dir, GamePaths.Root).InstallAsync(request, progress, token));
        _directory = directory ?? InstanceService.DirFor;
        _select = select ?? (id => { AppConfig.Current.SelectedVersion = id; AppConfig.Current.Save(); });
    }

    internal async Task<VersionInstallResult> RunAsync(DownloadTask task, VersionInstallRequest request)
    {
        task.RetryAction = async () => await RunAsync(DownloadCenter.Begin(request.Title), request);
        string? key = null;
        var owns = false;
        try
        {
            task.Token.ThrowIfCancellationRequested();
            SafePaths.FileName(request.InstanceName);
            using var operation = DataOperationGate.EnterOperation();
            var directory = _directory(request.InstanceName);
            using var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, directory);
            key = InstanceOperationGate.CanonicalPath(directory);
            if (!Active.TryAdd(key, 0)) throw new InvalidOperationException("同一实例已有安装任务，请等待完成后重试。");
            owns = true;
            var progress = new Progress<InstallProgress>(value => DownloadCenter.Report(task, value.Message, value.Percent, value.Bytes));
            await Task.Run(() => _install(request, progress, task.Token), task.Token);
            // 安装器已提交就视为成功；取消不能把已提交实例伪报为未安装。
            DownloadCenter.Complete(task, $"已安装 {request.InstanceName}");
            try { _select(request.InstanceName); }
            catch (Exception ex) { AppLog.Error(ex, "select installed version"); }
            try { InstanceInstalled?.Invoke(request.InstanceName); }
            catch (Exception ex) { AppLog.Error(ex, "notify installed version"); }
            return new(true);
        }
        catch (OperationCanceledException)
        {
            DownloadCenter.Cancelled(task); return new(false, Cancelled: true);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "install version");
            var reason = ex.Message;
            if (!string.IsNullOrWhiteSpace(ex.InnerException?.Message) && !reason.Contains(ex.InnerException.Message, StringComparison.Ordinal))
                reason += "（" + ex.InnerException.Message + "）";
            DownloadCenter.Fail(task, "失败：" + reason); return new(false, Error: reason);
        }
        finally { if (owns) Active.TryRemove(key!, out _); }
    }
}

/// <summary>暂存原版/加载器、合并、附件下载和最终提交。接口可替换以离线验证真实文件事务。</summary>
internal sealed class VersionInstallBackend(string versionsRoot, string settingsRoot, string gameRoot)
{
    internal string VersionsRoot { get; } = versionsRoot;
    internal string SettingsRoot { get; } = settingsRoot;
    internal string GameRoot { get; } = gameRoot;
    internal Func<string, bool> IsIsolated { get; init; } = id => InstanceSettings.Load(id).EffectiveIsolation;
    internal Func<string, string, string, bool, IProgress<InstallProgress>, CancellationToken, Task> InstallVanilla { get; init; }
        = (game, url, id, options, progress, token) => new VersionInstaller().InstallAsync(game, url, progress,
            instanceName: id, cancellationToken: token, initializeGameOptions: options);
    internal Func<VersionInstallRequest, string, string, IProgress<InstallProgress>, CancellationToken, Task<string>> InstallLoader { get; init; } = InstallLoaderAsync;
    internal Func<ResourceInstallRequest, string, CancellationToken, Task> DownloadApi { get; init; }
        = (file, directory, token) => new ModrinthClient().DownloadAsync(file.Url, file.SourceFileName, directory,
            file.Sha1, file.Size > 0 ? file.Size : null, token);
    internal Action<string> InitializeOptions { get; init; } = directory => GameOptions.EnsureLanguage(directory);

    internal async Task InstallAsync(VersionInstallRequest request, IProgress<InstallProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.LoaderVersion is null)
        {
            await InstallVanilla(request.GameVersion, request.ManifestUrl, request.InstanceName, true, progress, token);
            return;
        }
        using var final = new InstallationTransaction(VersionsRoot, request.InstanceName);
        using var workspace = new PackImportTransaction(VersionsRoot, SettingsRoot);
        var baseId = workspace.ReserveTemporaryVersion();
        await InstallVanilla(request.GameVersion, request.ManifestUrl, baseId, false, progress, token);
        var loaderId = await InstallLoader(request, baseId, workspace.ReserveTemporaryVersion(), progress, token);
        InstanceMerger.MergeCore(VersionsRoot, baseId, loaderId, workspace.Id, progress, request.Loader == "optifine", token);
        InstallationTransaction.CopyTree(workspace.DirectoryPath, final.DirectoryPath, token);
        InstallationTransaction.RenameProfile(final.DirectoryPath, workspace.Id, request.InstanceName);
        var profilePath = Path.Combine(final.DirectoryPath, request.InstanceName + ".json");
        var profile = JsonNode.Parse(File.ReadAllText(profilePath))!.AsObject();
        profile["mtlBaseVersion"] = request.GameVersion;
        AtomicFile.WriteText(profilePath, profile.ToJsonString());
        var isolated = IsIsolated(request.InstanceName);
        string? sharedMods = null;
        if (request.Loader == "fabric" && request.FabricApi is { } api)
        {
            progress.Report(new(96, "下载 Fabric API…"));
            var mods = Path.Combine(isolated ? final.DirectoryPath : Path.Combine(final.DirectoryPath, ".mtl-shared"), "mods");
            if (!isolated) sharedMods = mods;
            Directory.CreateDirectory(mods);
            await DownloadApi(api, mods, token);
        }
        token.ThrowIfCancellationRequested();
        if (sharedMods is not null)
        {
            InstallationTransaction.CopyTree(sharedMods, Path.Combine(GameRoot, "mods"), token, shared: true);
            Directory.Delete(Path.GetDirectoryName(sharedMods)!, true); // 仅本次创建的暂存附件。
        }
        InitializeOptions(isolated ? final.DirectoryPath : GameRoot);
        final.Commit(token);
    }

    private static Task<string> InstallLoaderAsync(VersionInstallRequest request, string baseId, string temporaryId,
        IProgress<InstallProgress> progress, CancellationToken token) => request.Loader switch
    {
        "fabric" => new FabricLoader().InstallAsync(request.GameVersion, request.LoaderVersion!, progress, temporaryId, token),
        "optifine" => new OptiFineLoader().InstallAsync(request.GameVersion, request.OptiFine!, progress, temporaryId, token, baseVersionId: baseId),
        _ => new ForgeLoader().InstallAsync(request.Loader == "forge" ? LoaderKind.Forge : LoaderKind.NeoForge,
            request.GameVersion, request.LoaderVersion!, progress, temporaryId, token, baseVersionId: baseId),
    };
}
