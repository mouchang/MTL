namespace MutsumiLauncher.Services;

internal readonly record struct ResourceProjectKey(ResourcePlatform Platform, string Id, string ProjectType = "mod")
{
    internal string CacheKey => System.Text.Json.JsonSerializer.Serialize(new { Platform, Id, ProjectType });
}

internal interface IResourceCatalogBackend
{
    Task<ModrinthProject?> ProjectAsync(ResourceProjectKey key, CancellationToken token);
    Task<IReadOnlyList<ModrinthProject>> ProjectsAsync(ResourcePlatform platform, IReadOnlyList<string> ids, string projectType, CancellationToken token);
    Task<IReadOnlyList<ModrinthVersion>> VersionsAsync(ResourcePlatform platform, string id, CancellationToken token);
    Task<IReadOnlyList<string>> CategoriesAsync(string projectType, CancellationToken token);
}

internal sealed class ResourceCatalogBackend(ModrinthClient modrinth, CurseForgeClient curseForge) : IResourceCatalogBackend
{
    public async Task<ModrinthProject?> ProjectAsync(ResourceProjectKey key, CancellationToken token)
    {
        if (key.Platform == ResourcePlatform.Modrinth) return await modrinth.GetProjectAsync(key.Id, token).ConfigureAwait(false);
        if (!int.TryParse(key.Id, out var id) || id <= 0) return null;
        var detail = await curseForge.GetModAsync(id, token).ConfigureAwait(false);
        return detail is null ? null : ResourceModels.Project(detail, key.ProjectType);
    }

    public async Task<IReadOnlyList<ModrinthProject>> ProjectsAsync(ResourcePlatform platform, IReadOnlyList<string> ids, string projectType, CancellationToken token)
    {
        if (platform == ResourcePlatform.Modrinth) return await modrinth.GetProjectsAsync(ids, token).ConfigureAwait(false);
        var numbers = ids.Select(id => int.TryParse(id, out var number) ? number : 0).Where(id => id > 0).ToArray();
        if (numbers.Length == 0) return [];
        return (await curseForge.GetModsAsync(numbers, token).ConfigureAwait(false)).Select(mod => ResourceModels.Project(mod, projectType)).ToArray();
    }

    public async Task<IReadOnlyList<ModrinthVersion>> VersionsAsync(ResourcePlatform platform, string id, CancellationToken token)
    {
        if (platform == ResourcePlatform.Modrinth) return await modrinth.GetVersionsAsync(id, token).ConfigureAwait(false);
        if (!int.TryParse(id, out var number) || number <= 0) return [];
        return (await curseForge.GetFilesAsync(number, null, null, token).ConfigureAwait(false)).Select(ResourceModels.Version).ToArray();
    }

    public async Task<IReadOnlyList<string>> CategoriesAsync(string projectType, CancellationToken token)
        => (await modrinth.GetCategoriesAsync(token).ConfigureAwait(false))
            .Where(item => item.ProjectType.Equals(projectType, StringComparison.OrdinalIgnoreCase)).Select(item => item.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
}

/// <summary>项目、版本、分类的只读目录。平台访问与可丢弃缓存分离；批量摘要不冒充完整详情。</summary>
internal sealed class ResourceCatalog
{
    private readonly IResourceCatalogBackend _backend;
    private readonly ResourceCache<ModrinthProject> _projects;
    private readonly ResourceCache<List<ModrinthVersion>> _versions;
    private readonly ResourceCache<List<string>> _categories;
    // 摘要独立保存：依赖面板秒开，但不会让稍后的详情请求永久命中缺少 source/body 的摘要。
    private readonly ResourceCache<ModrinthProject> _summaries;

    internal ResourceCatalog(IResourceCatalogBackend backend, IResourceCacheStore? store = null, Func<DateTimeOffset>? clock = null)
    {
        _backend = backend;
        _projects = new(128, ResourceModels.Copy, project => !string.IsNullOrWhiteSpace(project.Id), store, clock);
        _summaries = new(128, ResourceModels.Copy, project => !string.IsNullOrWhiteSpace(project.Id), store, clock);
        _versions = new(32, versions => versions.Select(ResourceModels.Copy).ToList(), versions => versions.Count > 0, store, clock);
        _categories = new(16, categories => [.. categories], _ => true, clock: clock);
    }

    private static string ProjectKey(ResourceProjectKey key) => "project:" + key.CacheKey;
    private static string SummaryKey(ResourceProjectKey key) => "summary:" + key.CacheKey;
    private static string VersionKey(ResourcePlatform platform, string id) => "versions:" + new ResourceProjectKey(platform, id).CacheKey;
    internal ModrinthProject? PeekProject(ResourceProjectKey key) => _projects.Peek(ProjectKey(key)) ?? _summaries.Peek(SummaryKey(key));
    internal IReadOnlyList<ModrinthVersion>? PeekVersions(ResourcePlatform platform, string id) => _versions.Peek(VersionKey(platform, id));

    internal async Task<ModrinthProject?> GetProjectAsync(ResourceProjectKey key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(key.Id)) return null;
        var cacheKey = ProjectKey(key);
        if (await _projects.GetAsync(cacheKey, token).ConfigureAwait(false) is { } cached) return cached;
        var project = await _backend.ProjectAsync(key, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (project is null) return null;
        var snapshot = ResourceModels.Copy(project);
        await _projects.SetAsync(cacheKey, snapshot, token).ConfigureAwait(false);
        return snapshot;
    }

    internal async Task<IReadOnlyDictionary<string, ModrinthProject>> GetProjectsAsync(ResourcePlatform platform,
        IReadOnlyCollection<string> ids, string projectType, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new Dictionary<string, ModrinthProject>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var id in ids.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var key = new ResourceProjectKey(platform, id, projectType);
            var cached = await _projects.GetAsync(ProjectKey(key), token).ConfigureAwait(false)
                ?? await _summaries.GetAsync(SummaryKey(key), token).ConfigureAwait(false);
            if (cached is not null) result[id] = cached;
            else missing.Add(id);
        }
        token.ThrowIfCancellationRequested();
        if (missing.Count == 0) return result;
        try
        {
            var projects = await _backend.ProjectsAsync(platform, missing.ToArray(), projectType, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var requested = missing.ToHashSet(StringComparer.Ordinal);
            foreach (var project in projects.Where(project => requested.Contains(project.Id)))
            {
                var snapshot = ResourceModels.Copy(project);
                await _summaries.SetAsync(SummaryKey(new(platform, project.Id, projectType)), snapshot, token).ConfigureAwait(false);
                result[project.Id] = snapshot;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { AppLog.Error(ex, "batch project fetch"); }
        token.ThrowIfCancellationRequested();
        return result;
    }

    internal async Task<IReadOnlyList<ModrinthVersion>> GetVersionsAsync(ResourcePlatform platform, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(id)) return [];
        var key = VersionKey(platform, id);
        if (await _versions.GetAsync(key, token).ConfigureAwait(false) is { } cached) return cached;
        var versions = await _backend.VersionsAsync(platform, id, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var snapshot = versions.Select(ResourceModels.Copy).ToList();
        await _versions.SetAsync(key, snapshot, token).ConfigureAwait(false);
        return snapshot;
    }

    internal async Task<IReadOnlyList<string>> GetCategoriesAsync(string projectType, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (await _categories.GetAsync(projectType, token).ConfigureAwait(false) is { } cached) return cached;
        var categories = await _backend.CategoriesAsync(projectType, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var snapshot = categories.ToList();
        await _categories.SetAsync(projectType, snapshot, token).ConfigureAwait(false);
        return snapshot;
    }
}
