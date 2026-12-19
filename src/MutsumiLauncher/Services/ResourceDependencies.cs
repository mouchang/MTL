using System.Collections.Concurrent;

namespace MutsumiLauncher.Services;

/// <summary>依赖筛选与版本覆盖检查，不依赖详情页或 UI 集合。临时错误不缓存为“永久未知”。</summary>
internal sealed class ResourceDependencies
{
    private readonly Func<ResourcePlatform, string, CancellationToken, Task<IReadOnlyList<ModrinthVersion>>> _versions;
    private readonly ConcurrentDictionary<(ResourcePlatform, string), HashSet<string>> _cache = new();
    internal static ResourceDependencies Shared { get; } = new();
    internal ResourceDependencies(Func<ResourcePlatform, string, CancellationToken, Task<IReadOnlyList<ModrinthVersion>>>? versions = null)
        => _versions = versions ?? ResourceService.GetVersionsAsync;

    internal static IReadOnlyList<string> RequiredIds(ModrinthVersion version)
        => version.Dependencies.Where(dependency => dependency.DependencyType == "required")
            .Select(dependency => dependency.ProjectId).OfType<string>()
            .Where(id => !string.IsNullOrWhiteSpace(id) && !IsLoader(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();

    private static bool IsLoader(string id)
        => id is "P7dR8mSH" or "qvIfYCYJ" or "306612" or "634179"
           || id.Equals("fabric-api", StringComparison.OrdinalIgnoreCase)
           || id.Equals("quilted-fabric-api", StringComparison.OrdinalIgnoreCase);

    internal async Task<bool> CoversAsync(ResourcePlatform platform, string id, HashSet<string> versions, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (versions.Count == 0) return true;
        var key = (platform, id);
        if (_cache.TryGetValue(key, out var known)) return known.Count == 0 || known.Overlaps(versions);
        try
        {
            var list = await _versions(platform, id, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var supported = list.SelectMany(version => version.GameVersions).Where(name => !string.IsNullOrWhiteSpace(name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // 空响应可能是镜像临时故障，保留标签但允许下一次重新查询。
            if (supported.Count > 0)
            {
                if (_cache.Count >= 256)
                    foreach (var old in _cache.Keys.Take(32)) _cache.TryRemove(old, out _);
                _cache[key] = supported;
            }
            return supported.Count == 0 || supported.Overlaps(versions);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { AppLog.Error(ex, "dependency versions " + id); return true; }
    }
}
