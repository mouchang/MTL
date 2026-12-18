using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>Validated, immutable inputs for importing external Minecraft versions.</summary>
internal sealed record MinecraftImportPlan(
    string Root,
    string VersionsDirectory,
    string LibrariesDirectory,
    string AssetsDirectory,
    IReadOnlyList<string> Versions,
    MinecraftImportService.Options Options)
{
    internal IReadOnlyList<string> LeasePaths => Versions
        .Select(version => SafePaths.ResolveFile(VersionsDirectory, version))
        .Append(Root)
        .Append(LibrariesDirectory)
        .Append(AssetsDirectory)
        .ToArray();

    internal static MinecraftImportPlan Create(string root, IReadOnlyCollection<string> versions,
        MinecraftImportService.Options options, string versionsDirectory, string librariesDirectory,
        string assetsDirectory)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(options);

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var selectedVersions = versions.Select(SafePaths.FileName).ToArray();
        if (selectedVersions.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selectedVersions.Length)
            throw new InvalidDataException("导入版本列表包含重复名称。");

        var fullVersions = Path.TrimEndingDirectorySeparator(Path.GetFullPath(versionsDirectory));
        var fullLibraries = Path.TrimEndingDirectorySeparator(Path.GetFullPath(librariesDirectory));
        var fullAssets = Path.TrimEndingDirectorySeparator(Path.GetFullPath(assetsDirectory));

        // 整个 .minecraft 还可能有未勾选版本、存档、截图等；不能仅凭版本导入成功删除它。
        if (options.DeleteWholeSource)
            throw new InvalidOperationException("为保护未导入的存档和其它文件，不再自动删除整个源 .minecraft；请验证后自行清理。");
        if (options.DeleteSourceVersions && !options.CopySharedFiles)
            throw new InvalidOperationException("删除源版本前必须同时复制并校验共享依赖。");
        var targets = new[] { fullVersions, fullLibraries, fullAssets };
        if (targets.Any(target => PathMigrator.Overlaps(fullRoot, target)))
            throw new InvalidDataException("源 .minecraft 不能与目标目录相同或互相包含。");
        for (var i = 0; i < targets.Length; i++)
        for (var j = i + 1; j < targets.Length; j++)
            if (PathMigrator.Overlaps(targets[i], targets[j]))
                throw new InvalidDataException("versions、libraries 和 assets 目标目录不能相同或互相包含。");

        return new MinecraftImportPlan(fullRoot, fullVersions, fullLibraries, fullAssets,
            Array.AsReadOnly(selectedVersions), options);
    }
}
