using System.IO;

namespace MutsumiLauncher.Services;

internal sealed record VersionLoaderRequest(string GameVersion, string Kind);
internal sealed record VersionLoaderOption(string Version, OptiFineBuild? OptiFine = null);

/// <summary>加载器版本来源与筛选。不修改页面字典，失败和取消不会被记成已加载。</summary>
internal sealed class VersionLoaderCatalog
{
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<FabricLoaderEntry>>> _fabric;
    private readonly Func<LoaderKind, string, CancellationToken, Task<IReadOnlyList<string>>> _forge;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<OptiFineBuild>>> _optiFine;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ModrinthVersion>>> _api;
    internal VersionLoaderCatalog(
        Func<string, CancellationToken, Task<IReadOnlyList<FabricLoaderEntry>>>? fabric = null,
        Func<LoaderKind, string, CancellationToken, Task<IReadOnlyList<string>>>? forge = null,
        Func<string, CancellationToken, Task<IReadOnlyList<OptiFineBuild>>>? optiFine = null,
        Func<CancellationToken, Task<IReadOnlyList<ModrinthVersion>>>? api = null)
    {
        _fabric = fabric ?? FabricLoader.GetLoadersAsync; _forge = forge ?? ForgeLoader.GetVersionsAsync;
        _optiFine = optiFine ?? OptiFineLoader.GetVersionsAsync;
        _api = api ?? (token => new ModrinthClient().GetVersionsAsync("fabric-api", cancellationToken: token));
    }

    internal async Task<IReadOnlyList<VersionLoaderOption>> LoadAsync(VersionLoaderRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IEnumerable<VersionLoaderOption> result;
        switch (request.Kind)
        {
            case "fabric":
                result = (await _fabric(request.GameVersion, token)).Select(entry => new VersionLoaderOption(entry.Loader.Version)); break;
            case "forge": case "neoforge":
                result = (await _forge(request.Kind == "forge" ? LoaderKind.Forge : LoaderKind.NeoForge, request.GameVersion, token)).Select(version => new VersionLoaderOption(version)); break;
            case "optifine":
                var builds = await _optiFine(request.GameVersion, token);
                var stable = builds.Where(build => !build.IsPreview).ToArray();
                result = (stable.Length > 0 ? stable : builds).Select(build => new VersionLoaderOption(build.Display, build)); break;
            default: throw new InvalidOperationException("未知加载器。");
        }
        token.ThrowIfCancellationRequested();
        return result.Where(option => !string.IsNullOrWhiteSpace(option.Version)).DistinctBy(option => option.Version).ToArray();
    }

    internal async Task<IReadOnlyList<ModrinthVersion>> FabricApiAsync(string gameVersion, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var versions = await _api(token);
        token.ThrowIfCancellationRequested();
        return versions.Where(version => version.GameVersions.Contains(gameVersion)
                && version.Loaders.Contains("fabric", StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(version => version.DatePublished).Take(30).ToArray();
    }

    internal static string DisplayName(string kind) => kind switch
    {
        "fabric" => "Fabric", "forge" => "Forge", "neoforge" => "NeoForge", "optifine" => "OptiFine", _ => kind,
    };

    internal static IReadOnlySet<string> Installed(string versionsRoot, string gameVersion, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var found = new HashSet<string>();
        if (string.IsNullOrWhiteSpace(gameVersion)) return found;
        if (!Directory.Exists(versionsRoot)) return found;
        foreach (var path in Directory.EnumerateDirectories(versionsRoot))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.StartsWith(".mtl-", StringComparison.OrdinalIgnoreCase) || !MatchesGameVersion(name, gameVersion)) continue;
            foreach (var kind in new[] { "fabric", "forge", "neoforge", "optifine" })
                if (name.Contains(kind, StringComparison.OrdinalIgnoreCase) && (kind != "forge" || !name.Contains("neoforge", StringComparison.OrdinalIgnoreCase))) found.Add(kind);
        }
        return found;
    }

    private static bool MatchesGameVersion(string name, string version)
    {
        // 1.20.4 不能误命中 1.20.40；同时保留加载器原生前缀与合并实例后缀命名。
        var index = name.IndexOf(version, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var end = index + version.Length;
            if ((index == 0 || !char.IsLetterOrDigit(name[index - 1]) && name[index - 1] != '.')
                && (end == name.Length || !char.IsLetterOrDigit(name[end]) && name[end] != '.')) return true;
            index = name.IndexOf(version, index + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }
}
