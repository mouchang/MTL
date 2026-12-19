using System.IO;

namespace MutsumiLauncher.Services;

internal sealed record ModFileFailure(string FileName, string Message);
internal sealed record ModFileOperationResult(int Succeeded, IReadOnlyList<ModFileFailure> Failures);

/// <summary>本地 Mod 文件操作；目录与文件名在请求时固定，冲突不覆盖，批量失败按实际结果统计。</summary>
internal static class ModFileOperations
{
    internal static string EnabledName(string fileName, bool enabled)
    {
        SafePaths.FileName(fileName);
        if (fileName.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
            return enabled ? fileName[..^".disabled".Length] : fileName;
        if (fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) return enabled ? fileName : fileName + ".disabled";
        throw new InvalidDataException("只能启用或禁用 .jar / .jar.disabled 文件。");
    }

    internal static Task<ModFileOperationResult> SetEnabledAsync(string directory, IEnumerable<string> files, bool enabled)
        => RunAsync(directory, files, (root, name) =>
        {
            var source = SafePaths.ResolveFile(root, SafePaths.FileName(name));
            var target = SafePaths.ResolveFile(root, EnabledName(name, enabled));
            if (!File.Exists(source)) throw new FileNotFoundException("Mod 已被移动或删除。", name);
            if (!source.Equals(target, StringComparison.OrdinalIgnoreCase)) File.Move(source, target);
        });

    internal static Task<ModFileOperationResult> DeleteAsync(string directory, IEnumerable<string> files)
        => RunAsync(directory, files, (root, name) =>
        {
            var path = SafePaths.ResolveFile(root, SafePaths.FileName(name));
            if (!File.Exists(path)) throw new FileNotFoundException("Mod 已被移动或删除。", name);
            File.Delete(path);
        });

    internal static Task<ModFileOperationResult> ImportAsync(string directory, IEnumerable<string> sources)
        => RunAsync(directory, sources, (root, source) =>
        {
            var target = SafePaths.ResolveFile(root, SafePaths.FileName(Path.GetFileName(source)));
            if (File.Exists(target)) throw new IOException("目标文件已存在，未覆盖。");
            Directory.CreateDirectory(root);
            var staging = SafePaths.ResolveFile(root, ".mtl-mod-import-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.Copy(source, staging, overwrite: false);
                SafePaths.ResolveFile(root, Path.GetFileName(target));
                File.Move(staging, target);
            }
            finally
            {
                if (File.Exists(staging))
                    try { File.Delete(staging); }
                    catch (Exception ex) { AppLog.Error(ex, "cleanup mod import"); }
            }
        });

    private static Task<ModFileOperationResult> RunAsync(string directory, IEnumerable<string> files, Action<string, string> mutate)
    {
        var root = Path.GetFullPath(directory);
        var snapshot = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return Task.Run(() =>
        {
            using var lease = ModUpdateService.EnterMutation(root);
            var succeeded = 0;
            var failures = new List<ModFileFailure>();
            foreach (var file in snapshot)
            {
                try { mutate(root, file); succeeded++; }
                catch (Exception ex)
                {
                    AppLog.Error(ex, "modify mod " + Path.GetFileName(file));
                    failures.Add(new(Path.GetFileName(file), ex.Message));
                }
            }
            return new ModFileOperationResult(succeeded, failures.ToArray());
        });
    }
}
