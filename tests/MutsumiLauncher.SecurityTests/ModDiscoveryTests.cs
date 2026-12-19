using MutsumiLauncher.Services;

internal static class ModDiscoveryTests
{
    internal static void Run(Action<string, Action> check)
    {
        var file = new InspectedMod(new LocalMod("fixture.jar", "fixture.jar"), "local", 123, "Fabric");
        ModrinthVersion Version(string hash = "new", string loader = "fabric", string game = "1.20.4", int day = 2,
            string url = "https://example.com/mod.jar") => new()
        {
            Name = "fixture", VersionNumber = "2", DatePublished = new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero),
            VersionType = "beta", Loaders = [loader], GameVersions = [game],
            Files = [new() { Filename = "mod.jar", Url = url, Primary = true, Hashes = new() { Sha1 = hash } }],
        };
        check("更新发现拒绝不兼容游戏版本与加载器", () =>
        {
            Assert(ModUpdateDiscovery.Merge([(file, Version(game: "1.21")), (file, Version(loader: "forge"))], "1.20.4", "fabric").Count == 0);
        });
        check("更新发现保留测试版且同文件只统计一次", () =>
        {
            var result = ModUpdateDiscovery.Merge([(file, Version(day: 2)), (file, Version(day: 3))], "1.20.4", "fabric");
            Assert(result.Count == 1 && result[0].Version.DatePublished.Day == 3 && result[0].Version.VersionType == "beta");
        });
        check("更新发现跳过本地已有哈希", () =>
            Assert(ModUpdateDiscovery.Merge([(file, Version(hash: "LOCAL"))], "1.20.4", "fabric").Count == 0));
        check("换源只合并相同哈希而非同名文件", () =>
        {
            var result = ModUpdateDiscovery.Merge([(file, Version(url: "https://a.example/mod.jar")),
                (file, Version(url: "https://b.example/mod.jar")),
                (file, Version(hash: "different", day: 1, url: "https://c.example/mod.jar"))], "1.20.4", "fabric");
            Assert(result.Single().AlternateUrls.Count == 2 && !result[0].AlternateUrls.Any(url => url.Contains("c.example")));
        });
        check("缺少哈希不合并不可信换源", () =>
            Assert(ModUpdateDiscovery.Merge([(file, Version(hash: ""))], "1.20.4", "fabric").Single().AlternateUrls.Count == 0));
        check("按本地元数据加载器匹配并标准化 NeoForge", () =>
            Assert(ModUpdateDiscovery.Merge([(file with { Loader = "Neo Forge" }, Version(loader: "neoforge"))], "1.20.4", "forge").Count == 1));
        check("单个平台失败仍返回另一平台的更新", () =>
        {
            var catalog = new Catalog { Versions = new(StringComparer.OrdinalIgnoreCase) { ["local"] = Version() }, FailCurseForge = true };
            var service = new ModUpdateDiscovery(catalog, (_, _) => file);
            var result = service.FindAsync([file.File], "1.20.4", "fabric").GetAwaiter().GetResult();
            Assert(result.Updates.Count == 1 && result.FailedSources.SequenceEqual(["CurseForge"]));
        });
        check("相同 SHA1 的多个本地文件均保留更新", () =>
        {
            var catalog = new Catalog { Versions = new(StringComparer.OrdinalIgnoreCase) { ["local"] = Version() } };
            var service = new ModUpdateDiscovery(catalog, (local, _) => file with { File = local });
            var result = service.FindAsync([file.File, new("other.jar.disabled", "other.jar.disabled")], "1.20.4", "fabric").GetAwaiter().GetResult();
            Assert(result.Updates.Count == 2 && result.Matched == 2 && catalog.QueryCount == 1);
        });
        check("更新发现预取消不扫描文件或访问接口", () =>
        {
            var scanned = 0;
            var catalog = new Catalog();
            var service = new ModUpdateDiscovery(catalog, (_, _) => { scanned++; return file; });
            try { service.FindAsync([file.File], "1.20.4", "fabric", new(true)).GetAwaiter().GetResult(); throw new Exception("未取消"); }
            catch (OperationCanceledException) { Assert(scanned == 0 && catalog.Calls == 0); }
        });
        check("更新发现执行中取消传播给两个来源", () =>
        {
            using var cancellation = new CancellationTokenSource();
            var catalog = new Catalog { Block = true };
            var service = new ModUpdateDiscovery(catalog, (_, _) => file);
            var pending = service.FindAsync([file.File], "1.20.4", "fabric", cancellation.Token);
            if (!catalog.Started.Task.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException();
            cancellation.Cancel();
            try { pending.GetAwaiter().GetResult(); throw new Exception("未取消"); }
            catch (OperationCanceledException) { Assert(catalog.ObservedToken == cancellation.Token); }
        });
        check("CurseForge 按时间和 ID 筛选并排除不兼容版本", () =>
        {
            CurseForgeFile Cf(int id, string game, int day) => new(id, "mod.jar", "fixture", "https://example.com/mod.jar", "new", 1,
                "release", new(2026, 1, day, 0, 0, 0, TimeSpan.Zero), [game], ["fabric"], []);
            var catalog = new Catalog
            {
                Matches = [new(1, 10, "fixture.jar", "fixture", 123)],
                Files = new() { [10] = Cf(10, "1.20.4", 1) },
                Projects = new() { [1] = [Cf(11, "1.20.4", 1), Cf(12, "1.21", 3), Cf(9, "1.20.4", 1)] },
            };
            var result = new ModUpdateDiscovery(catalog, (_, _) => file).FindAsync([file.File], "1.20.4", "fabric").GetAwaiter().GetResult();
            Assert(result.Updates.Single().Version.Id == "11");
        });
        check("CurseForge 超过100项分批查询且不截断后续文件", () =>
        {
            var catalog = new Catalog
            {
                Matches = Enumerable.Range(1, 205).Select(id => new CurseForgeFingerprintMatch(id, id, "fixture.jar", "fixture", 123)).ToArray(),
                Projects = Enumerable.Range(1, 205).ToDictionary(id => id, _ => new List<CurseForgeFile>()),
            };
            var result = new ModUpdateDiscovery(catalog, (_, _) => file).FindAsync([file.File], "1.20.4", "fabric").GetAwaiter().GetResult();
            Assert(result.FailedSources.Count == 0 && catalog.ProjectBatches.SequenceEqual([100, 100, 5])
                && catalog.FileBatches.SequenceEqual([100, 100, 5]));
        });
        check("本地哈希预取消在访问路径前生效", () =>
        {
            var token = new CancellationToken(true);
            var cancelled = 0;
            try { FileIntegrity.Sha1Of("does-not-exist.jar", token); }
            catch (OperationCanceledException) { cancelled++; }
            try { CurseForgeClient.ComputeFingerprint("does-not-exist.jar", token); }
            catch (OperationCanceledException) { cancelled++; }
            try { ModFileInspection.HashOf("does-not-exist.jar", token); }
            catch (OperationCanceledException) { cancelled++; }
            Assert(cancelled == 3);
        });
    }

