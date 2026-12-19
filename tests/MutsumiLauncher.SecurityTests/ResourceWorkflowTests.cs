using MutsumiLauncher.Services;

internal static class ResourceWorkflowTests
{
    internal static void Run(Action<string, Action> check)
    {
        check("搜索身份包含全部筛选条件而不只页码", () =>
        {
            var request = new ResourceSearchRequest(null, "fixture", "mod", "1.20.4", "fabric", null, ResourceSort.Downloads);
            Assert(request == request with { Query = "fixture" });
            Assert(request != request with { Query = "other" } && request != request with { ProjectType = "modpack" }
                && request != request with { GameVersion = "1.21" } && request != request with { Loader = "forge" }
                && request != request with { Category = "library" } && request != request with { Sort = ResourceSort.Updated }
                && request != request with { Platform = ResourcePlatform.CurseForge });
        });
        check("资源详情同时读取项目与版本且保留固定请求身份", () =>
        {
            var request = new ResourceDetailRequest(ResourcePlatform.Modrinth, "fixture", "mod");
            var project = new TaskCompletionSource<ModrinthProject?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var versions = new TaskCompletionSource<IReadOnlyList<ModrinthVersion>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = 0;
            var service = new ResourceDetails((input, _) => { Assert(input == request); started++; return project.Task; },
                (input, _) => { Assert(input == request); started++; return versions.Task; });
            var pending = service.LoadAsync(request, default);
            Assert(started == 2 && !pending.IsCompleted);
            versions.SetResult([new() { Id = "version-fixture" }]);
            project.SetResult(new() { Id = "fixture" });
            var result = pending.GetAwaiter().GetResult();
            Assert(result.Project!.Id == "fixture" && result.Versions.Single().Id == "version-fixture");
        });
        check("资源详情即使接口忽略取消也拒绝返回过期结果", () =>
        {
            using var cancellation = new CancellationTokenSource();
            var project = new TaskCompletionSource<ModrinthProject?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = new ResourceDetails((_, _) => project.Task, (_, _) => Task.FromResult<IReadOnlyList<ModrinthVersion>>([]));
            var pending = service.LoadAsync(new(ResourcePlatform.Modrinth, "fixture", "mod"), cancellation.Token);
            cancellation.Cancel();
            project.SetResult(new());
            try { pending.GetAwaiter().GetResult(); throw new Exception("未取消"); }
            catch (OperationCanceledException) { }
        });
        check("资源详情预取消不调用接口", () =>
        {
            var calls = 0;
            var service = new ResourceDetails((_, _) => { calls++; return Task.FromResult<ModrinthProject?>(null); });
            try { service.LoadAsync(new(ResourcePlatform.Modrinth, "fixture", "mod"), new(true)).GetAwaiter().GetResult(); throw new Exception("未取消"); }
            catch (OperationCanceledException) { Assert(calls == 0); }
        });
        check("资源安装快照与原始可变模型隔离", () =>
        {
            var file = new ModrinthFile { Url = "https://example.com/one", Filename = "one.jar", Size = 12, Hashes = new() { Sha1 = "hash-one" } };
            var request = ResourceInstallRequest.Capture("fixture", file, "fixture-directory", "chosen.jar", false);
            file.Url = "https://example.com/two"; file.Hashes.Sha1 = "hash-two";
            var copy = request.ToFile(); copy.Hashes!.Sha1 = "mutated-copy";
            Assert(request.Url.EndsWith("one") && request.Sha1 == "hash-one" && request.FileName == "chosen.jar" && request.ToFile().Hashes!.Sha1 == "hash-one");
        });
        check("资源安装拒绝越界目标名", () =>
        {
            try { ResourceInstallRequest.Capture("fixture", new(), "fixture", "../escape.jar", false); throw new Exception("未拒绝"); }
            catch (System.IO.InvalidDataException) { }
        });
        check("资源下载完成后按需导入整合包", () =>
        {
            var imports = 0;
            var published = 0;
            void Installed(string instance) { Assert(instance == "installed-fixture"); published++; }
            var service = new ResourceInstallation((_, _, _, _, _) => Task.FromResult("downloaded-fixture"),
                (path, _, _) => { Assert(path == "downloaded-fixture"); imports++; return Task.FromResult("installed-fixture"); });
            var task = DownloadCenter.Begin("fixture-install");
            var request = ResourceInstallRequest.Capture("fixture", new(), "directory", "pack.zip", true);
            ResourceInstallation.InstanceInstalled += Installed;
            try
            {
                var result = service.RunAsync(task, request).GetAwaiter().GetResult();
                Assert(result.Succeeded && result.Instance == "installed-fixture" && imports == 1 && published == 1 && task.State == DownloadTaskState.Succeeded);
            }
            finally { ResourceInstallation.InstanceInstalled -= Installed; DownloadCenter.Tasks.Remove(task); }
        });
        check("资源安装失败不误报成功且重试使用固定目标", () =>
        {
            var attempts = 0;
            var service = new ResourceInstallation((file, directory, name, _, _) =>
            {
                Assert(directory == "fixture-directory" && name == "chosen.jar" && file.Url == "https://example.com/one");
                if (++attempts == 1) throw new System.IO.IOException("fixture failure");
                return Task.FromResult("downloaded");
            });
            var task = DownloadCenter.Begin("fixture-retry");
            var request = ResourceInstallRequest.Capture("fixture", new() { Url = "https://example.com/one" }, "fixture-directory", "chosen.jar", false);
            var result = service.RunAsync(task, request).GetAwaiter().GetResult();
            Assert(!result.Succeeded && task.State == DownloadTaskState.Failed && task.RetryAction is not null);
            DownloadCenter.RetryAsync(task).GetAwaiter().GetResult();
            var retry = DownloadCenter.Tasks.First(t => t.Title == "安装 fixture");
            Assert(attempts == 2 && retry.State == DownloadTaskState.Succeeded);
            DownloadCenter.Tasks.Remove(retry); DownloadCenter.Tasks.Remove(task);
        });
        check("资源安装预取消不触发下载或导入", () =>
        {
            var downloads = 0;
            var service = new ResourceInstallation((_, _, _, _, _) => { downloads++; return Task.FromResult("bad"); });
            var task = DownloadCenter.Begin("fixture-cancel");
            DownloadCenter.Cancel(task);
            var result = service.RunAsync(task, ResourceInstallRequest.Capture("fixture", new(), "directory", "file.jar", false)).GetAwaiter().GetResult();
            Assert(result.Cancelled && downloads == 0 && task.State == DownloadTaskState.Cancelled);
            DownloadCenter.Tasks.Remove(task);
        });
        check("依赖筛选去重排除加载器且限制数量", () =>
        {
            var version = new ModrinthVersion { Dependencies =
                [new() { ProjectId = "fabric-api" }, new() { ProjectId = "optional", DependencyType = "optional" },
                 new() { ProjectId = "one" }, new() { ProjectId = "ONE" }, new() { ProjectId = "" }] };
            Assert(ResourceDependencies.RequiredIds(version).SequenceEqual(["one"]));
            version.Dependencies = Enumerable.Range(0, 20).Select(i => new ModrinthDependency { ProjectId = "fixture" + i }).ToList();
            Assert(ResourceDependencies.RequiredIds(version).Count == 6);
        });
        check("依赖接口临时失败不污染后续查询", () =>
        {
            var calls = 0;
            var service = new ResourceDependencies((_, _, _) =>
            {
                if (++calls == 1) throw new System.IO.IOException("fixture temporary");
                return Task.FromResult<IReadOnlyList<ModrinthVersion>>([new() { GameVersions = ["1.21"] }]);
            });
            Assert(service.CoversAsync(ResourcePlatform.Modrinth, "fixture", ["1.20.4"], default).GetAwaiter().GetResult());
            Assert(!service.CoversAsync(ResourcePlatform.Modrinth, "fixture", ["1.20.4"], default).GetAwaiter().GetResult());
            Assert(service.CoversAsync(ResourcePlatform.Modrinth, "fixture", ["1.21"], default).GetAwaiter().GetResult() && calls == 2);
        });
        check("依赖查询取消传播而非写入未知缓存", () =>
        {
            var calls = 0;
            var service = new ResourceDependencies((_, _, _) => { calls++; return Task.FromResult<IReadOnlyList<ModrinthVersion>>([]); });
            try { service.CoversAsync(ResourcePlatform.Modrinth, "fixture", ["1.20.4"], new(true)).GetAwaiter().GetResult(); throw new Exception("未取消"); }
            catch (OperationCanceledException) { Assert(calls == 0); }
        });
    }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("资源工作流断言失败"); }
}
