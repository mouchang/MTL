using System.IO;
using System.Text.Json.Nodes;

namespace MutsumiLauncher.Services;

/// <summary>真实安装适配器；测试可替换网络/基础安装，但复用真实暂存、解压、提交和清理。</summary>
internal sealed class PackImportBackend
{
    internal string VersionsRoot { get; }
    internal string SettingsRoot { get; }
    internal string DownloadsRoot { get; }
    internal Func<PackImportPlan, PackImportTransaction, IProgress<InstallProgress>, CancellationToken, Task> InstallBase { get; init; }
    internal Func<int, int, CancellationToken, Task<CurseForgeFile?>> GetFile { get; init; }
        = (project, file, token) => new CurseForgeClient().GetFileAsync(project, file, token);
    internal Func<IReadOnlyList<DownloadEndpoint>, string, string?, long?, CancellationToken, Task> Download { get; init; }
        = async (sources, target, hash, size, token) => { await DownloadEngine.DownloadAsync(sources, target, hash, size, cancellationToken: token); };
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    internal Action<string> Select { get; init; } = SelectInstalled;
    internal Action<string> DeleteInstaller { get; init; }

    internal PackImportBackend(string versions, string settings, string downloads)
    {
        VersionsRoot = Path.GetFullPath(versions); SettingsRoot = Path.GetFullPath(settings); DownloadsRoot = Path.GetFullPath(downloads);
        InstallBase = InstallBaseAsync; DeleteInstaller = DeleteDownloadedInstaller;
    }

    private async Task InstallBaseAsync(PackImportPlan plan, PackImportTransaction transaction, IProgress<InstallProgress> progress, CancellationToken token)
    {
        var (manifest, _) = await new VersionManifestService().GetAsync(cancellationToken: token);
        var version = manifest.Versions.FirstOrDefault(item => item.Id == plan.Minecraft)
            ?? throw new InvalidOperationException($"版本清单里没有 Minecraft {plan.Minecraft}。");
        var vanilla = SafePaths.ResolveFile(VersionsRoot, plan.Minecraft);
        var missing = !File.Exists(Path.Combine(vanilla, plan.Minecraft + ".json")) || !File.Exists(Path.Combine(vanilla, plan.Minecraft + ".jar"));
        var baseId = transaction.ReserveTemporaryVersion();
        if (missing)
        {
            progress.Report(new(5, $"安装原版 {plan.Minecraft}…"));
            await new VersionInstaller().InstallAsync(plan.Minecraft, version.Url, Map(progress, 5, 40), instanceName: baseId,
                cancellationToken: token, initializeGameOptions: false);
        }
        else InstanceMerger.CloneVanilla(vanilla, plan.Minecraft, Path.Combine(VersionsRoot, baseId), baseId);
        if (plan.Fabric is not null || plan.Forge is not null || plan.NeoForge is not null)
        {
            var tempId = transaction.ReserveTemporaryVersion();
            progress.Report(new(42, "安装整合包加载器…"));
            var loader = plan.Fabric is not null
                ? await new FabricLoader().InstallAsync(plan.Minecraft, plan.Fabric, Map(progress, 42, 60), tempId, token)
                : await new ForgeLoader().InstallAsync(plan.Forge is not null ? LoaderKind.Forge : LoaderKind.NeoForge, plan.Minecraft,
                    plan.Forge ?? plan.NeoForge!, Map(progress, 42, 60), tempId, token, baseVersionId: baseId);
            InstanceMerger.MergeCore(VersionsRoot, baseId, loader, transaction.Id, Map(progress, 60, 62), cancellationToken: token);
        }
        else InstanceMerger.CloneVanilla(Path.Combine(VersionsRoot, baseId), baseId, transaction.DirectoryPath, transaction.Id);
        var path = Path.Combine(transaction.DirectoryPath, transaction.Id + ".json");
        var profile = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        profile["mtlBaseVersion"] = plan.Minecraft;
        AtomicFile.WriteText(path, profile.ToJsonString());
    }
    private static void SelectInstalled(string installed)
    {
        var config = AppConfig.Current; var previous = config.SelectedVersion; config.SelectedVersion = installed;
        if (config.TrySave(out var error)) return;
        config.SelectedVersion = previous;
        throw new IOException("保存已安装实例选中项失败：" + error);
    }
    private void DeleteDownloadedInstaller(string path)
    {
        var full = Path.GetFullPath(path);
        if (Path.GetExtension(full).ToLowerInvariant() is not (".mrpack" or ".zip" or ".jar" or ".mcpack")) return;
        var relative = Path.GetRelativePath(DownloadsRoot, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(relative)) return;
        var safe = SafePaths.ResolveFile(DownloadsRoot, relative);
        if (File.Exists(safe)) File.Delete(safe);
    }
    private sealed class MappedProgress(IProgress<InstallProgress> parent, double from, double to) : IProgress<InstallProgress>
    { public void Report(InstallProgress value) => parent.Report(new(from + (to - from) * Math.Clamp(value.Percent, 0, 100) / 100, value.Message)); }
    private static IProgress<InstallProgress> Map(IProgress<InstallProgress> progress, double from, double to) => new MappedProgress(progress, from, to);
}
