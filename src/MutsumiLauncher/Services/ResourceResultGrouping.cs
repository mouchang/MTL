namespace MutsumiLauncher.Services;

/// <summary>跨源卡片归并。仅合并不同平台；项目类型和平台内 ID 是身份边界，弱标题不能吞掉同源的不同项目。</summary>
internal sealed class ResourceResultGrouping(Func<ResourceHit, string?>? encyclopediaId = null)
{
    private readonly Func<ResourceHit, string?> _encyclopediaId = encyclopediaId ?? (hit =>
    {
        try { return McmodIndex.Find(hit.Hit.Slug, hit.Hit.Title)?.Id.ToString(); }
        catch { return null; }
    });

    internal IReadOnlyList<IReadOnlyList<ResourceHit>> Group(IEnumerable<ResourceHit> hits)
    {
        var groups = new List<List<ResourceHit>>();
        var byKey = new Dictionary<string, List<List<ResourceHit>>>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<(ResourcePlatform, string, string)>();
        foreach (var hit in hits)
        {
            if (!seen.Add((hit.Platform, hit.Hit.ProjectType, hit.Hit.ProjectId))) continue;
            var keys = Keys(hit);
            List<ResourceHit>? existing = null;
            foreach (var key in keys)
            {
                if (!byKey.TryGetValue(key, out var candidates)) continue;
                existing = candidates.FirstOrDefault(group => group.All(other => other.Platform != hit.Platform));
                if (existing is not null) break;
            }
            if (existing is null) { existing = []; groups.Add(existing); }
            existing.Add(hit);
            foreach (var key in keys)
            {
                if (!byKey.TryGetValue(key, out var candidates)) byKey[key] = candidates = [];
                if (!candidates.Contains(existing)) candidates.Add(existing);
            }
        }
        foreach (var group in groups) group.Sort((left, right) => left.Platform.CompareTo(right.Platform));
        return groups;
    }

    private string[] Keys(ResourceHit hit)
    {
        var keys = new List<string>();
        var scope = hit.Hit.ProjectType + ":";
        if (_encyclopediaId(hit) is { Length: > 0 } id) keys.Add(scope + "mcmod:" + id);
        var words = System.Text.RegularExpressions.Regex.Split(hit.Hit.Title.ToLowerInvariant(), @"[^\p{L}\p{Nd}]+").Where(word => word.Length > 0).ToArray();
        if (words.Length > 0) keys.Add(scope + "words:" + string.Join('-', words.OrderBy(word => word, StringComparer.Ordinal)));
        var slug = new string(hit.Hit.Slug.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        if (slug.Length > 0) keys.Add(scope + "slug:" + slug);
        return keys.ToArray();
    }
}
