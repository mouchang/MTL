namespace MutsumiLauncher.Services;

internal sealed record ResourceVersionEntry(ModrinthVersion Version, ModrinthFile File, IReadOnlyList<string> Loaders);

/// <summary>详情页的一代版本目录。隔离接口缓存的可变模型，预先解析主文件和加载器，筛选不再重复转换整份列表。</summary>
internal sealed class ResourceVersionCatalog
{
    internal static ResourceVersionCatalog Empty { get; } = new([], "mod");
    internal string ProjectType { get; }
    internal IReadOnlyList<string> GameVersions { get; }
    internal IReadOnlyList<string> Loaders { get; }
    private readonly IReadOnlyList<ResourceVersionEntry> _entries;
    private readonly HashSet<string> _supportedVersions;

    internal ResourceVersionCatalog(IEnumerable<ModrinthVersion> versions, string projectType)
    {
        ProjectType = projectType;
        var snapshot = versions.Select(Copy).ToArray();
        var declared = snapshot.SelectMany(version => Normalize(version.Loaders)).Distinct().ToArray();
        // 保留既有兜底口径：无加载器声明的版本沿用首次出现的加载器，不受按钮排序影响。
        var inferred = declared.FirstOrDefault();
        string[] order = ["fabric", "forge", "neoforge"];
        Loaders = Array.AsReadOnly(declared.OrderBy(loader =>
        {
            var index = Array.IndexOf(order, loader);
            return index >= 0 ? index : int.MaxValue;
        }).ToArray());
        _supportedVersions = snapshot.SelectMany(version => version.GameVersions).ToHashSet(StringComparer.Ordinal);
        GameVersions = GameVersionTags.Arrange(snapshot.SelectMany(version => version.GameVersions), projectType);
        _entries = snapshot.OrderByDescending(version => version.DatePublished)
            .Where(version => version.Files.Count > 0)
            .Select(version =>
            {
                var loaders = Normalize(version.Loaders).ToArray();
                return new ResourceVersionEntry(version, version.Files.FirstOrDefault(file => file.Primary) ?? version.Files[0],
                    Array.AsReadOnly(loaders.Length > 0 ? loaders : inferred is null ? [] : [inferred]));
            }).ToArray();
    }

    internal IReadOnlyList<ResourceVersionEntry> Filter(string? gameVersion, string? loader)
        => _entries.Where(entry => gameVersion is null || entry.Version.GameVersions.Contains(gameVersion))
            .Where(entry => string.IsNullOrEmpty(loader) || entry.Loaders.Contains(loader, StringComparer.OrdinalIgnoreCase)).ToArray();

    internal bool Supports(string gameVersion) => _supportedVersions.Contains(gameVersion);

    private static IEnumerable<string> Normalize(IEnumerable<string> loaders)
        => loaders.Select(loader => loader.Trim().ToLowerInvariant()).Where(loader => loader.Length > 0 && loader != "quilt").Distinct();

    private static ModrinthVersion Copy(ModrinthVersion version) => new()
    {
        Id = version.Id, Name = version.Name, VersionNumber = version.VersionNumber, ProjectId = version.ProjectId,
        GameVersions = [.. version.GameVersions], Loaders = [.. version.Loaders], VersionType = version.VersionType,
        DatePublished = version.DatePublished, Downloads = version.Downloads,
        Files = version.Files.Select(file => new ModrinthFile
        {
            Url = file.Url, Filename = file.Filename, Primary = file.Primary, Size = file.Size,
            Hashes = file.Hashes is null ? null : new() { Sha1 = file.Hashes.Sha1, Sha512 = file.Hashes.Sha512 },
        }).ToList(),
        Dependencies = version.Dependencies.Select(dependency => new ModrinthDependency
        {
            ProjectId = dependency.ProjectId, VersionId = dependency.VersionId,
            FileName = dependency.FileName, DependencyType = dependency.DependencyType,
        }).ToList(),
    };
}
