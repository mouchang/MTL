using System.IO;

namespace MutsumiLauncher.Services;

internal sealed record LaunchDependency(string Path, string? Url, string? Sha1, long? Size, bool Native);

/// <summary>启动时补齐普通库与native库，保留声明校验值；只修复本地缓存，不改引用源。</summary>
internal sealed class LaunchDependencies(string localRoot, Func<string, string> resolve,
    Func<LaunchDependency, string, CancellationToken, Task> download)
{
    internal static IEnumerable<Library> Allowed(VersionDetail detail) => detail.Libraries.Where(library =>
    {
        if (library.Rules is not { Count: > 0 }) return true;
        var allowed = false;
        foreach (var rule in library.Rules)
            if (rule.Os?.Name is not { Length: > 0 } os || os.Equals("windows", StringComparison.OrdinalIgnoreCase))
                allowed = rule.Action.Equals("allow", StringComparison.OrdinalIgnoreCase);
        return allowed;
    });
    internal static IEnumerable<Artifact> Natives(Library library) => library.Downloads?.Classifiers?
        .Where(pair => pair.Key.Equals("natives-windows", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("natives-windows-64", StringComparison.OrdinalIgnoreCase)
            || pair.Key.Equals("natives-windows-x86_64", StringComparison.OrdinalIgnoreCase))
        .Select(pair => pair.Value) ?? [];
    internal static string? ClasspathPath(Library library) => library.Downloads?.Artifact?.Path
        ?? (library.Downloads?.Classifiers is { Count: > 0 } ? null : GameLauncher.MavenPathFromName(library.Name));
    internal static IReadOnlyList<LaunchDependency> Plan(VersionDetail detail)
    {
        var items = new List<LaunchDependency>();
        foreach (var library in Allowed(detail))
        {
            if (ClasspathPath(library) is { } path)
            {
                var artifact = library.Downloads?.Artifact;
                if (artifact?.Size < 0) throw new InvalidDataException("依赖大小不能为负数。");
                var url = artifact?.Url;
                if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(library.Url)) url = library.Url.TrimEnd('/') + "/" + path.Replace('\\', '/');
                items.Add(new(path, url, artifact?.Sha1, artifact?.Size > 0 ? artifact.Size : null, false));
            }
            foreach (var native in Natives(library))
            {
                if (native.Size < 0) throw new InvalidDataException("native 大小不能为负数。");
                if (string.IsNullOrWhiteSpace(native.Path)) throw new InvalidDataException("native 库缺少路径。");
                items.Add(new(native.Path, native.Url, native.Sha1, native.Size > 0 ? native.Size : null, true));
            }
        }
        foreach (var item in items)
        {
            SafePaths.ValidateRelative(item.Path);
            if (!string.IsNullOrWhiteSpace(item.Sha1) && (item.Sha1.Length != 40 || !item.Sha1.All(Uri.IsHexDigit))) throw new InvalidDataException("依赖 SHA-1 无效。");
        }
        return items.GroupBy(item => item.Path.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var hashes = group.Select(item => item.Sha1).Where(hash => !string.IsNullOrWhiteSpace(hash)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var sizes = group.Where(item => item.Size.HasValue).Select(item => item.Size).Distinct().ToArray();
            if (hashes.Length > 1 || sizes.Length > 1) throw new InvalidDataException("同路径依赖声明了冲突的校验值。");
            return group.First() with { Url = group.Select(item => item.Url).FirstOrDefault(url => !string.IsNullOrWhiteSpace(url)),
                Sha1 = hashes.FirstOrDefault(), Size = sizes.FirstOrDefault(), Native = group.Any(item => item.Native) };
        }).ToArray();
    }
    internal async Task<IReadOnlyList<string>> EnsureAsync(VersionDetail detail, IProgress<LaunchProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var plan = Plan(detail);
        // 全部目标先预检，后面的坏路径不得在前面的文件已下载后才暴露。
        foreach (var file in plan) SafePaths.ResolveFile(localRoot, file.Path);
        var missing = new List<string>(); var done = 0;
        foreach (var file in plan)
        {
            token.ThrowIfCancellationRequested();
            var existing = resolve(file.Path);
            if (Matches(existing, file, token)) continue;
            var target = SafePaths.ResolveFile(localRoot, file.Path);
            try
            {
                await download(file, target, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!Matches(target, file, token)) throw new InvalidDataException("补齐的依赖校验失败：" + file.Path);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { AppLog.Error(ex, "prepare launch dependency " + file.Path); missing.Add(file.Path); }
            progress?.Report(new(12 + 4.0 * ++done / Math.Max(1, plan.Count), $"检查/补齐依赖 {done}/{plan.Count}…"));
        }
        return missing;
    }
    private static bool Matches(string path, LaunchDependency file, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested(); var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || file.Size is { } size && info.Length != size) return false;
            return string.IsNullOrWhiteSpace(file.Sha1) || FileIntegrity.Sha1Of(path, token).Equals(file.Sha1, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) { throw; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
