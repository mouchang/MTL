using System.IO;

namespace MutsumiLauncher.Services;

public enum ResourcePlatform
{
    Modrinth,
    CurseForge,
}

public enum ResourceSort
{
    Downloads,
    Updated,
    Relevance,
}

public sealed record ResourceHit(ModrinthHit Hit, ResourcePlatform Platform, DateTimeOffset Updated);

public sealed record ResourceSearchPage(
    IReadOnlyList<ResourceHit> Hits,
    long Total,
    long ModrinthTotal,
    long CurseForgeTotal,
    int PageCount,
    bool CurseForgePending = false);

/// <summary>资源获取统一入口：页面只关心统一模型，搜索编排、目录缓存和跨源归并各自拥有独立边界。</summary>
public static class ResourceService
{
    private static readonly ModrinthClient Modrinth = new();
    private static readonly CurseForgeClient CurseForge = new();
    private static readonly ResourceCatalog Catalog = new(new ResourceCatalogBackend(Modrinth, CurseForge),
        new ResourceDiskCache(() => Path.Combine(AppPaths.CacheDir, "api")));
    private static readonly ResourceResultGrouping Grouping = new();
    private static readonly ResourceSearch Search = new(new ResourceSearchBackend(Modrinth, CurseForge), Grouping);

    public static Task<ResourceSearchPage> SearchAsync(ResourcePlatform? platform,
        string query, string projectType, string? gameVersion, string? loader, string? category,
        int page, int pageSize, ResourceSort sort = ResourceSort.Downloads,
        CancellationToken cancellationToken = default)
        => Search.SearchAsync(new(platform, query, projectType, gameVersion, loader, category, sort), page, pageSize, cancellationToken);

    public static IReadOnlyList<IReadOnlyList<ResourceHit>> GroupResults(IEnumerable<ResourceHit> hits) => Grouping.Group(hits);

    public static Task<IReadOnlyList<string>> GetCategoriesAsync(string projectType,
        CancellationToken cancellationToken = default)
        => Catalog.GetCategoriesAsync(projectType, cancellationToken);

    public static Task<IReadOnlyDictionary<string, ModrinthProject>> GetProjectsAsync(
        ResourcePlatform platform, IReadOnlyCollection<string> projectIds,
        string projectType = "mod", CancellationToken cancellationToken = default)
        => Catalog.GetProjectsAsync(platform, projectIds, projectType, cancellationToken);

    public static ModrinthProject? PeekProject(ResourcePlatform platform, string projectId)
        => PeekProject(platform, projectId, "mod");

    public static ModrinthProject? PeekProject(ResourcePlatform platform, string projectId, string projectType)
        => Catalog.PeekProject(new(platform, projectId, projectType));

    public static IReadOnlyList<ModrinthVersion>? PeekVersions(ResourcePlatform platform, string projectId)
        => Catalog.PeekVersions(platform, projectId);

    public static Task<ModrinthProject?> GetProjectAsync(ResourcePlatform platform, string projectId,
        string projectType = "mod", CancellationToken cancellationToken = default)
        => Catalog.GetProjectAsync(new(platform, projectId, projectType), cancellationToken);

    public static Task<IReadOnlyList<ModrinthVersion>> GetVersionsAsync(ResourcePlatform platform,
        string projectId, CancellationToken cancellationToken = default)
        => Catalog.GetVersionsAsync(platform, projectId, cancellationToken);

    public static async Task<string> DownloadAsync(ModrinthFile file, string targetDirectory,
        IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        => await DownloadAsync(file, targetDirectory, null, progress, cancellationToken);

    /// <summary>可指定落地文件名（用于加中文前缀）。</summary>
    public static async Task<string> DownloadAsync(ModrinthFile file, string targetDirectory,
        string? fileName, IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var operation = ModUpdateService.EnterMutation(targetDirectory);
        Directory.CreateDirectory(targetDirectory);
        var target = ManifestPaths.DownloadFile(targetDirectory, string.IsNullOrWhiteSpace(fileName) ? file.Filename : fileName);
        var endpoints = DownloadSources.ModFile(file.Url);
        await DownloadEngine.DownloadAsync(endpoints, target, file.Hashes?.Sha1,
            file.Size > 0 ? file.Size : null, progress, cancellationToken);
        return target;
    }

    public static string WebUrl(ResourcePlatform platform, ModrinthProject project)
    {
        if (!string.IsNullOrWhiteSpace(project.SourceUrl)) return project.SourceUrl;
        return platform == ResourcePlatform.CurseForge
            ? $"https://www.curseforge.com/minecraft/mc-mods/{project.Slug}"
            : $"https://modrinth.com/project/{project.Slug}";
    }
}
