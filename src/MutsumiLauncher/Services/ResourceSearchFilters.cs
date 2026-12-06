namespace MutsumiLauncher.Services;

internal sealed record ResourceCategoryOption(string Value, string Label);

/// <summary>社区搜索筛选项的规则，不依赖下拉控件；刷新时保留用户手输或预设的版本。</summary>
internal static class ResourceSearchFilters
{
    internal static IReadOnlyList<ResourceCategoryOption> Categories(IEnumerable<string> names)
        => names.Where(CategoryNames.IsVisible).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => new ResourceCategoryOption(name, CategoryNames.Chinese(name))).ToArray();

    internal static IReadOnlyList<string> Versions(IEnumerable<ModrinthGameVersion> tags, string? selected)
    {
        var snapshot = tags.ToArray();
        var releases = snapshot.Where(tag => tag.VersionType.Equals("release", StringComparison.OrdinalIgnoreCase)).ToArray();
        var versions = (releases.Length > 0 ? releases : snapshot).Select(tag => tag.Version)
            .Where(version => !string.IsNullOrWhiteSpace(version)).Distinct(StringComparer.OrdinalIgnoreCase).Take(80).ToList();
        if (!string.IsNullOrWhiteSpace(selected) && !versions.Contains(selected, StringComparer.OrdinalIgnoreCase)) versions.Add(selected);
        return versions;
    }
}
