using System.IO;
using System.Text.Json;
using static MutsumiLauncher.Services.CurseForgeJson;

namespace MutsumiLauncher.Services;

/// <summary>CurseForge 业务查询；请求路由与响应映射分别由 Transport、Json 负责。</summary>
public sealed class CurseForgeClient
{
    private static readonly CurseForgeTransport DefaultTransport = new(HttpUtil.Create(TimeSpan.FromSeconds(30)),
        () => AppConfig.Current.CurseForgeProxy ?? "", () => DownloadSources.Mcim + "/curseforge/v1");
    private readonly CurseForgeTransport _transport;
    public CurseForgeClient() : this(DefaultTransport) { }
    internal CurseForgeClient(CurseForgeTransport transport) => _transport = transport;
    public static bool IsProxied => DefaultTransport.IsProxied;
    public static bool Available => true;

    private Task<JsonDocument> GetAsync(string path, CancellationToken token, JsonValueKind kind = JsonValueKind.Object)
        => _transport.RequestAsync(path, null, kind, token);
    private Task<JsonDocument> PostAsync(string path, object payload, CancellationToken token, JsonValueKind kind = JsonValueKind.Array)
        => _transport.RequestAsync(path, JsonSerializer.Serialize(payload), kind, token);

    /// <summary>classId：mod 6 / modpack 4471 / resourcepack 12 / shader 6552 / datapack 6945。</summary>
    public async Task<CurseForgeSearchResult> SearchAsync(string query, int classId, string? gameVersion, int? loaderType,
        int page, int pageSize, int sortField = 6, string sortOrder = "desc", CancellationToken cancellationToken = default)
    {
        if (page < 0 || pageSize is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(page));
        if (sortOrder is not ("asc" or "desc")) throw new ArgumentException("无效排序方向。", nameof(sortOrder));
        var parameters = new List<string> { "gameId=432", $"classId={classId}", $"index={(long)page * pageSize}", $"pageSize={pageSize}", $"sortField={sortField}", $"sortOrder={sortOrder}" };
        Filters(parameters, gameVersion, loaderType);
        if (!string.IsNullOrWhiteSpace(query)) parameters.Add("searchFilter=" + Uri.EscapeDataString(query));
        using var document = await GetAsync("/mods/search?" + string.Join('&', parameters), cancellationToken, JsonValueKind.Array).ConfigureAwait(false);
        var mods = Array(document.RootElement, "data").Select(Mod).OfType<CurseForgeMod>().ToArray();
        var pagination = Property(document.RootElement, "pagination");
        return new(mods, pagination.ValueKind == JsonValueKind.Object ? Math.Max(mods.Length, Long(pagination, "totalCount")) : mods.Length);
    }

    public async Task<CurseForgeModDetail?> GetModAsync(int modId, CancellationToken cancellationToken = default)
    {
        using var document = await GetAsync($"/mods/{modId}", cancellationToken).ConfigureAwait(false);
        var detail = Detail(Property(document.RootElement, "data"));
        return detail?.Id == modId ? detail : null;
    }

    /// <summary>批量接口每次最多100项，但调用方集合不得被静默截断。</summary>
    public async Task<Dictionary<int, CurseForgeFile>> GetFilesBatchAsync(IReadOnlyCollection<int> fileIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new Dictionary<int, CurseForgeFile>();
        foreach (var ids in fileIds.Where(id => id > 0).Distinct().ToArray().Chunk(100))
        {
            using var document = await PostAsync("/mods/files", new { fileIds = ids }, cancellationToken).ConfigureAwait(false);
            var requested = ids.ToHashSet();
            foreach (var item in Array(document.RootElement, "data"))
                if (CurseForgeJson.File(item) is { } file && requested.Contains(file.Id)) result[file.Id] = file;
        }
        return result;
    }

    public async Task<Dictionary<int, (CurseForgeModDetail Detail, List<CurseForgeFile> Files)>> GetModsWithLatestFilesAsync(
        IReadOnlyCollection<int> modIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new Dictionary<int, (CurseForgeModDetail, List<CurseForgeFile>)>();
        foreach (var ids in modIds.Where(id => id > 0).Distinct().ToArray().Chunk(100))
        {
            using var document = await PostAsync("/mods", new { modIds = ids }, cancellationToken).ConfigureAwait(false);
            var requested = ids.ToHashSet();
            foreach (var item in Array(document.RootElement, "data"))
                if (Detail(item) is { } detail && requested.Contains(detail.Id))
                    result[detail.Id] = (detail, Array(item, "latestFiles").Select(value => CurseForgeJson.File(value)).OfType<CurseForgeFile>().ToList());
        }
        return result;
    }

    public async Task<IReadOnlyList<CurseForgeModDetail>> GetModsAsync(IReadOnlyCollection<int> modIds, CancellationToken cancellationToken = default)
        => (await GetModsWithLatestFilesAsync(modIds, cancellationToken).ConfigureAwait(false)).Values.Select(value => value.Detail).ToArray();

    private const int FilePageSize = 50;
    private const int MaxFiles = 300;
    public async Task<IReadOnlyList<CurseForgeFile>> GetFilesAsync(int modId, string? gameVersion, int? loaderType, CancellationToken cancellationToken = default)
    {
        var files = new List<CurseForgeFile>(); var seen = new HashSet<int>(); var index = 0;
        for (var page = 0; page < MaxFiles / FilePageSize; page++)
        {
            var (items, rawCount, total) = await RequestFilesAsync(modId, gameVersion, loaderType, index, cancellationToken).ConfigureAwait(false);
            foreach (var file in items) if (seen.Add(file.Id) && files.Count < MaxFiles) files.Add(file);
            index += rawCount;
            if (rawCount == 0 || total >= 0 && index >= total) break;
        }
        return files;
    }

