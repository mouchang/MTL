namespace MutsumiLauncher.Services;

internal sealed record ResourceDetailRequest(ResourcePlatform Platform, string ProjectId, string ProjectType);
internal sealed record ResourceDetailResult(ModrinthProject? Project, IReadOnlyList<ModrinthVersion> Versions);

/// <summary>详情数据的并行读取；图标独立加载，不阻塞版本列表。可注入离线接口验证取消和请求身份。</summary>
internal sealed class ResourceDetails
{
    private readonly Func<ResourceDetailRequest, CancellationToken, Task<ModrinthProject?>> _project;
    private readonly Func<ResourceDetailRequest, CancellationToken, Task<IReadOnlyList<ModrinthVersion>>> _versions;
    internal ResourceDetails(
        Func<ResourceDetailRequest, CancellationToken, Task<ModrinthProject?>>? project = null,
        Func<ResourceDetailRequest, CancellationToken, Task<IReadOnlyList<ModrinthVersion>>>? versions = null)
    {
        _project = project ?? ((request, token) => ResourceService.GetProjectAsync(request.Platform, request.ProjectId, request.ProjectType, token));
        _versions = versions ?? ((request, token) => ResourceService.GetVersionsAsync(request.Platform, request.ProjectId, token));
    }

    internal async Task<ResourceDetailResult> LoadAsync(ResourceDetailRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var project = _project(request, token);
        var versions = _versions(request, token);
        await Task.WhenAll(project, versions).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new(project.Result, versions.Result);
    }
}
