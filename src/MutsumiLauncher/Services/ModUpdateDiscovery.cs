using System.Collections.Concurrent;

namespace MutsumiLauncher.Services;

internal sealed record LocalMod(string Path, string FileName);
internal sealed record InspectedMod(LocalMod File, string Sha1, uint Fingerprint, string Loader);
internal sealed record DiscoveredModUpdate(string Path, ModrinthVersion Version, IReadOnlyList<string> AlternateUrls);
internal sealed record ModDiscoveryResult(int Inspected, int Matched, IReadOnlyList<DiscoveredModUpdate> Updates,
    IReadOnlyList<string> FailedSources);

/// <summary>只读的更新发现流程。输入和结果均不依赖 WPF，不修改文件、缓存或页面模型。</summary>
internal sealed class ModUpdateDiscovery
{
    private readonly IModUpdateCatalog _catalog;
    private readonly Func<LocalMod, CancellationToken, InspectedMod> _inspect;

    internal ModUpdateDiscovery(IModUpdateCatalog? catalog = null, Func<LocalMod, CancellationToken, InspectedMod>? inspect = null)
    {
        _catalog = catalog ?? new ModUpdateCatalog();
        _inspect = inspect ?? ((file, token) =>
        {
            var hash = ModFileInspection.HashOf(file.Path, token);
            token.ThrowIfCancellationRequested();
            return new(file, hash.Sha1, hash.Fingerprint, ModFileInspection.ReadMetadata(file.Path).Loader);
        });
    }

