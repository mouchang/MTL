using MutsumiLauncher.Services;

namespace MutsumiLauncher.ViewModels;

/// <summary>Mod 展示模型映射与筛选；不读取文件、不启动后台任务。</summary>
internal static class ModListPresentation
{
    internal static ModFileItem Create(ModDirectoryEntry entry)
    {
        var item = new ModFileItem
        {
            FileName = entry.FileName, FullPath = entry.FullPath, DisplayName = entry.DisplayName, Enabled = entry.Enabled,
            Initial = entry.DisplayName.Length == 0 ? "M" : char.ToUpperInvariant(entry.DisplayName[0]).ToString(),
        };
        if (entry.Update is { } update)
        {
            item.SetUpdate(update.Restore());
            if (!string.IsNullOrWhiteSpace(update.Sha1) && update.AlternateUrls is not null) item.ExtraDownloadUrls.AddRange(update.AlternateUrls);
        }
        return item;
    }

    internal static List<ModFileItem> Filter(IEnumerable<ModFileItem> items, string filter, string query)
        => items.Where(item => filter switch
        {
            "enabled" => item.Enabled, "disabled" => !item.Enabled, "updates" => item.CanUpdate, _ => true,
        }).Where(item => string.IsNullOrEmpty(query) || item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
}
