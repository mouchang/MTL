using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MutsumiLauncher.Services;

public sealed class FabricLoaderEntry
{
    [JsonPropertyName("loader")]
    public FabricLoaderInfo Loader { get; set; } = new();
}

public sealed class FabricLoaderInfo
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;


}

/// <summary>Fabric Loader 安装：取 meta 的 profile JSON + 下载 Fabric 依赖库。</summary>
public sealed class FabricLoader
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
        => HttpUtil.Create(TimeSpan.FromMinutes(5));

    public static async Task<IReadOnlyList<FabricLoaderEntry>> GetLoadersAsync(string gameVersion,
        CancellationToken cancellationToken = default)
    {
        var json = await GetMetaAsync($"versions/loader/{gameVersion}", cancellationToken);
        return JsonSerializer.Deserialize<List<FabricLoaderEntry>>(json) ?? [];
    }

    public static async Task<string> GetProfileJsonAsync(string gameVersion, string loaderVersion,
        CancellationToken cancellationToken = default)
        => await GetMetaAsync($"versions/loader/{gameVersion}/{loaderVersion}/profile/json",
            cancellationToken);

    /// <summary>Fabric meta 官方源失败时切 BMCLAPI。</summary>
    private static async Task<string> GetMetaAsync(string relative, CancellationToken cancellationToken)
    {
        Exception? last = null;

        foreach (var endpoint in DownloadSources.FabricMetaEndpoints())
        {
            try
            {
                return await Http.GetStringAsync(endpoint.Url.TrimEnd('/') + "/" + relative,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                last = ex;
                AppLog.Error(ex, $"fabric meta {endpoint.Url}");
            }
        }

        throw new InvalidOperationException("获取 Fabric 信息失败：" + last?.Message, last);
    }

    /// <summary>安装 Fabric 版本，返回版本 ID。基础原版必须已安装。</summary>
    public async Task<string> InstallAsync(string gameVersion, string loaderVersion,
        IProgress<InstallProgress>? progress = null, string? instanceName = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(new InstallProgress(5, "获取 Fabric 配置…"));
        using var operation = DataOperationGate.EnterOperation();
        SafePaths.FileName(gameVersion);
        SafePaths.FileName(loaderVersion);
        var json = await GetProfileJsonAsync(gameVersion, loaderVersion, cancellationToken);

        var id = string.IsNullOrWhiteSpace(instanceName)
            ? $"fabric-loader-{loaderVersion}-{gameVersion}"
            : instanceName.Trim();
        var versionDir = ManifestPaths.VersionDirectory(GamePaths.VersionsDir, id);
        using var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, versionDir);
        using var transaction = new InstallationTransaction(GamePaths.VersionsDir, id);
        versionDir = transaction.DirectoryPath;
        var detail = JsonSerializer.Deserialize<VersionDetail>(json)
                      ?? throw new InvalidOperationException("Fabric 配置解析失败");
        ManifestPaths.ValidateVersion(detail, GamePaths.LibrariesDir, GamePaths.AssetsDir);
        await File.WriteAllTextAsync(SafePaths.ResolveFile(versionDir, $"{id}.json"), json, cancellationToken);

        var libraries = detail.Libraries;
        var jobs = new List<(IReadOnlyList<DownloadEndpoint> Endpoints, string Target)>();

        foreach (var library in libraries)
        {
            var path = MavenPath(library.Name);
            if (path is null) continue;

            var target = SafePaths.ResolveFile(GamePaths.LibrariesDir, path);
            SafePaths.ResolveFile(GamePaths.LibrariesDir, path + ".part");
            if (File.Exists(target)) continue;

            var baseUrl = string.IsNullOrWhiteSpace(library.Url)
                ? "https://maven.fabricmc.net/"
                : library.Url!;

            var officialUrl = baseUrl.TrimEnd('/') + "/" + path.Replace('\\', '/');
            jobs.Add((await DownloadSources.LibraryAsync(officialUrl, path, cancellationToken), target));
        }

        var completed = 0;

        await Task.WhenAll(jobs.Select(async job =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(job.Target)!);
            await DownloadEngine.DownloadAsync(job.Endpoints, job.Target, null, null, null,
                cancellationToken);

            var done = Interlocked.Increment(ref completed);
            progress?.Report(new InstallProgress(10 + 80.0 * done / Math.Max(1, jobs.Count),
                $"下载 Fabric 依赖 {done}/{jobs.Count}…"));
        }));

        InstallationTransaction.RenameProfile(versionDir, id, id);
        transaction.Commit(cancellationToken);
        progress?.Report(new InstallProgress(100, "Fabric 安装完成"));
        AppLog.Info($"fabric installed: {id}");
        return id;
    }

    private static string? MavenPath(string coordinates) => GameLauncher.MavenPathFromName(coordinates);

}