    private sealed class Catalog : IModUpdateCatalog
    {
        internal Dictionary<string, ModrinthVersion> Versions = [];
        internal IReadOnlyList<CurseForgeFingerprintMatch> Matches = [];
        internal Dictionary<int, List<CurseForgeFile>> Projects = [];
        internal Dictionary<int, CurseForgeFile> Files = [];
        internal bool FailCurseForge;
        internal bool Block;
        internal int QueryCount;
        internal int Calls;
        internal List<int> ProjectBatches = [];
        internal List<int> FileBatches = [];
        internal CancellationToken ObservedToken;
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<Dictionary<string, ModrinthVersion>> ModrinthAsync(IReadOnlyList<(string Hash, IReadOnlyList<string> Loaders, string? GameVersion)> files, CancellationToken token)
        {
            Calls++; QueryCount = files.Count; ObservedToken = token; Started.TrySetResult();
            if (Block) await Task.Delay(Timeout.Infinite, token);
            return Versions;
        }
        public async Task<IReadOnlyList<CurseForgeFingerprintMatch>> MatchAsync(IReadOnlyList<uint> fingerprints, CancellationToken token)
        {
            if (Block) await Task.Delay(Timeout.Infinite, token);
            if (FailCurseForge) throw new InvalidOperationException("fixture source unavailable");
            return Matches;
        }
        public Task<Dictionary<int, List<CurseForgeFile>>> ProjectsAsync(IReadOnlyCollection<int> ids, CancellationToken token)
        {
            ProjectBatches.Add(ids.Count);
            return Task.FromResult(Projects.Where(pair => ids.Contains(pair.Key)).ToDictionary());
        }
        public Task<Dictionary<int, CurseForgeFile>> FilesAsync(IReadOnlyCollection<int> ids, CancellationToken token)
        {
            FileBatches.Add(ids.Count);
            return Task.FromResult(Files.Where(pair => ids.Contains(pair.Key)).ToDictionary());
        }
    }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("更新发现断言失败"); }
}
