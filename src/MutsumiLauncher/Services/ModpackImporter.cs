using System.Text.Json;

namespace MutsumiLauncher.Services;

/// <summary>整合包导入入口。迁移租约与串行入口固定根目录，计划、文件执行和提交不依赖页面。</summary>
public static class ModpackImporter
{
    private static readonly SemaphoreSlim ImportGate = new(1, 1);
    public static async Task<string> ImportAsync(string filePath, IProgress<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        filePath = System.IO.Path.GetFullPath(filePath);
        using var operation = DataOperationGate.EnterOperation();
        await ImportGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var backend = new PackImportBackend(GamePaths.VersionsDir, InstanceSettings.Dir, GamePaths.ModpacksDownloadsDir);
            return await new PackImportWorkflow(backend).RunAsync(filePath, progress, cancellationToken).ConfigureAwait(false);
        }
        finally { ImportGate.Release(); }
    }
    internal static void ValidateModrinthFiles(JsonElement files) => PackImportPlan.ReadDownloads(files);
}
