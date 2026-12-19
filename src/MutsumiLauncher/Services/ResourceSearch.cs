namespace MutsumiLauncher.Services;

internal sealed record ResourceSourcePage(IReadOnlyList<ResourceHit> Hits, long Total);

internal interface IResourceSearchBackend
{
    Task<ResourceSourcePage> SearchAsync(ResourcePlatform platform, ResourceSearchRequest request, int offset, int limit, CancellationToken token);
}

internal sealed class ResourceSearchBackend(ModrinthClient modrinth, CurseForgeClient curseForge) : IResourceSearchBackend
{
    public async Task<ResourceSourcePage> SearchAsync(ResourcePlatform platform, ResourceSearchRequest request, int offset, int limit, CancellationToken token)
    {
        if (platform == ResourcePlatform.Modrinth)
        {
            var index = request.Sort switch { ResourceSort.Updated => "updated", ResourceSort.Relevance => "relevance", _ => "downloads" };
            var page = await modrinth.SearchAsync(request.Query, request.ProjectType, request.GameVersion, request.Loader,
                request.Category, limit, offset, index, token).ConfigureAwait(false);
            return new(page.Hits.Select(hit => new ResourceHit(hit, platform, hit.DateModified)).ToArray(), page.TotalHits);
        }
        var classId = request.ProjectType switch { "modpack" => 4471, "datapack" => 6945, "resourcepack" => 12, "shader" => 6552, _ => 6 };
        var loader = request.Loader?.ToLowerInvariant() switch { "fabric" => 4, "quilt" => 5, "neoforge" => 6, "forge" => 1, _ => (int?)null };
        var sort = request.Sort switch { ResourceSort.Updated => 3, ResourceSort.Relevance => 1, _ => 6 };
        var result = await curseForge.SearchAsync(request.Query, classId, request.GameVersion, loader,
            offset / limit, limit, sort, "desc", token).ConfigureAwait(false);
        return new(result.Mods.Select(mod => ResourceModels.Hit(mod, request.ProjectType)).ToArray(), result.Total);
    }
}

internal sealed record ResourceSearchOptions
{
    internal int Capacity { get; init; } = 6;
    internal int MaxItems { get; init; } = 4000;
    internal int MaxPages { get; init; } = 100;
    internal TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(10);
    internal TimeSpan FirstWait { get; init; } = TimeSpan.FromMilliseconds(2500);
    internal TimeSpan NextWait { get; init; } = TimeSpan.FromMilliseconds(1200);
    internal TimeSpan FillTimeout { get; init; } = TimeSpan.FromSeconds(45);
}

/// <summary>双源只读搜索。分页串行补抓、后台 CF 单飞，所有池状态在同一锁内发布/快照；请求取消与缓存寿命分离。</summary>
internal sealed class ResourceSearch : IDisposable
{
    private readonly IResourceSearchBackend _backend;
    private readonly ResourceResultGrouping _grouping;
    private readonly ResourceSearchOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string, string?> _translate;
    private readonly object _cacheSync = new();
    private readonly Dictionary<ResourceSearchRequest, Bucket> _cache = [];
    private readonly LinkedList<ResourceSearchRequest> _lru = new();
    private readonly Dictionary<ResourceSearchRequest, (string Query, DateTimeOffset Expires)> _fallbacks = [];
    private bool _disposed;

