using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MutsumiLauncher.Services;

/// <summary>把实例导出成 .mrpack（Modrinth 整合包）或普通 zip。</summary>
public static class ModpackExporter
{
    public sealed record ExportOptions(
        string Instance,
        string Name,
        string Version,
        bool IncludeMods,
        bool IncludeConfig,
        bool IncludeOptions,
        bool IncludeResourcePacks,
        bool IncludeShaderPacks,
        bool IncludeSaves);

    /// <summary>导出进度：百分比 + 当前步骤文案。</summary>
    public sealed record ExportProgress(int Percent, string Message);

    /// <summary>导出，返回生成的文件路径。</summary>
    public static async Task<string> ExportAsync(ExportOptions options, string targetPath,
        IProgress<ExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        using var operation = DataOperationGate.EnterOperation();
        var instanceDir = InstanceService.DirFor(options.Instance);
        using var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, instanceDir);
        if (!Directory.Exists(instanceDir))
            throw new InvalidOperationException($"实例「{options.Instance}」不存在。");

        var info = InstanceService.GetInfo(options.Instance);
        var gameDir = InstanceService.GameDirFor(options.Instance);

        var tempDir = Path.Combine(GamePaths.Root, "cache",
            "export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var overrides = Path.Combine(tempDir, "overrides");
            Directory.CreateDirectory(overrides);

            progress?.Report(new(0, "正在收集要导出的文件…"));

            var copies = new List<(string Source, string Target)>();
            void AddDirectory(string source, string target)
            {
                if (!Directory.Exists(source)) return;
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    copies.Add((file, Path.Combine(target, Path.GetRelativePath(source, file))));
            }

            if (options.IncludeMods)
                AddDirectory(Path.Combine(gameDir, "mods"), Path.Combine(overrides, "mods"));

            if (options.IncludeConfig)
                AddDirectory(Path.Combine(gameDir, "config"), Path.Combine(overrides, "config"));

            if (options.IncludeOptions)
            {
                var optionsFile = Path.Combine(gameDir, "options.txt");
                if (File.Exists(optionsFile))
                    copies.Add((optionsFile, Path.Combine(overrides, "options.txt")));
            }

            if (options.IncludeResourcePacks)
                AddDirectory(Path.Combine(gameDir, "resourcepacks"), Path.Combine(overrides, "resourcepacks"));

            if (options.IncludeShaderPacks)
                AddDirectory(Path.Combine(gameDir, "shaderpacks"), Path.Combine(overrides, "shaderpacks"));

            if (options.IncludeSaves)
                AddDirectory(Path.Combine(gameDir, "saves"), Path.Combine(overrides, "saves"));

            for (var i = 0; i < copies.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (source, target) = copies[i];
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, overwrite: true);

                if (i == 0 || i == copies.Count - 1 || i % 8 == 0)
                    progress?.Report(new(70 * (i + 1) / copies.Count, $"正在复制文件（{i + 1}/{copies.Count}）…"));
            }

