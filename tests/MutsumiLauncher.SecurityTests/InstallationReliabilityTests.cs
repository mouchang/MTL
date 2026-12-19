using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class InstallationReliabilityTests
{
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("断言失败"); }
    private static async Task Fails<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("预期异常：" + typeof(T).Name);
    }
    private sealed class InlineProgress(Action<InstallProgress> report) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value) => report(value);
    }
    internal static ProcessStartInfo Fixture(string mode, string path)
    {
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = Path.GetDirectoryName(path)! };
        info.ArgumentList.Add(typeof(InstallationReliabilityTests).Assembly.Location);
        info.ArgumentList.Add(mode);
        info.ArgumentList.Add(path);
        return info;
    }
    // 只有测试专用入口；不接触游戏/账号、不执行真实安装器。
    internal static async Task RunFixtureAsync(string mode, string path)
    {
        if (mode == "--fixture-success") { Console.WriteLine("stdout fixture"); Console.Error.WriteLine("stderr fixture"); return; }
        if (mode == "--fixture-parent")
        {
            var info = Fixture("--fixture-leaf", path);
            info.UseShellExecute = false;
            using var child = Process.Start(info)!;
            await Task.Delay(Timeout.Infinite);
        }
        // PID 标记出现即表示可读且已开始写入；不能让父测试读到尚未关闭的文件。
        File.WriteAllText(path + ".tmp", Environment.ProcessId.ToString());
        await File.WriteAllTextAsync(path + ".writes", "x");
        File.Move(path + ".tmp", path);
        while (true) { await File.AppendAllTextAsync(path + ".writes", "x"); await Task.Delay(40); }
    }

    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Test(string name, Func<Task> test) => check(name, () => test().GetAwaiter().GetResult());
        foreach (var (version, major) in new[] { ("1.16.5", 8), ("1.17", 16), ("1.18.2", 17), ("1.20", 17), ("1.20.4", 17), ("1.20.5", 21), ("1.20.6", 21), ("1.21.1", 21), ("26.3", 21) })
            check("统一 Java 要求 " + version, () => Assert(JavaSelector.RequiredMajor(version) == major));
        check("Java 元数据优先于名称推断", () => Assert(JavaSelector.RequiredMajor("自定义实例", 17) == 17 && JavaSelector.RequiredMajor("1.16.5", 21) == 21));
        check("解析 Java 主版本", () => Assert(JavaDetector.ParseMajor("1.8.0_451") == 8 && JavaDetector.ParseMajor("21.0.7+6-LTS") == 21 && JavaDetector.ParseMajor("bad") == 0));
        JavaRuntime Runtime(int major) => new() { ExecutablePath = "fixture", Home = "fixture", Version = major.ToString(), Major = major, Source = "fixture" };
        check("Java 不退回低于要求版本", () => Assert(JavaSelector.Select([Runtime(8), Runtime(17)], 21) is null));
        check("Java 选择最接近的合格版本", () => Assert(JavaSelector.Select([Runtime(25), Runtime(17), Runtime(21)], 17)?.Major == 17 && JavaSelector.Select([Runtime(25), Runtime(21)], 17)?.Major == 21));
        {
            const string index = """
            {
              "windows-x64": {
                "java-runtime-alpha": [{"version":{"name":"16.0.1.9.1"},"manifest":{"sha1":"aa","url":"https://piston-meta.mojang.com/a"}}],
                "java-runtime-gamma": [{"version":{"name":"17.0.21.1-1"},"manifest":{"sha1":"bb","url":"https://piston-meta.mojang.com/b"}}],
                "java-runtime-gamma-snapshot": [{"version":{"name":"17.0.22-snapshot"},"manifest":{"sha1":"cc","url":"https://piston-meta.mojang.com/c"}}],
                "jre-legacy": [{"version":{"name":"8u51-cacert462b08"},"manifest":{"sha1":"dd","url":"https://piston-meta.mojang.com/d"}}],
                "minecraft-java-exe": [{"version":{"name":"14"},"manifest":{"sha1":"ee","url":"https://piston-meta.mojang.com/e"}}]
              }
            }
            """;

            check("Mojang Java 运行时按主版本选组件", () =>
            {
                Assert(JavaRuntimeService.SelectMojangComponent(index, 17)?.Name == "java-runtime-gamma");
                Assert(JavaRuntimeService.SelectMojangComponent(index, 16)?.Name == "java-runtime-alpha");
                Assert(JavaRuntimeService.SelectMojangComponent(index, 8)?.Name == "jre-legacy");
                Assert(JavaRuntimeService.SelectMojangComponent(index, 21) is null);
            });

            check("Mojang 运行时文件清单解析与校验", () =>
            {
                const string manifest = """
                {"files":{
                  "bin":{"type":"directory"},
                  "bin/java.exe":{"type":"file","downloads":{"raw":{"sha1":"0123456789abcdef0123456789abcdef01234567","size":12,"url":"https://piston-data.mojang.com/x/java.exe"}}}
                }}
                """;
                var files = JavaRuntimeService.ParseMojangRuntimeFiles(manifest);
                Assert(files.Count == 1 && files[0].Path == "bin/java.exe" && files[0].Size == 12);

                var rejected = false;
                try { JavaRuntimeService.ParseMojangRuntimeFiles(manifest.Replace("https://", "http://")); }
                catch (InvalidDataException) { rejected = true; }
                Assert(rejected);
            });
        }
        Test("Java 选择入口尊重预取消", async () =>
        {
            using var cts = new CancellationTokenSource(); cts.Cancel();
            await Fails<OperationCanceledException>(() => JavaSelector.PickAsync("1.20.5", cts.Token));
        });
        if (memoryOnly) return;
        string Folder()
        {
            var path = Path.Combine(root, "install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path); return path;
        }
        foreach (var outcome in new[] { "success", "failure", "cancel", "commit-failure" })
            Test("实例暂存提交与清理：" + outcome, async () =>
            {
                var versions = Folder();
                var target = Path.Combine(versions, "instance");
                Directory.CreateDirectory(target); // 兼容整合包预留空目录。
                using (var transaction = new InstallationTransaction(versions, "instance"))
                {
                    File.WriteAllText(Path.Combine(transaction.DirectoryPath, "instance.json"), "{}");
                    Assert(GameLauncher.InstalledVersions(versions).Count == 0);
                    if (outcome == "success") transaction.Commit(default);
                    else if (outcome == "cancel")
                    {
                        using var cts = new CancellationTokenSource(); cts.Cancel();
                        await Fails<OperationCanceledException>(() => { transaction.Commit(cts.Token); return Task.CompletedTask; });
                    }
                    else if (outcome == "commit-failure")
                        await Fails<IOException>(() => { transaction.Commit(default, () => throw new IOException("fixture commit failure")); return Task.CompletedTask; });
                }
                Assert(GameLauncher.InstalledVersions(versions).Count == (outcome == "success" ? 1 : 0));
                Assert(Directory.Exists(target));
                Assert(!Directory.GetDirectories(versions, InstallationTransaction.Prefix + "*").Any());
            });
        Test("安装不覆盖已有实例或用户文件", async () =>
        {
            var versions = Folder();
            var target = Path.Combine(versions, "existing"); Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "save.dat"), "old");
            await Fails<IOException>(() => { using var transaction = new InstallationTransaction(versions, "existing"); return Task.CompletedTask; });
            Assert(File.ReadAllText(Path.Combine(target, "save.dat")) == "old");
        });
        Test("提交前新增目标不覆盖外部写入", async () =>
        {
            var versions = Folder();
            using var transaction = new InstallationTransaction(versions, "new");
            var target = Path.Combine(versions, "new"); Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "external"), "keep");
            await Fails<IOException>(() => { transaction.Commit(default); return Task.CompletedTask; });
            Assert(File.ReadAllText(Path.Combine(target, "external")) == "keep");
        });
        Test("同实例安装互斥但不同实例并行", async () =>
        {
            var versions = Folder();
            using var first = new InstallationTransaction(versions, "same");
            await Fails<IOException>(() => { using var second = new InstallationTransaction(versions, "SAME"); return Task.CompletedTask; });
            using var other = new InstallationTransaction(versions, "other");
            Assert(Directory.Exists(other.DirectoryPath));
        });
        foreach (var mode in new[] { "same", "different", "new" })
            Test("共享依赖提交不破坏旧文件：" + mode, async () =>
            {
                var source = Folder(); var target = Folder();
                File.WriteAllText(Path.Combine(source, "lib.jar"), "new");
                if (mode != "new") File.WriteAllText(Path.Combine(target, "lib.jar"), mode == "same" ? "new" : "old");
                if (mode == "different") await Fails<IOException>(() => { InstallationTransaction.CopyTree(source, target, default, true); return Task.CompletedTask; });
                else InstallationTransaction.CopyTree(source, target, default, true);
                Assert(File.ReadAllText(Path.Combine(target, "lib.jar")) == (mode == "different" ? "old" : "new"));
                Assert(!Directory.GetFiles(target, "*.tmp").Any());
            });
        Test("拒绝复制安装器产出的链接", async () =>
        {
            var source = Folder(); var target = Folder(); var outside = Folder();
            Directory.CreateSymbolicLink(Path.Combine(source, "linked"), outside);
            await Fails<InvalidDataException>(() => { InstallationTransaction.CopyTree(source, target, default); return Task.CompletedTask; });
            Assert(!Directory.GetDirectories(target).Any());
        });
        foreach (var mode in new[] { "success", "download-failure", "corrupt", "cancel", "initialize-failure", "missing-client", "library-failure" })
            Test("普通版本安装失败不暴露半成品：" + mode, async () =>
            {
                var directory = Folder(); var versions = Path.Combine(directory, "versions");
                byte[] bytes = [1, 2, 3];
                var detail = new VersionDetail
                {
                    Id = "1.20.4",
                    MainClass = "fixture",
                    Downloads = new()
                    { ["client"] = new() { Url = "https://fixture.test/client", Sha1 = Convert.ToHexString(SHA1.HashData(bytes)), Size = 3 } }
                };
                if (mode == "missing-client") detail.Downloads.Clear();
                if (mode == "library-failure") detail.Libraries.Add(new()
                {
                    Name = "fixture:library:1",
                    Downloads = new()
                    { Artifact = new() { Path = "fixture/library.jar", Url = "https://fixture.test/library", Size = 3 } }
                });
                using var cts = new CancellationTokenSource();
                var completed = false;
                Task Install() => VersionInstaller.InstallCoreAsync(directory, versions, Path.Combine(directory, "libraries"), Path.Combine(directory, "assets"),
                    "1.20.4", "https://fixture.test/profile", new InlineProgress(p => { if (p.Percent == 100) completed = true; }), false, "named", cts.Token,
                    (_, _, _) => Task.FromResult(JsonSerializer.Serialize(detail)),
                    async (_, target, _, _, token, _) =>
                    {
                        Assert(GameLauncher.InstalledVersions(versions).Count == 0);
                        if (mode == "download-failure" || mode == "library-failure" && target.EndsWith("library.jar")) throw new IOException("fixture download failure");
                        await File.WriteAllBytesAsync(target, mode == "corrupt" ? new byte[] { 3, 2, 1 } : bytes, token);
                        if (mode == "cancel") cts.Cancel();
                    },
                    (_, _) => { if (mode == "initialize-failure") throw new IOException("fixture options failure"); },
                    (_, url, _) => Task.FromResult<IReadOnlyList<DownloadEndpoint>>([new(url!)]));
                if (mode == "success") { await Install(); Assert(completed && GameLauncher.InstalledVersions(versions).SequenceEqual(new[] { "named" })); }
                else { await Fails<Exception>(Install); Assert(!completed && GameLauncher.InstalledVersions(versions).Count == 0); }
                Assert(!Directory.GetDirectories(versions, InstallationTransaction.Prefix + "*").Any());
            });
        foreach (var mode in new[] { "success", "missing-jar", "cancel", "occupied", "missing-patched-jar" })
            Test("加载器合并事务保留输入：" + mode, async () =>
            {
                var versions = Folder();
                var vanilla = Path.Combine(versions, "base"); var loader = Path.Combine(versions, "loader");
                Directory.CreateDirectory(vanilla); Directory.CreateDirectory(loader);
                File.WriteAllText(Path.Combine(vanilla, "base.json"), "{\"id\":\"base\",\"mainClass\":\"vanilla\",\"mtlBaseVersion\":\"1.20.4\"}");
                File.WriteAllText(Path.Combine(loader, "loader.json"), "{\"id\":\"loader\",\"mainClass\":\"loader\",\"inheritsFrom\":\"base\"}");
                if (mode != "missing-jar") File.WriteAllText(Path.Combine(vanilla, "base.jar"), "fixture jar");
                var target = Path.Combine(versions, "merged");
                if (mode == "occupied") { Directory.CreateDirectory(target); File.WriteAllText(Path.Combine(target, "keep"), "old"); }
                using var cts = new CancellationTokenSource(); if (mode == "cancel") cts.Cancel();
                Task Merge() { InstanceMerger.MergeCore(versions, "base", "loader", "merged", useLoaderJar: mode == "missing-patched-jar", cancellationToken: cts.Token); return Task.CompletedTask; }
                if (mode == "success")
                {
                    await Merge();
                    using var profile = JsonDocument.Parse(File.ReadAllText(Path.Combine(target, "merged.json")));
                    Assert(profile.RootElement.GetProperty("mtlBaseVersion").GetString() == "1.20.4" && !profile.RootElement.TryGetProperty("inheritsFrom", out _));
                    Assert(File.ReadAllText(Path.Combine(target, "merged.jar")) == "fixture jar");
                }
                else { await Fails<Exception>(Merge); Assert(!File.Exists(Path.Combine(target, "merged.json"))); }
                Assert(File.Exists(Path.Combine(loader, "loader.json")) && File.Exists(Path.Combine(vanilla, "base.json")));
            });
        RuntimeTests(Folder, Test);
        foreach (var outcome in new[] { "success", "cancel", "timeout" })
            Test("真实安装子进程退出与进程树收尾：" + outcome, async () =>
            {
                var directory = Folder(); var marker = Path.Combine(directory, "pid");
                using var cts = new CancellationTokenSource();
                var info = Fixture(outcome == "success" ? "--fixture-success" : "--fixture-parent", marker);
                var task = InstallerProcess.RunAsync(info, outcome == "timeout" ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(20), cts.Token);
                if (outcome == "success") { var result = await task; Assert(result.ExitCode == 0 && result.Output.Contains("stdout fixture") && result.Output.Contains("stderr fixture")); return; }
                var watch = Stopwatch.StartNew();
                while (!File.Exists(marker) && !task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
                Assert(File.Exists(marker));
                var pid = int.Parse(File.ReadAllText(marker));
                using var child = Process.GetProcessById(pid);
                if (outcome == "cancel") { cts.Cancel(); await Fails<OperationCanceledException>(() => task); }
                else await Fails<TimeoutException>(() => task);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert(child.HasExited);
                var writes = new FileInfo(marker + ".writes").Length;
                await Task.Delay(120);
                Assert(new FileInfo(marker + ".writes").Length == writes);
            });
    }

    private static void RuntimeTests(Func<string> folder, Action<string, Func<Task>> test)
    {
        byte[] PackageBytes()
        {
            using var memory = new MemoryStream();
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
            {
                using var output = new StreamWriter(archive.CreateEntry("jdk-fixture/bin/java.exe").Open()); output.Write("fake exe");
            }
            return memory.ToArray();
        }
        foreach (var mode in new[] { "success", "download-failure", "checksum", "bad-zip", "validation", "cancel", "commit-failure" })
            test("Java 安装事务及旧目录保护：" + mode, async () =>
            {
                var root = folder(); var old = Path.Combine(root, "jre-21"); Directory.CreateDirectory(old);
                File.WriteAllText(Path.Combine(old, "old-runtime"), "preserved");
                var bytes = mode == "bad-zip" ? new byte[] { 1, 2, 3 } : PackageBytes();
                var package = new JavaRuntimeService.Package("https://fixture.test/runtime.zip", mode == "checksum" ? new string('a', 64) : Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length);
                using var cts = new CancellationTokenSource();
                var completed = false;
                Task<JavaRuntime?> Validate(string home, int major, CancellationToken _)
                {
                    if (home == old || mode == "validation") return Task.FromResult<JavaRuntime?>(null);
                    return Task.FromResult<JavaRuntime?>(new() { ExecutablePath = Path.Combine(home, "bin", "java.exe"), Home = home, Major = major, Version = "fixture", Source = "fixture" });
                }
                Task<JavaRuntime?> Run() => JavaRuntimeService.EnsureCoreAsync(root, 21, new InlineProgress(p => { if (p.Percent == 100) completed = true; }), cts.Token,
                    (_, _) => Task.FromResult(package), async (_, path, token) =>
                    {
                        if (mode == "download-failure") throw new IOException("fixture failed download");
                        await File.WriteAllBytesAsync(path, bytes, token);
                        if (mode == "cancel") cts.Cancel();
                    }, Validate, () => { if (mode == "commit-failure") throw new IOException("fixture commit failure"); });
                if (mode == "success")
                {
                    var runtime = await Run(); Assert(completed && runtime?.Home == old && File.Exists(Path.Combine(old, "bin", "java.exe")));
                    Assert(Directory.GetDirectories(root, ".mtl-java-old-*").Length == 1);
                }
                else { await Fails<Exception>(() => Run()); Assert(!completed && File.ReadAllText(Path.Combine(old, "old-runtime")) == "preserved"); }
                Assert(!Directory.GetDirectories(root, ".mtl-java-*").Any(p => !Path.GetFileName(p).StartsWith(".mtl-java-old-")));
            });
        test("并发 Java 安装等待并复用已提交运行时", async () =>
        {
            var root = folder(); var bytes = PackageBytes(); var calls = 0;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<JavaRuntime?> Validate(string home, int major, CancellationToken _) => Task.FromResult<JavaRuntime?>(
                File.Exists(Path.Combine(home, "bin", "java.exe")) ? new() { Home = home, ExecutablePath = Path.Combine(home, "bin", "java.exe"), Version = "fixture", Major = major, Source = "fixture" } : null);
            Task<JavaRuntime?> Run(CancellationToken token = default) => JavaRuntimeService.EnsureCoreAsync(root, 21, null, token,
                (_, _) => Task.FromResult(new JavaRuntimeService.Package("https://fixture.test/runtime.zip", Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length)),
                async (_, path, ct) => { Interlocked.Increment(ref calls); started.TrySetResult(); await release.Task.WaitAsync(ct); await File.WriteAllBytesAsync(path, bytes, ct); }, Validate);
            var first = Run(); await started.Task;
            var second = Run();
            using var cts = new CancellationTokenSource(); var canceled = Run(cts.Token); cts.Cancel();
            await Fails<OperationCanceledException>(() => canceled);
            release.SetResult();
            var results = await Task.WhenAll(first, second);
            Assert(calls == 1 && results.All(r => r?.Major == 21));
        });
        test("Java 验证拒绝非 PE 可执行文件", async () =>
        {
            var home = folder(); Directory.CreateDirectory(Path.Combine(home, "bin"));
            File.WriteAllText(Path.Combine(home, "bin", "java.exe"), "fake executable");
            Assert(await JavaRuntimeService.ValidateRuntimeAsync(home, 21, default) is null);
        });
        test("已有验证通过的 Java 不获取元数据或下载", async () =>
        {
            var root = folder(); var target = Path.Combine(root, "jre-21"); Directory.CreateDirectory(target);
            var result = await JavaRuntimeService.EnsureCoreAsync(root, 21, null, default,
                (_, _) => throw new Exception("不得获取元数据"), (_, _, _) => throw new Exception("不得下载"),
                (home, major, _) => Task.FromResult<JavaRuntime?>(new() { Home = home, ExecutablePath = "fixture", Major = major, Version = "fixture", Source = "fixture" }));
            Assert(result?.Home == target);
        });
        foreach (var mode in new[] { "insecure-url", "missing-checksum", "bad-size" })
            test("Java 元数据不完整不开始下载：" + mode, async () =>
            {
                var root = folder();
                var downloaded = false;
                await Fails<InvalidDataException>(() => JavaRuntimeService.EnsureCoreAsync(root, 21, null, default,
                    (_, _) => Task.FromResult(new JavaRuntimeService.Package(mode == "insecure-url" ? "http://fixture.test/runtime" : "https://fixture.test/runtime",
                        mode == "missing-checksum" ? "" : new string('a', 64), mode == "bad-size" ? -1 : 100)),
                    (_, _, _) => { downloaded = true; return Task.CompletedTask; }, (_, _, _) => Task.FromResult<JavaRuntime?>(null)));
                Assert(!downloaded && !Directory.Exists(Path.Combine(root, "jre-21")));
            });
    }
}
