using System.IO;

namespace MutsumiLauncher.Services;

internal sealed record ModDirectoryRequest(string Instance, string Directory);
internal sealed record ModDirectoryEntry(string FileName, string FullPath, string DisplayName, bool Enabled, ModUpdateCache.Entry? Update);
internal sealed record ModDirectorySnapshot(ModDirectoryRequest Request, string GameVersion, string Loader, IReadOnlyList<ModDirectoryEntry> Files);

/// <summary>Mod 目录、实例信息及更新缓存的只读快照。不创建目录、不接触绑定对象，全部 I/O 在后台执行。</summary>
internal sealed class ModDirectoryCatalog
{
    private readonly Func<string, IEnumerable<string>> _files;
    private readonly Func<string, Dictionary<string, ModUpdateCache.Entry>> _cache;
    private readonly Func<string, InstanceInfo> _info;
    internal ModDirectoryCatalog(Func<string, IEnumerable<string>>? files = null,
        Func<string, Dictionary<string, ModUpdateCache.Entry>>? cache = null, Func<string, InstanceInfo>? info = null)
    {
        _files = files ?? Directory.EnumerateFiles;
        _cache = cache ?? ModUpdateCache.Load;
        _info = info ?? (instance => InstanceService.GetInfo(instance, includeModCount: false));
    }

    internal Task<ModDirectorySnapshot> LoadAsync(ModDirectoryRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            SafePaths.ResolveFile(request.Directory, ".mtl-probe");
            var info = _info(request.Instance);
            token.ThrowIfCancellationRequested();
            var cached = _cache(request.Instance);
            token.ThrowIfCancellationRequested();
            var entries = new List<ModDirectoryEntry>();
            try
            {
                foreach (var path in _files(request.Directory))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(path);
                    var enabled = name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
                    if (!enabled && !name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) continue;
                    // 枚举器及缓存都不是路径授权；拒绝越界、别名、目录链接和文件链接。
                    var safe = SafePaths.ResolveFile(request.Directory, SafePaths.FileName(name));
                    if (!Path.GetFullPath(path).Equals(safe, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Mod 文件不在所选目录内。");
                    var display = Path.GetFileNameWithoutExtension(enabled ? name : name[..^".disabled".Length]);
                    cached.TryGetValue(ModUpdateCache.KeyOf(name), out var update);
                    if (update is not null)
                        update = string.IsNullOrWhiteSpace(update.DownloadUrl) ? null : update with
                        {
                            AlternateUrls = string.IsNullOrWhiteSpace(update.Sha1) ? null : update.AlternateUrls?.ToArray(),
                        };
                    entries.Add(new(name, safe, display, enabled, update));
                }
            }
            catch (DirectoryNotFoundException) { entries.Clear(); }
            token.ThrowIfCancellationRequested();
            return new ModDirectorySnapshot(request, info.GameVersion, info.Loader,
                entries.OrderBy(entry => entry.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray());
        }, token);
    }
}
