using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class PackImportTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Test(string name, Func<Task> action) => check(name, () => action().GetAwaiter().GetResult());
        foreach (var manifest in new[]
        {
            "{\"dependencies\":{\"minecraft\":\"1.21\"},\"files\":{}}",
            "{\"dependencies\":{\"minecraft\":\"../bad\"},\"files\":[]}",
            "{\"dependencies\":{\"minecraft\":\"1.21\",\"fabric-loader\":\"1\",\"forge\":\"2\"},\"files\":[]}",
            "{\"dependencies\":{\"minecraft\":\"1.21\",\"quilt-loader\":\"1\"},\"files\":[]}",
            "{\"dependencies\":{\"minecraft\":\"1.21\"},\"files\":[{\"path\":\"mods/a.jar\",\"fileSize\":\"bad\"}]}",
        }) Test("整包预检拒绝无效MR计划 " + manifest, async () =>
        {
            using var archive = Archive(("modrinth.index.json", manifest));
            await Reject<InvalidDataException>(() => PackImportPlan.ReadAsync(archive, "fixture.mrpack", default));
        });
        Test("整包MR计划固定双源地址并跳过客户端不支持文件", async () =>
        {
            using var archive = Archive(("modrinth.index.json", Mr([FileEntry("mods/a.jar"), FileEntry("mods/server.jar", "unsupported")])));
            var plan = await PackImportPlan.ReadAsync(archive, "fixture.mrpack", default);
            Assert(plan.Downloads.Count == 1 && plan.Downloads[0].Urls.Length == 2 && plan.Minecraft == "1.21" && plan.Overrides.SequenceEqual(["overrides/", "client-overrides/"]));
        });
        Test("整包MR文件父路径冲突在基础安装前拒绝", async () =>
        {
            using var archive = Archive(("modrinth.index.json", Mr([FileEntry("mods"), FileEntry("mods/a.jar")])));
            await Reject<InvalidDataException>(() => PackImportPlan.ReadAsync(archive, "fixture.zip", default));
        });
        foreach (var file in new[] { new { projectID = 0, fileID = 1 }, new { projectID = 1, fileID = -1 } }) Test("整包CF必需文件无效不能静默跳过 " + file, async () =>
        {
            using var archive = Archive(("manifest.json", Cf([file])));
            await Reject<InvalidDataException>(() => PackImportPlan.ReadAsync(archive, "fixture.zip", default));
        });
        Test("整包CF去重可选文件跳过并遵循自定义overrides目录", async () =>
        {
            using var archive = Archive(("manifest.json", Cf([new { projectID = 1, fileID = 2 }, new { projectID = 1, fileID = 2 }, new { projectID = 0, fileID = 0, required = false }], "custom")));
            var plan = await PackImportPlan.ReadAsync(archive, "fixture.zip", default);
            Assert(plan.Projects.SequenceEqual([new PackProjectFile(1, 2)]) && plan.Overrides[0] == "custom/");
        });
        Test("整包CF未知加载器与越界overrides在安装前拒绝", async () =>
        {
            foreach (var manifest in new[] { Cf([], "../escape"), "{\"manifestType\":\"minecraftModpack\",\"minecraft\":{\"version\":\"1.21\",\"modLoaders\":[{\"id\":\"quilt-1\"}]},\"files\":[]}" })
            {
                using var archive = Archive(("manifest.json", manifest)); await Reject<InvalidDataException>(() => PackImportPlan.ReadAsync(archive, "fixture.zip", default));
            }
        });
        Test("整包MMC解析根instance名称及加载器并拒绝两个游戏目录", async () =>
        {
            const string manifest = "{\"components\":[{\"uid\":\"net.minecraft\",\"version\":\"1.21\"},{\"uid\":\"net.fabricmc.fabric-loader\",\"version\":\"0.16.0\"}]}";
            using var archive = Archive(("mmc-pack.json", manifest), ("instance.cfg", "name=fixture MMC"), ("minecraft/config/a.txt", "fixture"));
            var plan = await PackImportPlan.ReadAsync(archive, "fixture.zip", default); Assert(plan.Name == "fixture MMC" && plan.Fabric == "0.16.0" && plan.Overrides.Single() == "minecraft/");
            using var bad = Archive(("mmc-pack.json", manifest), ("minecraft/a", "a"), (".minecraft/b", "b"));
            await Reject<InvalidDataException>(() => PackImportPlan.ReadAsync(bad, "fixture.zip", default));
        });
        Test("整包预取消不读取清单", async () =>
        {
            using var archive = Archive(("modrinth.index.json", "invalid"));
            await Reject<OperationCanceledException>(() => PackImportPlan.ReadAsync(archive, "fixture.zip", new(true)));
        });
        Test("整包通知异常不把已提交结果改为失败且不阻断后续订阅者", async () =>
        {
            var notified = false; var task = DownloadCenter.Begin("pack-notification-fixture");
            void Bad(string _) => throw new IOException("fixture observer"); void Good(string _) => notified = true;
            ResourceInstallation.InstanceInstalled += Bad; ResourceInstallation.InstanceInstalled += Good;
            try
            {
                var service = new ResourceInstallation(import: (_, _, _) => Task.FromResult("committed"));
                var result = await service.ImportAsync(task, new("fixture.zip"));
                Assert(result.Succeeded && result.Instance == "committed" && task.State == DownloadTaskState.Succeeded && notified);
            }
            finally { ResourceInstallation.InstanceInstalled -= Bad; ResourceInstallation.InstanceInstalled -= Good; DownloadCenter.Tasks.Remove(task); }
        });
        if (memoryOnly) return;
        string Area() { var area = Path.Combine(root, "pack-import-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(area); return area; }
        Test("整包真实MR文件暂存解压与最终提交且不覆盖已有同名实例", async () =>
        {
            var area = Area(); var downloads = Path.Combine(area, "downloads"); Directory.CreateDirectory(downloads);
            var archive = WriteArchive(Path.Combine(downloads, "fixture.mrpack"), ("modrinth.index.json", Mr([FileEntry("mods/a.jar")])), ("overrides/config/a.txt", "common"), ("client-overrides/config/a.txt", "client"));
            var versions = Path.Combine(area, "versions"); Directory.CreateDirectory(Path.Combine(versions, "fixture")); File.WriteAllText(Path.Combine(versions, "fixture", "sentinel"), "old");
            var count = 0; string? selected = null;
            var backend = new PackImportBackend(versions, Path.Combine(area, "settings"), downloads)
            {
                InstallBase = Stage, Select = id => selected = id,
                Download = async (sources, target, hash, size, token) =>
                {
                    Interlocked.Increment(ref count); Assert(sources.Count >= 2 && hash?.Length == 40 && size == 3);
                    await File.WriteAllBytesAsync(target, [1, 2, 3], token);
                },
            };
            var installed = await new PackImportWorkflow(backend).RunAsync(archive, new Observer(_ => throw new IOException("observer fixture")), default);
            var target = Path.Combine(versions, installed);
            Assert(installed == "fixture-2" && selected == installed && count == 1 && !File.Exists(archive));
            Assert(File.ReadAllText(Path.Combine(target, "config", "a.txt")) == "client" && File.ReadAllBytes(Path.Combine(target, "mods", "a.jar")).SequenceEqual(new byte[] { 1, 2, 3 }));
            Assert(File.ReadAllText(Path.Combine(versions, "fixture", "sentinel")) == "old");
            Assert(File.Exists(Path.Combine(area, "settings", installed + ".json")) && !Directory.GetDirectories(versions, PackImportTransaction.Prefix + "*").Any());
        });
        foreach (var failure in new[] { "select", "notify", "cleanup" }) Test("整包提交后附属操作异常不回滚或报告失败 " + failure, async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("modrinth.index.json", Mr([])));
            using var cancellation = new CancellationTokenSource(); var cleaned = false;
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), Path.Combine(area, "downloads"))
            {
                InstallBase = Stage,
                Select = _ => { cancellation.Cancel(); if (failure == "select") throw new IOException("fixture save"); },
                DeleteInstaller = _ => { cleaned = true; if (failure == "cleanup") throw new IOException("fixture cleanup"); },
            };
            var result = await new PackImportWorkflow(backend).RunAsync(archive, new Observer(value => { if (failure == "notify" && value.Percent == 100) throw new IOException("fixture notification"); }), cancellation.Token);
            Assert(result == "fixture" && GameLauncher.InstalledVersions(backend.VersionsRoot).SequenceEqual([result]) && cleaned == (failure != "select") && File.Exists(archive));
        });
        Test("整包清单坏必需文件在基础安装前拒绝且不创建暂存目录", async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("manifest.json", Cf([new { projectID = 0, fileID = 1 }])));
            var calls = 0;
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), area)
            { InstallBase = (_, _, _, _) => { calls++; throw new Exception("不得安装"); } };
            await Reject<InvalidDataException>(() => new PackImportWorkflow(backend).RunAsync(archive, null, default));
            Assert(calls == 0 && !Directory.Exists(backend.VersionsRoot) && File.Exists(archive));
        });
        foreach (var failure in new[] { "download", "cancel", "extract" }) Test("整包提交前故障回滚仅本次暂存且保留安装包 " + failure, async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("modrinth.index.json", Mr(failure == "extract" ? [] : [FileEntry("mods/a.jar")])), ("overrides/config/a.txt", "fixture"));
            using var cancellation = new CancellationTokenSource(); var selected = false;
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), area)
            {
                InstallBase = async (plan, transaction, progress, token) =>
                {
                    await Stage(plan, transaction, progress, token);
                    if (failure == "extract") File.WriteAllText(Path.Combine(transaction.DirectoryPath, "config"), "file prevents directory extraction");
                },
                Download = (sources, target, hash, size, token) =>
                {
                    File.WriteAllBytes(target, [1]); if (failure == "cancel") { cancellation.Cancel(); return Task.CompletedTask; }
                    throw new IOException("fixture broken download");
                },
                Delay = (_, _) => Task.CompletedTask, Select = _ => selected = true,
            };
            await Reject<Exception>(() => new PackImportWorkflow(backend).RunAsync(archive, null, cancellation.Token));
            Assert(!selected && File.Exists(archive) && !Directory.GetDirectories(backend.VersionsRoot).Any());
            Assert(!Directory.Exists(backend.SettingsRoot) || !Directory.EnumerateFileSystemEntries(backend.SettingsRoot).Any());
        });
        Test("整包CF同名必需文件冲突在正文下载前拒绝", async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("manifest.json", Cf([new { projectID = 1, fileID = 1 }, new { projectID = 2, fileID = 2 }])));
            var downloads = 0;
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), area)
            {
                InstallBase = Stage, GetFile = (_, id, _) => Task.FromResult<CurseForgeFile?>(CfFile(id, "same.jar")),
                Download = (_, _, _, _, _) => { downloads++; throw new Exception("不得下载"); }, Select = _ => { },
            };
            await Reject<InvalidDataException>(() => new PackImportWorkflow(backend).RunAsync(archive, null, default)); Assert(downloads == 0 && !Directory.GetDirectories(backend.VersionsRoot).Any());
        });
        Test("整包CF同大小旧文件仍验证哈希并重新下载", async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("manifest.json", Cf([new { projectID = 1, fileID = 1 }], "custom")), ("custom/config/a.txt", "custom override")); var downloads = 0; var queries = 0;
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), area)
            {
                InstallBase = async (plan, transaction, progress, token) => { await Stage(plan, transaction, progress, token); Directory.CreateDirectory(Path.Combine(transaction.DirectoryPath, "mods")); File.WriteAllBytes(Path.Combine(transaction.DirectoryPath, "mods", "fixture.jar"), [9, 9, 9]); },
                GetFile = (_, id, _) => { if (++queries == 1) throw new System.Net.Http.HttpRequestException("fixture temporary"); return Task.FromResult<CurseForgeFile?>(CfFile(id, "fixture.jar")); },
                Download = (sources, target, hash, size, token) => { downloads++; return File.WriteAllBytesAsync(target, [1, 2, 3], token); },
                Delay = (_, _) => Task.CompletedTask, Select = _ => { },
            };
            var result = await new PackImportWorkflow(backend).RunAsync(archive, null, default);
            Assert(downloads == 1 && queries == 2 && File.ReadAllBytes(Path.Combine(backend.VersionsRoot, result, "mods", "fixture.jar")).SequenceEqual(new byte[] { 1, 2, 3 }));
            Assert(File.ReadAllText(Path.Combine(backend.VersionsRoot, result, "config", "a.txt")) == "custom override");
        });
        Test("整包下载失败等待忽略取消的其它写任务退出才清理", async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("modrinth.index.json", Mr([FileEntry("mods/a.jar"), FileEntry("mods/b.jar")])));
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? staging = null; var first = 0;
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), area)
            {
                InstallBase = async (plan, transaction, progress, token) => { await Stage(plan, transaction, progress, token); staging = transaction.DirectoryPath; },
                Download = async (_, target, _, _, _) =>
                {
                    if (Interlocked.Increment(ref first) == 1) { reached.TrySetResult(); await release.Task; await File.WriteAllBytesAsync(target, [1, 2, 3]); }
                    else { await reached.Task; failed.TrySetResult(); throw new InvalidDataException("fixture failure"); }
                },
                Delay = (_, _) => Task.CompletedTask, Select = _ => { },
            };
            var pending = new PackImportWorkflow(backend).RunAsync(archive, null, default); await reached.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert(!pending.IsCompleted && Directory.Exists(staging)); release.TrySetResult(); await Reject<Exception>(() => pending);
            Assert(!Directory.Exists(staging) && !Directory.GetDirectories(backend.VersionsRoot).Any());
        });
        Test("整包用户选择的外部安装包不删除", async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("modrinth.index.json", Mr([])));
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), Path.Combine(area, "downloads")) { InstallBase = Stage, Select = _ => { } };
            await new PackImportWorkflow(backend).RunAsync(archive, null, default); Assert(File.Exists(archive));
        });
        foreach (var hash in new[] { true, false }) Test("整包已有文件复用必须同时满足SHA1与大小 " + hash, async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("manifest.json", Cf([new { projectID = 1, fileID = 1 }]))); var downloads = 0;
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), Path.Combine(area, "downloads"))
            {
                InstallBase = async (plan, transaction, progress, token) => { await Stage(plan, transaction, progress, token); Directory.CreateDirectory(Path.Combine(transaction.DirectoryPath, "mods")); File.WriteAllBytes(Path.Combine(transaction.DirectoryPath, "mods", "fixture.jar"), [1, 2, 3]); },
                GetFile = (_, id, _) => Task.FromResult<CurseForgeFile?>(CfFile(id, "fixture.jar") with { Sha1 = hash ? CfFile(id, "fixture.jar").Sha1 : null }),
                Download = (_, target, _, _, token) => { downloads++; return File.WriteAllBytesAsync(target, [1, 2, 3], token); }, Select = _ => { },
            };
            await new PackImportWorkflow(backend).RunAsync(archive, null, default); Assert(downloads == (hash ? 0 : 1));
        });
        Test("整包提交前最后取消不能发布实例或写最终设置", async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("modrinth.index.json", Mr([]))); using var cancellation = new CancellationTokenSource();
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), area) { InstallBase = Stage, Select = _ => throw new Exception("不得选中") };
            await Reject<OperationCanceledException>(() => new PackImportWorkflow(backend).RunAsync(archive, new Observer(value => { if (value.Percent == 92) cancellation.Cancel(); }), cancellation.Token));
            Assert(File.Exists(archive) && !Directory.GetDirectories(backend.VersionsRoot).Any());
        });
        foreach (var invalid in new[] { "size", "url", "identity" }) Test("整包CF无效文件元数据不能进入正文下载 " + invalid, async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("manifest.json", Cf([new { projectID = 1, fileID = 1 }]))); var downloads = 0;
            var file = CfFile(1, "fixture.jar"); file = invalid switch
            { "size" => file with { Length = SafeArchive.MaxEntryBytes + 1 }, "url" => file with { DownloadUrl = "file:///C:/fixture" }, _ => file with { Id = 2 } };
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), area)
            { InstallBase = Stage, GetFile = (_, _, _) => Task.FromResult<CurseForgeFile?>(file), Download = (_, _, _, _, _) => { downloads++; throw new Exception("不得下载"); } };
            await Reject<InvalidDataException>(() => new PackImportWorkflow(backend).RunAsync(archive, null, default)); Assert(downloads == 0 && !Directory.GetDirectories(backend.VersionsRoot).Any());
        });
        Test("整包真实下载引擎首源失败后使用清单备用源并校验内容", async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("modrinth.index.json", Mr([FileEntry("mods/a.jar")])));
            var hosts = new List<string>(); using var http = new HttpClient(new Handler(request =>
            {
                hosts.Add(request.RequestUri!.Host);
                return request.RequestUri.Host == "first.test" ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            }));
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), Path.Combine(area, "downloads"))
            {
                InstallBase = Stage, Select = _ => { }, Download = async (sources, target, hash, size, token) =>
                { await DownloadEngine.DownloadCoreAsync(sources, target, hash, size, null, token, http); },
            };
            var result = await new PackImportWorkflow(backend).RunAsync(archive, null, default);
            Assert(hosts.SequenceEqual(["first.test", "second.test"]) && File.ReadAllBytes(Path.Combine(backend.VersionsRoot, result, "mods", "a.jar")).SequenceEqual(new byte[] { 1, 2, 3 }));
        });
        Test("整包MMC真实暂存提取与提交不携带打包器元数据", async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"),
                ("mmc-pack.json", "{\"components\":[{\"uid\":\"net.minecraft\",\"version\":\"1.21\"}]}"),
                ("instance.cfg", "name=MMC fixture"), ("minecraft/config/fixture.txt", "fixture"));
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), Path.Combine(area, "downloads")) { InstallBase = Stage, Select = _ => { } };
            var result = await new PackImportWorkflow(backend).RunAsync(archive, null, default);
            Assert(result == "MMC fixture" && File.ReadAllText(Path.Combine(backend.VersionsRoot, result, "config", "fixture.txt")) == "fixture"
                && !File.Exists(Path.Combine(backend.VersionsRoot, result, "instance.cfg")));
        });
        Test("整包查询与文件写入并发分别限制为2和6", async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("manifest.json", Cf(Enumerable.Range(1, 20).Select(id => (object)new { projectID = id, fileID = id }).ToArray())));
            var queries = 0; var writes = 0; var queryMax = 0; var writeMax = 0; var sync = new object();
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), Path.Combine(area, "downloads"))
            {
                InstallBase = Stage, Select = _ => { },
                GetFile = async (_, id, token) =>
                {
                    lock (sync) { queries++; queryMax = Math.Max(queryMax, queries); }
                    try { await Task.Delay(5, token); return CfFile(id, id + ".jar"); }
                    finally { lock (sync) queries--; }
                },
                Download = async (_, target, _, _, token) =>
                {
                    lock (sync) { writes++; writeMax = Math.Max(writeMax, writes); }
                    try { await Task.Delay(5, token); await File.WriteAllBytesAsync(target, [1, 2, 3], token); }
                    finally { lock (sync) writes--; }
                },
            };
            await new PackImportWorkflow(backend).RunAsync(archive, null, default);
            Assert(queryMax is > 0 and <= 2 && writeMax is > 0 and <= 6 && queries == 0 && writes == 0);
        });
        Test("整包CF必需文件查询耗尽三次不能静默成功", async () =>
        {
            var area = Area(); var archive = WriteArchive(Path.Combine(area, "fixture.zip"), ("manifest.json", Cf([new { projectID = 1, fileID = 1 }]))); var queries = 0; var writes = 0;
            var backend = new PackImportBackend(Path.Combine(area, "versions"), Path.Combine(area, "settings"), area)
            {
                InstallBase = Stage, Select = _ => throw new Exception("不得选中"),
                GetFile = (_, _, _) => { queries++; return Task.FromResult<CurseForgeFile?>(null); },
                Download = (_, _, _, _, _) => { writes++; throw new Exception("不得下载"); }, Delay = (_, _) => Task.CompletedTask,
            };
            await Reject<IOException>(() => new PackImportWorkflow(backend).RunAsync(archive, null, default));
            Assert(queries == 3 && writes == 0 && File.Exists(archive) && !Directory.GetDirectories(backend.VersionsRoot).Any());
        });
    }
    private static object FileEntry(string path, string? client = null) => new
    {
        path, fileSize = 3, hashes = new { sha1 = Convert.ToHexString(SHA1.HashData(new byte[] { 1, 2, 3 })) },
        downloads = new[] { "https://first.test/file", "https://second.test/file" }, env = new { client },
    };
    private static string Mr(object[] files) => JsonSerializer.Serialize(new { name = "fixture", dependencies = new { minecraft = "1.21" }, files });
    private static string Cf(object[] files, string overrides = "overrides") => JsonSerializer.Serialize(new { name = "fixture", manifestType = "minecraftModpack", minecraft = new { version = "1.21" }, files, overrides });
    private static ZipArchive Archive(params (string Name, string Text)[] files)
    {
        var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true)) foreach (var file in files)
        { using var writer = new StreamWriter(archive.CreateEntry(file.Name).Open()); writer.Write(file.Text); }
        buffer.Position = 0; return new ZipArchive(buffer, ZipArchiveMode.Read);
    }
    private static string WriteArchive(string path, params (string Name, string Text)[] files)
    {
        using var archive = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        foreach (var file in files) { using var writer = new StreamWriter(archive.CreateEntry(file.Name).Open()); writer.Write(file.Text); }
        return path;
    }
    private static Task Stage(PackImportPlan plan, PackImportTransaction transaction, IProgress<InstallProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); File.WriteAllText(Path.Combine(transaction.DirectoryPath, transaction.Id + ".json"), JsonSerializer.Serialize(new { id = transaction.Id, mainClass = "fixture.Main" }));
        File.WriteAllBytes(Path.Combine(transaction.DirectoryPath, transaction.Id + ".jar"), [7]);
        Assert(!GameLauncher.InstalledVersions(Path.GetDirectoryName(transaction.DirectoryPath)!).Contains(transaction.Id)); return Task.CompletedTask;
    }
    private static CurseForgeFile CfFile(int id, string name) => new(id, name, name, "https://fixture.test/file", Convert.ToHexString(SHA1.HashData(new byte[] { 1, 2, 3 })), 3, "release", DateTimeOffset.UtcNow, ["1.21"], [], []);
    private sealed class Observer(Action<InstallProgress> report) : IProgress<InstallProgress> { public void Report(InstallProgress value) => report(value); }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(send(request)); }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("整包导入断言失败"); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new Exception("未拒绝 " + typeof(T).Name); }
}