    internal async Task<ModDiscoveryResult> FindAsync(IReadOnlyList<LocalMod> files, string gameVersion,
        string loader, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var inspected = new ConcurrentBag<InspectedMod>();
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
            (file, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                try { inspected.Add(_inspect(file, ct)); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { AppLog.Error(ex, "inspect mod " + file.FileName); }
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        var snapshot = inspected.ToArray();
        if (snapshot.Length == 0) return new(0, 0, [], []);
        var failures = new ConcurrentBag<string>();
        async Task<List<(InspectedMod File, ModrinthVersion Version)>> Query(string source,
            Func<Task<List<(InspectedMod, ModrinthVersion)>>> query)
        {
            try { return await query().ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { AppLog.Error(ex, source + " update discovery"); failures.Add(source); return []; }
        }
        var modrinth = Query("Modrinth", async () =>
        {
            var queries = snapshot.GroupBy(file => file.Sha1, StringComparer.OrdinalIgnoreCase)
                .Select(group => (group.Key, (IReadOnlyList<string>)[LoaderKey(
                    string.IsNullOrWhiteSpace(group.First().Loader) ? loader : group.First().Loader)], (string?)gameVersion)).ToArray();
            var versions = await _catalog.ModrinthAsync(queries, token).ConfigureAwait(false);
            return snapshot.Where(file => versions.ContainsKey(file.Sha1))
                .Select(file => (file, versions[file.Sha1])).ToList();
        });
        var curseForge = Query("CurseForge", () => FindCurseForgeAsync(snapshot, gameVersion, loader, token));
        await Task.WhenAll(modrinth, curseForge).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var candidates = modrinth.Result.Concat(curseForge.Result).ToArray();
        var matched = candidates.Select(pair => pair.File.File.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var updates = Merge(candidates, gameVersion, loader);
        return new(snapshot.Length, matched, updates, failures.Order(StringComparer.Ordinal).ToArray());
    }

    private async Task<List<(InspectedMod, ModrinthVersion)>> FindCurseForgeAsync(InspectedMod[] files,
        string gameVersion, string loader, CancellationToken token)
    {
        var fingerprints = files.Where(file => file.Fingerprint != 0).Select(file => file.Fingerprint).Distinct().ToArray();
        if (fingerprints.Length == 0) return [];
        var matches = await _catalog.MatchAsync(fingerprints, token).ConfigureAwait(false);
        if (matches.Count == 0) return [];
        var projectsTask = ReadBatchesAsync(matches.Select(match => match.ModId), _catalog.ProjectsAsync, token);
        var localTask = ReadBatchesAsync(matches.Select(match => match.FileId), _catalog.FilesAsync, token);
        await Task.WhenAll(projectsTask, localTask).ConfigureAwait(false);
        var result = new List<(InspectedMod, ModrinthVersion)>();
        foreach (var match in matches)
        {
            token.ThrowIfCancellationRequested();
            if (!projectsTask.Result.TryGetValue(match.ModId, out var candidates)) continue;
            localTask.Result.TryGetValue(match.FileId, out var current);
            var latest = candidates.Where(file => !string.IsNullOrWhiteSpace(file.DownloadUrl))
                .Where(file => file.GameVersions.Contains(gameVersion, StringComparer.OrdinalIgnoreCase))
                .Where(file => file.Loaders.Count == 0 || file.Loaders.Contains(LoaderKey(loader), StringComparer.OrdinalIgnoreCase))
                .Where(file => file.Id != match.FileId && (current is null || file.FileDate > current.FileDate
                    || file.FileDate == current.FileDate && file.Id > current.Id))
                .OrderByDescending(file => file.FileDate).ThenByDescending(file => file.Id).FirstOrDefault();
            if (latest is null) continue;
            // 同一文件可能以 .jar / .jar.disabled 或不同名字存在，不能用一对一字典丢掉其余条目。
            foreach (var file in files.Where(file => match.Fingerprint != 0
                         ? file.Fingerprint == match.Fingerprint
                         : file.File.FileName.Equals(match.FileName, StringComparison.OrdinalIgnoreCase)))
                result.Add((file, ToVersion(latest)));
        }
        return result;
    }

    private static async Task<Dictionary<int, T>> ReadBatchesAsync<T>(IEnumerable<int> ids,
        Func<IReadOnlyCollection<int>, CancellationToken, Task<Dictionary<int, T>>> query, CancellationToken token)
    {
        var result = new Dictionary<int, T>();
        foreach (var batch in ids.Where(id => id > 0).Distinct().Chunk(100))
        {
            token.ThrowIfCancellationRequested();
            foreach (var pair in await query(batch, token).ConfigureAwait(false)) result[pair.Key] = pair.Value;
        }
        return result;
    }

    internal static IReadOnlyList<DiscoveredModUpdate> Merge(
        IEnumerable<(InspectedMod File, ModrinthVersion Version)> candidates, string gameVersion, string loader)
    {
        return candidates.Where(pair => Compatible(pair.Version, gameVersion,
                string.IsNullOrWhiteSpace(pair.File.Loader) ? loader : pair.File.Loader))
            .Where(pair => !pair.Version.Files.Any(file => string.Equals(file.Hashes?.Sha1, pair.File.Sha1, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(pair => pair.File.File.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var versions = group.OrderByDescending(pair => pair.Version.DatePublished).ToArray();
                var chosen = versions[0].Version;
                var primary = Primary(chosen)!;
                // 只有明确的相同 SHA-1 才能换源，不能把同名的不同构建混为一谈。
                var urls = string.IsNullOrWhiteSpace(primary.Hashes?.Sha1) ? [] : versions
                    .Select(pair => Primary(pair.Version)).Where(file => file is not null
                        && string.Equals(file.Hashes?.Sha1, primary.Hashes.Sha1, StringComparison.OrdinalIgnoreCase))
                    .Select(file => file!.Url).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return new DiscoveredModUpdate(group.Key, chosen, urls);
            }).ToArray();
    }

    internal static string LoaderKey(string loader) => loader.Trim().ToLowerInvariant() switch
    {
        "neo forge" => "neoforge",
        var other => other,
    };
    private static ModrinthFile? Primary(ModrinthVersion version) => version.Files.FirstOrDefault(file => file.Primary) ?? version.Files.FirstOrDefault();
    private static bool Compatible(ModrinthVersion version, string gameVersion, string loader)
        => Primary(version) is { Url.Length: > 0 }
           && (version.GameVersions.Count == 0 || version.GameVersions.Contains(gameVersion, StringComparer.OrdinalIgnoreCase))
           && (version.Loaders.Count == 0 || version.Loaders.Contains(LoaderKey(loader), StringComparer.OrdinalIgnoreCase));

    private static ModrinthVersion ToVersion(CurseForgeFile file) => new()
    {
        Id = file.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), Name = file.DisplayName,
        VersionNumber = string.IsNullOrWhiteSpace(file.DisplayName) ? file.FileName : file.DisplayName,
        VersionType = file.ReleaseType, DatePublished = file.FileDate,
        GameVersions = file.GameVersions.ToList(), Loaders = file.Loaders.ToList(),
        Files = [new() { Url = file.DownloadUrl, Filename = file.FileName, Primary = true, Size = file.Length,
            Hashes = new() { Sha1 = file.Sha1 } }],
    };
}

internal interface IModUpdateCatalog
{
    Task<Dictionary<string, ModrinthVersion>> ModrinthAsync(IReadOnlyList<(string Hash, IReadOnlyList<string> Loaders, string? GameVersion)> files, CancellationToken token);
    Task<IReadOnlyList<CurseForgeFingerprintMatch>> MatchAsync(IReadOnlyList<uint> fingerprints, CancellationToken token);
    Task<Dictionary<int, List<CurseForgeFile>>> ProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken token);
    Task<Dictionary<int, CurseForgeFile>> FilesAsync(IReadOnlyCollection<int> ids, CancellationToken token);
}

internal sealed class ModUpdateCatalog : IModUpdateCatalog
{
    private readonly ModrinthClient _modrinth = new();
    private readonly CurseForgeClient _curseForge = new();
    public Task<Dictionary<string, ModrinthVersion>> ModrinthAsync(IReadOnlyList<(string Hash, IReadOnlyList<string> Loaders, string? GameVersion)> files, CancellationToken token)
        => _modrinth.CheckUpdatesIndividualAsync(files, token);
    public Task<IReadOnlyList<CurseForgeFingerprintMatch>> MatchAsync(IReadOnlyList<uint> fingerprints, CancellationToken token)
        => _curseForge.MatchFingerprintsAsync(fingerprints, token);
    public async Task<Dictionary<int, List<CurseForgeFile>>> ProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken token)
        => (await _curseForge.GetModsWithLatestFilesAsync(ids, token).ConfigureAwait(false)).ToDictionary(pair => pair.Key, pair => pair.Value.Files);
    public Task<Dictionary<int, CurseForgeFile>> FilesAsync(IReadOnlyCollection<int> ids, CancellationToken token)
        => _curseForge.GetFilesBatchAsync(ids, token);
}