    private async Task<(List<CurseForgeFile> Files, int RawCount, long Total)> RequestFilesAsync(int modId, string? gameVersion,
        int? loaderType, int index, CancellationToken token)
    {
        for (var retry = 0; ; retry++)
        {
            var parameters = new List<string> { $"pageSize={FilePageSize}", $"index={index}" };
            Filters(parameters, gameVersion, loaderType);
            try
            {
                using var document = await GetAsync($"/mods/{modId}/files?" + string.Join('&', parameters), token, JsonValueKind.Array).ConfigureAwait(false);
                var data = Property(document.RootElement, "data");
                var rawCount = data.GetArrayLength(); var pagination = Property(document.RootElement, "pagination");
                var total = Property(pagination, "totalCount").ValueKind == JsonValueKind.Number ? Long(pagination, "totalCount") : -1;
                if (rawCount == 0 && total > index) throw new InvalidDataException("CurseForge 文件分页缺失，不能作为完整列表缓存。");
                return (data.EnumerateArray().Select(value => CurseForgeJson.File(value)).OfType<CurseForgeFile>().ToList(), rawCount, total);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (retry < 2 && ex is System.Net.Http.HttpRequestException or IOException or InvalidDataException or JsonException or TimeoutException)
            { await Task.Delay(300 * (retry + 1), token).ConfigureAwait(false); }
        }
    }

    private static void Filters(List<string> parameters, string? gameVersion, int? loaderType)
    {
        if (!string.IsNullOrWhiteSpace(gameVersion)) parameters.Add("gameVersion=" + Uri.EscapeDataString(gameVersion));
        if (loaderType is { } loader) parameters.Add("modLoaderType=" + loader);
    }

    public async Task<CurseForgeFile?> GetFileAsync(int modId, int fileId, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = await GetAsync($"/mods/{modId}/files/{fileId}", cancellationToken).ConfigureAwait(false);
            var data = Property(document.RootElement, "data");
            if (Int(data, "id") == fileId)
            {
                // 缺失下载地址时先询问专用接口，再使用经过转义的 CDN 规则地址。
                if (string.IsNullOrWhiteSpace(Text(data, "downloadUrl")))
                {
                    var direct = await GetDownloadUrlAsync(modId, fileId, cancellationToken).ConfigureAwait(false);
                    if (CurseForgeJson.File(data, direct) is { } resolved) return resolved;
                }
                if (CurseForgeJson.File(data) is { } file) return file;
            }
        }
        catch (System.Net.Http.HttpRequestException ex) when ((int?)ex.StatusCode is 404 or 429 or 503 or 502)
        { AppLog.Info($"curseforge: 单文件接口 {(int?)ex.StatusCode}，改用文件列表"); }
        return (await GetFilesAsync(modId, null, null, cancellationToken).ConfigureAwait(false)).FirstOrDefault(file => file.Id == fileId);
    }

    private async Task<string?> GetDownloadUrlAsync(int modId, int fileId, CancellationToken token)
    {
        try
        {
            using var document = await GetAsync($"/mods/{modId}/files/{fileId}/download-url", token, JsonValueKind.String).ConfigureAwait(false);
            return Property(document.RootElement, "data").GetString();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or InvalidDataException or JsonException or TimeoutException)
        { AppLog.Error(ex, $"curseforge download-url {modId}/{fileId}"); return null; }
    }

    public async Task<IReadOnlyList<CurseForgeFingerprintMatch>> MatchFingerprintsAsync(IReadOnlyList<uint> fingerprints, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var matches = new List<CurseForgeFingerprintMatch>();
        foreach (var batch in fingerprints.Distinct().ToArray().Chunk(1000))
        {
            using var document = await PostAsync("/fingerprints", new { fingerprints = batch }, cancellationToken, JsonValueKind.Object).ConfigureAwait(false);
            var data = Property(document.RootElement, "data");
            if (Property(data, "exactMatches").ValueKind != JsonValueKind.Array) throw new InvalidDataException("CurseForge 指纹响应缺少 exactMatches。");
            var requested = batch.ToHashSet();
            foreach (var item in Array(data, "exactMatches"))
                if (Match(item) is { } match && requested.Contains(match.Fingerprint)) matches.Add(match);
        }
        return matches;
    }

    public static Task<Dictionary<uint, string>> LookupIconsByFingerprintAsync(IReadOnlyList<uint> fingerprints, CancellationToken cancellationToken = default)
        => new CurseForgeClient().LookupIconsAsync(fingerprints, cancellationToken);
    internal async Task<Dictionary<uint, string>> LookupIconsAsync(IReadOnlyList<uint> fingerprints, CancellationToken token)
    {
        var matches = await MatchFingerprintsAsync(fingerprints, token).ConfigureAwait(false);
        var mods = await GetModsAsync(matches.Select(match => match.ModId).Distinct().ToArray(), token).ConfigureAwait(false);
        var icons = mods.Where(mod => !string.IsNullOrWhiteSpace(mod.IconUrl)).ToDictionary(mod => mod.Id, mod => mod.IconUrl!);
        var result = new Dictionary<uint, string>();
        foreach (var match in matches) if (icons.TryGetValue(match.ModId, out var icon)) result[match.Fingerprint] = icon;
        return result;
    }

    /// <summary>CurseForge 文件指纹（MurmurHash2，seed=1，忽略空白字符）。</summary>
    public static uint ComputeFingerprint(string path, CancellationToken cancellationToken = default)
        => CurseForgeFingerprint.Compute(path, cancellationToken);
}