            var isMrpack = targetPath.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase);

            if (isMrpack)
            {
                progress?.Report(new(72, "正在生成整合包清单…"));
                await File.WriteAllTextAsync(Path.Combine(tempDir, "modrinth.index.json"),
                    BuildIndex(options, info), cancellationToken);
            }

            progress?.Report(new(75, "正在打包…"));
            if (File.Exists(targetPath)) File.Delete(targetPath);
            CreateArchive(tempDir, targetPath, percent =>
                progress?.Report(new(75 + percent * 24 / 100, $"正在打包（{percent}%）…")));

            progress?.Report(new(100, "导出完成"));
            AppLog.Info($"export {(isMrpack ? "mrpack" : "zip")}: {targetPath}");
            return targetPath;
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, true);
            }
            catch
            {
                // 清理失败忽略
            }
        }
    }

    private static string BuildIndex(ExportOptions options, InstanceInfo info)
    {
        // 在合并版实例里 inheritsFrom 已被去掉，真正的游戏版本放在 mtlBaseVersion（InstanceInfo.GameVersion）。
        var gameVersion = info.GameVersion;
        var dependencies = new JsonObject
        {
            ["minecraft"] = gameVersion,
        };

        var loaderVersion = DetectLoaderVersion(options.Instance, info);
        if (info.Loader is "Fabric" or "Forge" or "NeoForge" && string.IsNullOrWhiteSpace(loaderVersion))
            throw new InvalidOperationException($"无法确定 {info.Loader} 加载器版本，无法导出可安装的整合包。");

        switch (info.Loader)
        {
            case "Fabric":
                if (!string.IsNullOrWhiteSpace(loaderVersion)) dependencies["fabric-loader"] = loaderVersion;
                break;

            case "Forge":
                if (!string.IsNullOrWhiteSpace(loaderVersion)) dependencies["forge"] = loaderVersion;
                break;

            case "NeoForge":
                if (!string.IsNullOrWhiteSpace(loaderVersion)) dependencies["neoforge"] = loaderVersion;
                break;
        }

        var index = new JsonObject
        {
            ["formatVersion"] = 1,
            ["game"] = "minecraft",
            ["versionId"] = options.Version,
            ["name"] = options.Name,
            ["summary"] = "由 Mutsumi Launcher 导出",
            ["files"] = new JsonArray(),
            ["dependencies"] = dependencies,
        };

        return index.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// 取实例实际使用的加载器版本。先看实例 JSON 里的 libraries（重命名成任意名字的实例也能认出来），
    /// 找不到再按传统实例名的格式兜底。
    /// </summary>
    private static string? DetectLoaderVersion(string instance, InstanceInfo info)
    {
        try
        {
            var profilePath = Path.Combine(InstanceService.DirFor(instance), instance + ".json");
            using var document = JsonDocument.Parse(File.ReadAllText(profilePath));

            if (document.RootElement.TryGetProperty("libraries", out var libraries)
                && libraries.ValueKind == JsonValueKind.Array)
            {
                foreach (var library in libraries.EnumerateArray())
                {
                    if (!library.TryGetProperty("name", out var nameElement)
                        || nameElement.GetString() is not { Length: > 0 } name)
                        continue;

                    var parts = name.Split(':');
                    if (parts.Length < 3) continue;

                    var version = parts[2];
                    var match = info.Loader switch
                    {
                        "Fabric" => parts[0] == "net.fabricmc" && parts[1] == "fabric-loader",
                        "Forge" => parts[0] == "net.minecraftforge" && parts[1] == "forge",
                        "NeoForge" => parts[0] == "net.neoforged" && parts[1] is "neoforge" or "forge",
                        _ => false,
                    };
                    if (!match) continue;

                    // Forge / 旧 NeoForge 的库版本号带 "游戏版本-" 前缀（如 1.20.1-47.2.0），去掉才是整合包要的版本。
                    var prefix = info.GameVersion + "-";
                    return version.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        ? version[prefix.Length..]
                        : version;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "detect instance loader version");
        }

        return info.Loader switch
        {
            "Fabric" when TryParseFabric(instance, out var fabric) => fabric,
            "Forge" when TryParseForge(instance, out var forge) => forge,
            "NeoForge" when TryParseNeoForge(instance, out var neoForge) => neoForge,
            _ => null,
        };
    }

    private static bool TryParseFabric(string instance, out string version)
    {
        version = string.Empty;
        if (!instance.StartsWith("fabric-loader-", StringComparison.OrdinalIgnoreCase)) return false;

        var rest = instance["fabric-loader-".Length..];
        var dash = rest.IndexOf('-');
        if (dash <= 0) return false;

        version = rest[..dash];
        return true;
    }

    private static bool TryParseForge(string instance, out string version)
    {
        version = string.Empty;
        if (!instance.StartsWith("forge-", StringComparison.OrdinalIgnoreCase)) return false;

        var rest = instance["forge-".Length..];
        var dash = rest.IndexOf('-');
        if (dash <= 0) return false;

        version = rest[(dash + 1)..];
        return true;
    }

    private static bool TryParseNeoForge(string instance, out string version)
    {
        version = string.Empty;
        if (!instance.StartsWith("neoforge-", StringComparison.OrdinalIgnoreCase)) return false;

        version = instance["neoforge-".Length..];
        return true;
    }

    private static void CreateArchive(string sourceDirectory, string targetPath, Action<int>? report)
    {
        var files = Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories);
        using var stream = File.Create(targetPath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);

        for (var i = 0; i < files.Length; i++)
        {
            var relative = Path.GetRelativePath(sourceDirectory, files[i]).Replace('\\', '/');
            var entry = archive.CreateEntry(relative, CompressionLevel.Optimal);
            using (var source = File.OpenRead(files[i]))
            using (var destination = entry.Open())
                source.CopyTo(destination);

            report?.Invoke((i + 1) * 100 / Math.Max(1, files.Length));
        }
    }
}