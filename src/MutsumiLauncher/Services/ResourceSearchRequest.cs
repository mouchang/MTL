namespace MutsumiLauncher.Services;

/// <summary>一次搜索的固定筛选快照，同时作为预取和补刷的身份，不能只凭页码复用旧状态。</summary>
internal sealed record ResourceSearchRequest(ResourcePlatform? Platform, string Query, string ProjectType,
    string? GameVersion, string? Loader, string? Category, ResourceSort Sort)
{
    internal Task<ResourceSearchPage> LoadAsync(int page, int pageSize, CancellationToken token)
        => ResourceService.SearchAsync(Platform, Query, ProjectType, GameVersion, Loader, Category, page, pageSize, Sort, token);
}
