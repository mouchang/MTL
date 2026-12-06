using System.Collections.Concurrent;
using MutsumiLauncher.Services;

internal static class ResourceSearchTests
{
    private sealed record Call(ResourcePlatform Platform, ResourceSearchRequest Request, int Offset, int Limit, CancellationToken Token);
    private sealed class Backend(Func<Call, Task<ResourceSourcePage>> search) : IResourceSearchBackend
    {
        internal readonly ConcurrentQueue<Call> Calls = new();
        public Task<ResourceSourcePage> SearchAsync(ResourcePlatform platform, ResourceSearchRequest request, int offset, int limit, CancellationToken token)
        {
            var call = new Call(platform, request, offset, limit, token); Calls.Enqueue(call); return search(call);
        }
    }
    internal static void Run(Action<string, Action> check)
    {
        var request = new ResourceSearchRequest(null, "fixture", "mod", "1.20.4", "fabric", "library", ResourceSort.Downloads);
        var grouping = new ResourceResultGrouping(_ => null);
        ResourceSearchOptions Options() => new() { FirstWait = TimeSpan.FromMilliseconds(20), NextWait = TimeSpan.FromMilliseconds(20), FillTimeout = TimeSpan.FromSeconds(2) };
        ResourceSearch Service(Backend backend, ResourceSearchOptions? options = null, Func<DateTimeOffset>? clock = null, Func<string, string?>? translate = null)
            => new(backend, grouping, options ?? Options(), clock, translate ?? (_ => null));
        ResourceHit Hit(ResourcePlatform platform, string id, string? title = null, long downloads = 1) => new(new()
        {
            ProjectId = id, Title = title ?? id, Slug = id, ProjectType = "mod", Downloads = downloads, Categories = ["fixture"],
        }, platform, DateTimeOffset.UnixEpoch.AddDays(downloads));
        ResourceSourcePage Page(Call call, int count = 120) => new(Enumerable.Range(call.Offset, Math.Max(0, Math.Min(call.Limit, count - call.Offset)))
            .Select(i => Hit(call.Platform, call.Platform + "-" + i, downloads: count - i)).ToArray(), count);
        Task<ResourceSourcePage> Ready(ResourceSourcePage page) => Task.FromResult(page);
        check("搜索预取消及非法分页不访问接口", () =>
        {
            var backend = new Backend(call => Ready(Page(call))); using var search = Service(backend);
            Cancelled(() => search.SearchAsync(request, 0, 20, new(true)).GetAwaiter().GetResult());
            foreach (var (page, size) in new[] { (-1, 20), (0, 0), (0, 101), (int.MaxValue, 20) })
                Reject<ArgumentOutOfRangeException>(() => search.SearchAsync(request, page, size, default).GetAwaiter().GetResult());
            Assert(backend.Calls.IsEmpty);
        });
        check("搜索单源传递全部条件及offset并隔离返回模型", () =>
        {
            var source = Hit(ResourcePlatform.CurseForge, "one");
            var backend = new Backend(call => { Assert(call.Request.Category == "library" && call.Request.Sort == ResourceSort.Updated && call.Offset == 60 && call.Limit == 20); return Ready(new([source], 101)); });
            using var search = Service(backend);
            var result = search.SearchAsync(request with { Platform = ResourcePlatform.CurseForge, Sort = ResourceSort.Updated }, 3, 20, default).GetAwaiter().GetResult();
            source.Hit.Categories.Clear(); Assert(result.PageCount == 6 && result.CurseForgeTotal == 101 && result.ModrinthTotal == 0 && result.Hits[0].Hit.Categories.Count == 1);
        });
        check("搜索双源按固定块拉取交替展示且复用缓存", () =>
        {
            var backend = new Backend(call => Ready(Page(call))); using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1) });
            var result = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            Assert(result.Hits.Count == 20 && result.Hits.Take(4).Select(hit => hit.Platform).SequenceEqual([ResourcePlatform.Modrinth, ResourcePlatform.CurseForge, ResourcePlatform.Modrinth, ResourcePlatform.CurseForge]));
            Assert(backend.Calls.Count == 2 && backend.Calls.Any(call => call.Platform == ResourcePlatform.Modrinth && call.Limit == 40)
                && backend.Calls.Any(call => call.Platform == ResourcePlatform.CurseForge && call.Limit == 20));
            search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult(); Assert(backend.Calls.Count == 2);
        });
        check("搜索相关度保留接口顺序且更新时间分别排序", () =>
        {
            foreach (var sort in new[] { ResourceSort.Relevance, ResourceSort.Updated, ResourceSort.Downloads })
            {
                var backend = new Backend(call => { Assert(call.Request.Sort == sort); return Ready(new([Hit(call.Platform, call.Platform + "low", downloads: 1), Hit(call.Platform, call.Platform + "high", downloads: 20)], 2)); });
                using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1) });
                var hits = search.SearchAsync(request with { Sort = sort }, 0, 20, default).GetAwaiter().GetResult().Hits;
                Assert(hits[0].Hit.ProjectId.EndsWith(sort == ResourceSort.Relevance ? "low" : "high") && hits[1].Platform == ResourcePlatform.CurseForge);
            }
        });
        check("搜索缓存身份使用结构化筛选且页大小不改变源offset", () =>
        {
            var backend = new Backend(call => Ready(Page(call))); using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1) });
            foreach (var input in new[] { request, request with { GameVersion = "1.21" }, request with { Loader = "forge" }, request with { Category = "other" },
                request with { Sort = ResourceSort.Updated }, request with { ProjectType = "shader" } })
                search.SearchAsync(input, 0, 20, default).GetAwaiter().GetResult();
            Assert(backend.Calls.Count == 12);
            search.SearchAsync(request, 1, 30, default).GetAwaiter().GetResult();
            var calls = backend.Calls.Where(call => call.Request == request && call.Platform == ResourcePlatform.CurseForge).ToArray();
            Assert(calls.Select(call => call.Offset).SequenceEqual([0, 20, 40]) && calls.All(call => call.Limit == 20));
        });
        check("搜索慢CF返回pending后补刷复用同一请求", () =>
        {
            var completion = new TaskCompletionSource<ResourceSourcePage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new Backend(call => call.Platform == ResourcePlatform.CurseForge ? completion.Task : Ready(Page(call)));
            using var search = Service(backend);
            var first = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            Assert(first.CurseForgePending && first.Hits.All(hit => hit.Platform == ResourcePlatform.Modrinth));
            var current = search.SearchAsync(request, 0, 20, default); completion.SetResult(new([Hit(ResourcePlatform.CurseForge, "late")], 1));
            var result = current.GetAwaiter().GetResult(); Assert(result.Hits.Any(hit => hit.Hit.ProjectId == "late") && backend.Calls.Count(call => call.Platform == ResourcePlatform.CurseForge) == 1);
        });
        check("搜索一个调用取消不取消共享CF补抓", () =>
        {
            var completion = new TaskCompletionSource<ResourceSourcePage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new Backend(call => call.Platform == ResourcePlatform.CurseForge ? completion.Task : Ready(Page(call)));
            using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1) }); using var cancellation = new CancellationTokenSource();
            var pending = search.SearchAsync(request, 0, 20, cancellation.Token);
            Until(() => backend.Calls.Any(call => call.Platform == ResourcePlatform.CurseForge)); cancellation.Cancel();
            Cancelled(() => pending.GetAwaiter().GetResult()); Assert(!backend.Calls.Single(call => call.Platform == ResourcePlatform.CurseForge).Token.IsCancellationRequested);
            completion.SetResult(new([Hit(ResourcePlatform.CurseForge, "shared")], 1));
            Assert(search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult().Hits.Any(hit => hit.Hit.ProjectId == "shared"));
        });
        check("搜索等待分页互斥时取消不干扰占有者", () =>
        {
            var completion = new TaskCompletionSource<ResourceSourcePage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new Backend(call => call.Platform == ResourcePlatform.Modrinth ? completion.Task : Ready(new([], 0)));
            using var search = Service(backend); var first = search.SearchAsync(request, 0, 20, default);
            using var cancellation = new CancellationTokenSource(); var waiting = search.SearchAsync(request, 1, 20, cancellation.Token);
            cancellation.Cancel(); Cancelled(() => waiting.GetAwaiter().GetResult()); completion.SetResult(new([], 0));
            Assert(first.GetAwaiter().GetResult().Hits.Count == 0 && backend.Calls.Count == 2);
        });
        check("搜索LRU只淘汰最旧并取消无人读取的后台请求", () =>
        {
            var completion = new TaskCompletionSource<ResourceSourcePage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new Backend(call => call.Platform == ResourcePlatform.CurseForge && call.Request.Query == "old" ? completion.Task : Ready(new([], 0)));
            using var search = Service(backend, Options() with { Capacity = 2 });
            search.SearchAsync(request with { Query = "old" }, 0, 20, default).GetAwaiter().GetResult();
            search.SearchAsync(request with { Query = "keep" }, 0, 20, default).GetAwaiter().GetResult();
            search.SearchAsync(request with { Query = "new" }, 0, 20, default).GetAwaiter().GetResult();
            Assert(backend.Calls.Single(call => call.Request.Query == "old" && call.Platform == ResourcePlatform.CurseForge).Token.IsCancellationRequested);
            var before = backend.Calls.Count; search.SearchAsync(request with { Query = "keep" }, 0, 20, default).GetAwaiter().GetResult(); Assert(backend.Calls.Count == before);
            completion.SetResult(new([Hit(ResourcePlatform.CurseForge, "stale")], 1));
        });
        check("搜索LRU淘汰不取消仍在等待的可见调用", () =>
        {
            var completion = new TaskCompletionSource<ResourceSourcePage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new Backend(call => call.Request.Query == "old" && call.Platform == ResourcePlatform.Modrinth ? completion.Task : Ready(new([], 0)));
            using var search = Service(backend, Options() with { Capacity = 1 });
            var pending = search.SearchAsync(request with { Query = "old" }, 0, 20, default);
            search.SearchAsync(request with { Query = "new" }, 0, 20, default).GetAwaiter().GetResult();
            Assert(!backend.Calls.First().Token.IsCancellationRequested); completion.SetResult(new([Hit(ResourcePlatform.Modrinth, "old-result")], 1));
            Assert(pending.GetAwaiter().GetResult().Hits.Single().Hit.ProjectId == "old-result");
        });
        check("搜索过期重新拉取而不是永久缓存", () =>
        {
            var now = DateTimeOffset.UtcNow; var backend = new Backend(_ => Ready(new([], 0))); using var search = Service(backend, clock: () => now);
            search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult(); var count = backend.Calls.Count;
            now += TimeSpan.FromMinutes(11); search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult(); Assert(backend.Calls.Count == count * 2);
        });
        check("搜索临时失败不永久结束CF且失败不跳过offset", () =>
        {
            var attempts = 0; var backend = new Backend(call => call.Platform == ResourcePlatform.CurseForge && Interlocked.Increment(ref attempts) == 1
                ? throw new System.IO.IOException("fixture") : Ready(Page(call, 5)));
            using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1) });
            search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            var result = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            Assert(result.Hits.Any(hit => hit.Platform == ResourcePlatform.CurseForge) && backend.Calls.Where(call => call.Platform == ResourcePlatform.CurseForge).All(call => call.Offset == 0));
        });
        check("搜索MD临时失败保留CF并可从原offset补齐", () =>
        {
            var attempts = 0; var backend = new Backend(call => call.Platform == ResourcePlatform.Modrinth && Interlocked.Increment(ref attempts) == 1
                ? throw new System.IO.IOException("fixture") : Ready(Page(call, 3)));
            using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1) });
            var first = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult(); Assert(first.Hits.All(hit => hit.Platform == ResourcePlatform.CurseForge));
            var next = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            Assert(next.Hits.Any(hit => hit.Platform == ResourcePlatform.Modrinth) && backend.Calls.Where(call => call.Platform == ResourcePlatform.Modrinth).All(call => call.Offset == 0));
        });
        check("搜索被取消的MD迟到结果不发布且不推进offset", () =>
        {
            var completion = new TaskCompletionSource<ResourceSourcePage>(); var attempts = 0;
            var backend = new Backend(call => call.Platform == ResourcePlatform.Modrinth && Interlocked.Increment(ref attempts) == 1 ? completion.Task : Ready(Page(call, 2)));
            using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1) }); using var cancellation = new CancellationTokenSource();
            var pending = search.SearchAsync(request, 0, 20, cancellation.Token); cancellation.Cancel(); Cancelled(() => pending.GetAwaiter().GetResult());
            completion.SetResult(new([Hit(ResourcePlatform.Modrinth, "late-md")], 1));
            var next = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            Assert(next.Hits.All(hit => hit.Hit.ProjectId != "late-md") && backend.Calls.Where(call => call.Platform == ResourcePlatform.Modrinth).All(call => call.Offset == 0));
        });
        check("搜索CF超时忽略迟到结果且可重试原offset", () =>
        {
            var completion = new TaskCompletionSource<ResourceSourcePage>(TaskCreationOptions.RunContinuationsAsynchronously); var attempts = 0;
            var backend = new Backend(call => call.Platform == ResourcePlatform.CurseForge && Interlocked.Increment(ref attempts) == 1 ? completion.Task : Ready(Page(call, 2)));
            using var search = Service(backend, Options() with { FillTimeout = TimeSpan.FromMilliseconds(30), FirstWait = TimeSpan.FromSeconds(1) });
            search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            Assert(backend.Calls.Single(call => call.Platform == ResourcePlatform.CurseForge).Token.IsCancellationRequested);
            var result = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult(); completion.SetResult(new([Hit(ResourcePlatform.CurseForge, "too-late")], 1));
            Assert(result.Hits.All(hit => hit.Hit.ProjectId != "too-late") && result.Hits.Any(hit => hit.Platform == ResourcePlatform.CurseForge));
        });
        check("搜索后台快照隔离接口及调用方修改", () =>
        {
            var md = Hit(ResourcePlatform.Modrinth, "original"); var backend = new Backend(call => Ready(call.Platform == ResourcePlatform.Modrinth ? new([md], 1) : new([], 0)));
            using var search = Service(backend); var first = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            md.Hit.Title = "backend"; first.Hits[0].Hit.Categories.Clear(); first.Hits[0].Hit.Title = "caller";
            var second = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult(); Assert(second.Hits[0].Hit.Title == "original" && second.Hits[0].Hit.Categories.Count == 1);
        });
        check("搜索翻页耗尽页数按分组计算且同项目双源不拆页", () =>
        {
            var backend = new Backend(call => Ready(new(Enumerable.Range(0, 3).Select(i => Hit(call.Platform, call.Platform + "-" + i, "same " + i)).ToArray(), 3)));
            using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1) });
            var first = search.SearchAsync(request, 0, 2, default).GetAwaiter().GetResult(); var second = search.SearchAsync(request, 1, 2, default).GetAwaiter().GetResult();
            Assert(first.Hits.Count == 4 && second.Hits.Count == 2 && first.PageCount == 2 && grouping.Group(first.Hits).Count == 2);
        });
        check("搜索完整页之后预取深页不移动已展示卡片的页边界", () =>
        {
            var backend = new Backend(call => Ready(Page(call) with { Hits = Page(call).Hits.Select(hit =>
                { if (call.Offset > 0) hit.Hit.Downloads = 9999; return hit; }).ToArray() }));
            using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1), NextWait = TimeSpan.FromSeconds(1) });
            var first = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            search.SearchAsync(request, 3, 20, default).GetAwaiter().GetResult();
            var again = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            Assert(first.Hits.Select(hit => hit.Hit.ProjectId).SequenceEqual(again.Hits.Select(hit => hit.Hit.ProjectId)));
        });
        check("搜索总容量与页数严格封顶且处理极大total不溢出", () =>
        {
            var backend = new Backend(call => Ready(Page(call) with { Total = long.MaxValue })); using var search = Service(backend, Options() with { MaxItems = 50, MaxPages = 3, FirstWait = TimeSpan.FromSeconds(1) });
            var result = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult();
            Assert(result.Total == long.MaxValue && result.PageCount == 1 && result.Hits.Count <= 20);
            Assert(search.SearchAsync(request, 10, 20, default).GetAwaiter().GetResult().Hits.Count == 0);
        });
        check("搜索重复项目不增长展示但offset按接口响应推进", () =>
        {
            var backend = new Backend(call => Ready(new(Enumerable.Range(0, call.Limit).Select(_ => Hit(call.Platform, call.Platform + "duplicate")).ToArray(), 1000)));
            using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1) });
            var result = search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult(); Assert(result.Hits.Count == 2);
            Assert(backend.Calls.Count == 24 && backend.Calls.Where(call => call.Platform == ResourcePlatform.CurseForge).Select(call => call.Offset).SequenceEqual(Enumerable.Range(0, 12).Select(i => i * 20)));
        });
        check("搜索中文翻译规范化及空结果回退身份用于后续页", () =>
        {
            var backend = new Backend(call => Ready(call.Request.Query == "longest token" ? new([], 0) : Page(call)));
            using var search = Service(backend, Options() with { FirstWait = TimeSpan.FromSeconds(1) }, translate: _ => "Longest: TOKEN");
            search.SearchAsync(request with { Query = "中文" }, 0, 20, default).GetAwaiter().GetResult(); var before = backend.Calls.Count;
            search.SearchAsync(request with { Query = "中文" }, 1, 20, default).GetAwaiter().GetResult();
            Assert(backend.Calls.Take(2).All(call => call.Request.Query == "longest token") && backend.Calls.Skip(before).All(call => call.Request.Query == "longest"));
        });
        check("搜索原查询CF尚未完成时不提前关键词回退", () =>
        {
            var completion = new TaskCompletionSource<ResourceSourcePage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new Backend(call => call.Platform == ResourcePlatform.CurseForge ? completion.Task : Ready(new([], 0)));
            using var search = Service(backend); var result = search.SearchAsync(request with { Query = "longest token" }, 0, 20, default).GetAwaiter().GetResult();
            Assert(result.CurseForgePending && backend.Calls.All(call => call.Request.Query == "longest token")); completion.SetResult(new([], 0));
        });
        check("搜索释放取消后台与可见调用且拒绝新请求", () =>
        {
            var completion = new TaskCompletionSource<ResourceSourcePage>(); var backend = new Backend(_ => completion.Task); var search = Service(backend);
            var pending = search.SearchAsync(request, 0, 20, default); search.Dispose(); Cancelled(() => pending.GetAwaiter().GetResult());
            Reject<ObjectDisposedException>(() => search.SearchAsync(request, 0, 20, default).GetAwaiter().GetResult()); completion.SetResult(new([], 0));
        });
        check("搜索并发补抓和反复读取不枚举正在追加的列表", () =>
        {
            var backend = new Backend(async call => { await Task.Yield(); return Page(call, 200); }); using var search = Service(backend, Options() with { FirstWait = TimeSpan.Zero, NextWait = TimeSpan.Zero });
            var calls = Enumerable.Range(0, 60).Select(i => search.SearchAsync(request, i % 4, 20, default)).ToArray();
            Task.WhenAll(calls).GetAwaiter().GetResult(); Assert(calls.All(task => task.Result.Hits.All(hit => hit.Hit.Categories.Single() == "fixture")));
        });
        check("归并标题分词slug及百科匹配保留双源顺序", () =>
        {
            var hits = new[] { Hit(ResourcePlatform.CurseForge, "skin-layers-3d", "Skin Layers 3D"), Hit(ResourcePlatform.Modrinth, "3dskinlayers", "3D Skin Layers") };
            Assert(grouping.Group(hits).Single().Select(hit => hit.Platform).SequenceEqual([ResourcePlatform.Modrinth, ResourcePlatform.CurseForge]));
            var indexed = new ResourceResultGrouping(_ => "same"); Assert(indexed.Group([Hit(ResourcePlatform.Modrinth, "one"), Hit(ResourcePlatform.CurseForge, "two")]).Count == 1);
        });
        check("归并不吞掉同源同名不同项目且不跨资源类型", () =>
        {
            var a = Hit(ResourcePlatform.Modrinth, "one", "same"); var b = Hit(ResourcePlatform.Modrinth, "two", "same");
            var c = Hit(ResourcePlatform.CurseForge, "three", "same"); var d = Hit(ResourcePlatform.CurseForge, "four", "same"); d.Hit.ProjectType = "shader";
            var groups = grouping.Group([a, b, c, d, a]); Assert(groups.Count == 3 && groups.Sum(group => group.Count) == 4 && groups.All(group => group.Count <= 2));
        });
    }
    private static void Until(Func<bool> predicate) { if (!SpinWait.SpinUntil(predicate, TimeSpan.FromSeconds(3))) throw new TimeoutException(); }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("资源搜索断言失败"); }
    private static void Cancelled(Action action) => Reject<OperationCanceledException>(action);
    private static void Reject<T>(Action action) where T : Exception { try { action(); } catch (T) { return; } throw new Exception("未拒绝 " + typeof(T).Name); }
}
