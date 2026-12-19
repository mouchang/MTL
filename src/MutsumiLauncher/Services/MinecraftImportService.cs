using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>
/// 导入外部 .minecraft 的版本：复制到我们自己的 .minecraft\versions，
/// 成功并完成校验后，可按用户选择删除选中的源版本目录。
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
        cancellationToken.ThrowIfCancellationRequested();
        var plan = MinecraftImportPlan.Create(root, versions, options, versionsDir, librariesDir, assetsDir);
        using var operation = DataOperationGate.EnterOperation();
        using var instances = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use,
            plan.LeasePaths.ToArray());
        return await MinecraftImportWorkflow.ExecuteAsync(plan, progress, cancellationToken);
    }
}
