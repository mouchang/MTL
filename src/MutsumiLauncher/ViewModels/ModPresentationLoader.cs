using System.IO;
using System.Windows.Threading;
using MutsumiLauncher.Services;

namespace MutsumiLauncher.ViewModels;

/// <summary>Mod 列表的可取消展示管线，与文件修改、更新事务分离；每批只发布一次 UI 更新。</summary>
internal static class ModPresentationLoader
{
    private sealed record Presentation(ModFileItem Item, string Name, string Version, string Loader, string Size, string? Icon);

    internal static async Task LoadAsync(IReadOnlyList<ModFileItem> items, Dispatcher dispatcher, CancellationToken token)
    {
        try
        {
            foreach (var batch in items.Chunk(24))
            {
                token.ThrowIfCancellationRequested();
                var values = await Task.Run(() => batch.Select(item => Read(item, token)).ToArray(), token);
                await dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    foreach (var value in values)
                    {
                        value.Item.DisplayName = value.Name;
                        value.Item.VersionText = value.Version;
                        value.Item.LoaderText = value.Loader;
                        value.Item.SizeText = value.Size;
                        if (value.Icon is not null) value.Item.IconPath = value.Icon;
                    }
                }, DispatcherPriority.Background, token);
            }

            // 网络兜底仅针对本地没有图标的条目，固定并发，不为每个条目创建等待任务。
            var missing = items.Where(item => item.IconPath is null).ToArray();
            if (missing.Length == 0) return;
            var query = await Task.Run(() => missing.Select(item =>
            {
                token.ThrowIfCancellationRequested();
                var size = SizeOf(item.FullPath);
                return (ModIconLoader.CacheKeyFor(item.FullPath, size), item.FullPath, size);
            }).ToArray(), token);
            Dictionary<string, string> curseForge;
            try { curseForge = await ModIconLoader.LoadCurseForgeIconsAsync(query, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { AppLog.Error(ex, "curseforge icon batch"); curseForge = []; }
            token.ThrowIfCancellationRequested();
            await dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested) return;
                for (var i = 0; i < missing.Length; i++)
                {
                    if (curseForge.TryGetValue(query[i].Item1, out var icon)) missing[i].IconPath = icon;
                }
            }, DispatcherPriority.Background, token);
            missing = missing.Where(item => item.IconPath is null).ToArray();
            await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (item, ct) =>
            {
                var icon = await ModIconLoader.TryModrinthAsync(item.FullPath, SizeOf(item.FullPath), ct);
                if (icon is null) return;
                await dispatcher.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested) item.IconPath = icon;
                }, DispatcherPriority.Background, ct);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { AppLog.Error(ex, "mod presentation"); }
    }

    private static Presentation Read(ModFileItem item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var size = SizeOf(item.FullPath);
            var metadata = ModFileInspection.ReadMetadata(item.FullPath);
            return new(item, string.IsNullOrWhiteSpace(metadata.Name) ? item.DisplayName : metadata.Name, metadata.Version,
                metadata.Loader, size > 0 ? InstanceService.FormatSize(size) : string.Empty,
                item.IconPath ?? ModIconLoader.TryIconFromJar(item.FullPath, size));
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "mod presentation local");
            return new(item, item.DisplayName, item.VersionText, item.LoaderText, item.SizeText, item.IconPath);
        }
    }

    private static long SizeOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }
}