    internal ResourceSearch(IResourceSearchBackend backend, ResourceResultGrouping? grouping = null, ResourceSearchOptions? options = null,
        Func<DateTimeOffset>? clock = null, Func<string, string?>? translate = null)
    {
        _backend = backend; _grouping = grouping ?? new(); _options = options ?? new();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _translate = translate ?? (query => TranslationTable.HasChinese(query) ? TranslationTable.TranslateToEnglish(query) : null);
        if (_options.Capacity <= 0 || _options.MaxItems < 2 || _options.MaxPages <= 0 || _options.Lifetime <= TimeSpan.Zero
            || _options.FirstWait < TimeSpan.Zero || _options.NextWait < TimeSpan.Zero || _options.FillTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options));
    }

    internal async Task<ResourceSearchPage> SearchAsync(ResourceSearchRequest request, int page, int pageSize, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (page < 0 || pageSize is < 1 or > 100 || (long)page * pageSize > int.MaxValue - 100)
            throw new ArgumentOutOfRangeException(nameof(page));
        lock (_cacheSync) ObjectDisposedException.ThrowIf(_disposed, this);
        var translated = request.ProjectType.Equals("mod", StringComparison.OrdinalIgnoreCase) ? _translate(request.Query) : null;
        var source = string.IsNullOrWhiteSpace(translated) ? request.Query : translated;
        var normalized = SearchText.Normalize(source);
        var effective = request with { Query = normalized.Length > 0 ? normalized : source.Trim() };
        var original = effective;
        lock (_cacheSync)
        {
            if (_fallbacks.TryGetValue(original, out var alias))
            {
                if (alias.Expires > _clock()) effective = effective with { Query = alias.Query };
                else _fallbacks.Remove(original);
            }
        }
        var result = await CoreAsync(effective, page, pageSize, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // 尚有来源在补抓时不能切到另一关键词，否则原查询的迟到结果永远无法被补刷看到。
        if (result.Hits.Count > 0 || page > 0 || result.CurseForgePending) return result;
        var fallback = SearchText.LongestToken(effective.Query);
        if (string.IsNullOrWhiteSpace(fallback) || fallback.Equals(effective.Query, StringComparison.OrdinalIgnoreCase)) return result;
        lock (_cacheSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_fallbacks.Count >= _options.Capacity) _fallbacks.Remove(_fallbacks.Keys.First());
            _fallbacks[original] = (fallback, _clock() + _options.Lifetime);
        }
        return await CoreAsync(effective with { Query = fallback }, page, pageSize, token).ConfigureAwait(false);
    }

    private async Task<ResourceSearchPage> CoreAsync(ResourceSearchRequest request, int page, int pageSize, CancellationToken token)
    {
        if (request.Platform is { } platform)
        {
            var result = await _backend.SearchAsync(platform, request, page * pageSize, pageSize, token).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var total = Math.Max(0, result.Total);
            return new(result.Hits.Select(ResourceModels.Copy).ToArray(), total, platform == ResourcePlatform.Modrinth ? total : 0,
                platform == ResourcePlatform.CurseForge ? total : 0, Pages(total, pageSize));
        }
        var bucket = Acquire(request);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, bucket.Lifetime.Token);
            var current = linked.Token;
            await bucket.Gate.WaitAsync(current).ConfigureAwait(false);
            try
            {
                var mdTarget = (int)Math.Min(_options.MaxItems, ((long)page + 2) * pageSize);
                var cfTarget = (int)Math.Min(_options.MaxItems, ((long)page + 1) * pageSize);
                await EnsureModrinthAsync(bucket, request, mdTarget, current).ConfigureAwait(false);
                await EnsureCurseForgeAsync(bucket, request, cfTarget, page == 0 ? _options.FirstWait : _options.NextWait, current).ConfigureAwait(false);
                current.ThrowIfCancellationRequested();
                Snapshot snapshot;
                lock (bucket.Sync) snapshot = new(bucket.Modrinth.ToArray(), bucket.CurseForge.ToArray(), bucket.ModrinthTotal,
                    bucket.CurseForgeTotal, bucket.ModrinthDone, bucket.CurseForgeDone, bucket.CurseForgeTask is { IsCompleted: false });
                var md = Sort(snapshot.Modrinth, request.Sort); var cf = Sort(snapshot.CurseForge, request.Sort);
                var interleaved = new List<ResourceHit>(md.Length + cf.Length);
                for (var i = 0; i < Math.Max(md.Length, cf.Length); i++)
                {
                    if (i < md.Length) interleaved.Add(md[i]);
                    if (i < cf.Length) interleaved.Add(cf[i]);
                }
                var groups = Stabilize(bucket, _grouping.Group(interleaved));
                if (!snapshot.Pending && (snapshot.CurseForgeDone || cf.Length >= cfTarget)
                    && (snapshot.ModrinthDone || md.Length >= mdTarget))
                    bucket.PinnedGroups = Math.Max(bucket.PinnedGroups, Math.Min(groups.Count, (page + 1) * pageSize));
                var cap = Math.Min(_options.MaxPages, Math.Max(1, _options.MaxItems / pageSize / 2));
                var total = AddTotals(snapshot.ModrinthTotal, snapshot.CurseForgeTotal);
                var knownPages = Pages(groups.Count, pageSize);
                var exhausted = snapshot.ModrinthDone && snapshot.CurseForgeDone || md.Length + cf.Length >= _options.MaxItems;
                var count = Math.Clamp(exhausted ? knownPages : Math.Max(knownPages, Pages(total, pageSize)), 1, cap);
                var hits = groups.Skip(page * pageSize).Take(pageSize).SelectMany(group => group).Select(ResourceModels.Copy).ToArray();
                current.ThrowIfCancellationRequested();
                return new(hits, total, snapshot.ModrinthTotal, snapshot.CurseForgeTotal, count, snapshot.Pending);
            }
            finally { bucket.Gate.Release(); }
        }
        finally { bucket.ReleaseReader(); }
    }

    private async Task EnsureModrinthAsync(Bucket bucket, ResourceSearchRequest request, int target, CancellationToken token)
    {
        for (var guard = 0; guard < 12; guard++)
        {
            int offset;
            lock (bucket.Sync)
            {
                if (bucket.ModrinthDone || bucket.Modrinth.Count >= target || bucket.Count >= _options.MaxItems) return;
                offset = bucket.ModrinthOffset;
            }
            try
            {
                var result = await _backend.SearchAsync(ResourcePlatform.Modrinth, request, offset, 40, token).WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var hits = result.Hits.Take(40).Select(ResourceModels.Copy).ToArray();
                lock (bucket.Sync)
                {
                    token.ThrowIfCancellationRequested();
                    bucket.ModrinthTotal = Math.Max(0, result.Total);
                    bucket.ModrinthOffset += hits.Length;
                    Append(bucket.Modrinth, hits, _options.MaxItems - bucket.Count);
                    bucket.ModrinthDone = hits.Length < 40 || bucket.ModrinthOffset >= bucket.ModrinthTotal;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { AppLog.Error(ex, "modrinth aggregate search"); return; }
        }
    }

    private async Task EnsureCurseForgeAsync(Bucket bucket, ResourceSearchRequest request, int target, TimeSpan wait, CancellationToken token)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        for (var guard = 0; guard < 12; guard++)
        {
            Task task;
            lock (bucket.Sync)
            {
                token.ThrowIfCancellationRequested();
                if (bucket.CurseForgeDone || bucket.CurseForge.Count >= target || bucket.Count >= _options.MaxItems) return;
                if (bucket.CurseForgeTask is null || bucket.CurseForgeTask.IsCompleted)
                {
                    bucket.AddUse();
                    // 后台任务只归 bucket 所有，某个分页/预取调用取消不会取消其它调用共用的补抓。
                    bucket.CurseForgeTask = Task.Run(async () =>
                    {
                        try { await FillCurseForgeAsync(bucket, request).ConfigureAwait(false); }
                        finally { bucket.Release(); }
                    });
                }
                task = bucket.CurseForgeTask;
            }
            var remaining = wait - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero && !task.IsCompleted) return;
            try { await task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, token).ConfigureAwait(false); }
            catch (TimeoutException) { return; }
            token.ThrowIfCancellationRequested();
            lock (bucket.Sync) if (bucket.CurseForgeFailed) return;
        }
    }

    private async Task FillCurseForgeAsync(Bucket bucket, ResourceSearchRequest request)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(bucket.Lifetime.Token);
        timeout.CancelAfter(_options.FillTimeout);
        try
        {
            int offset;
            lock (bucket.Sync) { offset = bucket.CurseForgeOffset; bucket.CurseForgeFailed = false; }
            var result = await _backend.SearchAsync(ResourcePlatform.CurseForge, request, offset, 20, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            var hits = result.Hits.Take(20).Select(ResourceModels.Copy).ToArray();
            lock (bucket.Sync)
            {
                timeout.Token.ThrowIfCancellationRequested();
                bucket.CurseForgeTotal = Math.Max(0, result.Total);
                bucket.CurseForgeOffset += 20; // CF 以固定 pageSize 翻页，不随剩余容量改变 index。
                Append(bucket.CurseForge, hits, _options.MaxItems - bucket.Count);
                bucket.CurseForgeDone = hits.Length < 20 || bucket.CurseForgeOffset >= bucket.CurseForgeTotal;
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            lock (bucket.Sync) bucket.CurseForgeFailed = true;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "curseforge aggregate search");
            lock (bucket.Sync) bucket.CurseForgeFailed = true;
        }
    }

    private Bucket Acquire(ResourceSearchRequest request)
    {
        var retired = new List<Bucket>();
        Bucket bucket;
        lock (_cacheSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var key in _cache.Where(pair => pair.Value.Expires <= _clock()).Select(pair => pair.Key).ToArray())
            {
                var stale = _cache[key]; _cache.Remove(key); _lru.Remove(stale.Node!); retired.Add(stale);
            }
            if (!_cache.TryGetValue(request, out bucket!))
            {
                if (_cache.Count >= _options.Capacity)
                {
                    var key = _lru.First!.Value; var stale = _cache[key]; _cache.Remove(key); _lru.RemoveFirst(); retired.Add(stale);
                }
                bucket = new() { Expires = _clock() + _options.Lifetime, Node = _lru.AddLast(request) };
                _cache.Add(request, bucket);
            }
            else { _lru.Remove(bucket.Node!); _lru.AddLast(bucket.Node!); }
            bucket.AddReader();
        }
        foreach (var stale in retired) stale.Retire();
        return bucket;
    }

    public void Dispose()
    {
        Bucket[] buckets;
        lock (_cacheSync) { if (_disposed) return; _disposed = true; buckets = _cache.Values.ToArray(); _cache.Clear(); _lru.Clear(); _fallbacks.Clear(); }
        foreach (var bucket in buckets) bucket.Retire(force: true);
    }

    private static int Pages(long total, int size) => (int)Math.Clamp(total / size + (total % size == 0 ? 0 : 1), 1, int.MaxValue);
    private static long AddTotals(long first, long second) => first > long.MaxValue - second ? long.MaxValue : first + second;
    private static ResourceHit[] Sort(ResourceHit[] hits, ResourceSort sort) => sort switch
    {
        ResourceSort.Updated => hits.OrderByDescending(hit => hit.Updated).ToArray(),
        ResourceSort.Relevance => hits,
        _ => hits.OrderByDescending(hit => hit.Hit.Downloads).ToArray(),
    };
    private static void Append(List<ResourceHit> target, ResourceHit[] hits, int remaining)
    {
        var known = target.Select(hit => hit.Hit.ProjectId).ToHashSet(StringComparer.Ordinal);
        target.AddRange(hits.Where(hit => known.Add(hit.Hit.ProjectId)).Take(Math.Max(0, remaining)));
    }

    private static IReadOnlyList<List<ResourceHit>> Stabilize(Bucket bucket, IReadOnlyList<IReadOnlyList<ResourceHit>> incoming)
    {
        // 仅锁定已发布完整页；后台待补刷的临时页和未展示缓冲区仍按双源交替排序。
        // 慢来源可以补进既有卡片，但预取更深数据不能把已确认页挤到下一页。
        if (bucket.Groups.Count > bucket.PinnedGroups) bucket.Groups.RemoveRange(bucket.PinnedGroups, bucket.Groups.Count - bucket.PinnedGroups);
        var identities = bucket.Groups.SelectMany(group => group.Select(hit => (hit, group)))
            .ToDictionary(pair => (pair.hit.Platform, pair.hit.Hit.ProjectType, pair.hit.Hit.ProjectId), pair => pair.group);
        foreach (var group in incoming)
        {
            var candidates = group.Select(hit => identities.GetValueOrDefault((hit.Platform, hit.Hit.ProjectType, hit.Hit.ProjectId)))
                .OfType<List<ResourceHit>>().Distinct().ToList();
            foreach (var hit in group)
            {
                var id = (hit.Platform, hit.Hit.ProjectType, hit.Hit.ProjectId);
                if (identities.ContainsKey(id)) continue;
                var target = candidates.FirstOrDefault(existing => existing.All(other => other.Platform != hit.Platform));
                if (target is null) { target = []; bucket.Groups.Add(target); candidates.Add(target); }
                target.Add(hit); target.Sort((left, right) => left.Platform.CompareTo(right.Platform));
                identities[id] = target;
            }
        }
        return bucket.Groups;
    }

    private sealed record Snapshot(ResourceHit[] Modrinth, ResourceHit[] CurseForge, long ModrinthTotal, long CurseForgeTotal,
        bool ModrinthDone, bool CurseForgeDone, bool Pending);
    private sealed class Bucket
    {
        internal readonly object Sync = new();
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly List<ResourceHit> Modrinth = [], CurseForge = [];
        internal readonly List<List<ResourceHit>> Groups = []; // 仅 Gate 拥有，不由后台补抓访问。
        internal int PinnedGroups;
        internal DateTimeOffset Expires;
        internal LinkedListNode<ResourceSearchRequest>? Node;
        internal int ModrinthOffset, CurseForgeOffset;
        internal long ModrinthTotal, CurseForgeTotal;
        internal bool ModrinthDone, CurseForgeDone, CurseForgeFailed;
        internal Task? CurseForgeTask;
        internal int Count => Modrinth.Count + CurseForge.Count; // 调用者持有 Sync。
        private int _uses;
        private int _readers;
        private bool _retired;
        private bool _cancelled;
        internal void AddUse() { lock (Sync) _uses++; }
        internal void AddReader() { lock (Sync) { _uses++; _readers++; } }
        internal void ReleaseReader()
        {
            lock (Sync) _readers--;
            StopIfRetired();
            Release();
        }
        internal void Release() { lock (Sync) { if (--_uses == 0 && _cancelled) Lifetime.Dispose(); } }
        internal void Retire(bool force = false)
        {
            lock (Sync) _retired = true;
            StopIfRetired(force);
        }
        private void StopIfRetired(bool force = false)
        {
            lock (Sync)
            {
                // LRU 淘汰只断开缓存身份；仍在读取的调用先完成，不因另一个搜索而报失败。
                if (!_retired || _cancelled || !force && _readers > 0) return;
                _cancelled = true; _uses++;
            }
            try { Lifetime.Cancel(); }
            catch (Exception ex) { AppLog.Error(ex, "cancel resource search bucket"); }
            finally { Release(); }
        }
    }
}
