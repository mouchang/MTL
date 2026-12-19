using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class LaunchPreparationTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Test(string name, Func<Task> action) => check(name, () => action().GetAwaiter().GetResult());
        Test("启动多级继承保留子资源字段并继承主类Java与参数", async () =>
        {
            var parent = new VersionDetail { Id = "base", MainClass = "fixture.Main", Assets = "base-assets", AssetIndex = new() { Id = "base-index" }, JavaVersion = new() { MajorVersion = 21 },
                Arguments = JsonSerializer.SerializeToElement(new { game = new[] { "--parent" }, jvm = new[] { "-Dparent=1" } }),
                Libraries = [new() { Name = "group:lib:1", Url = "https://parent.test/" }], Downloads = new() { ["client"] = new() { Url = "https://parent.test/client" } } };
            var middle = new VersionDetail { Id = "middle", InheritsFrom = "base", Arguments = JsonSerializer.SerializeToElement(new { game = new[] { "--middle" } }) };
            var child = new VersionDetail { Id = "child", InheritsFrom = "middle", Assets = "child-assets", AssetIndex = new() { Id = "child-index" },
                Libraries = [new() { Name = "group:lib:1", Url = "https://child.test/" }], Downloads = new() { ["client"] = new() { Url = "https://child.test/client" } },
                Arguments = JsonSerializer.SerializeToElement(new { game = new[] { "--child" } }) };
            var profiles = new Dictionary<string, VersionDetail> { ["child"] = child, ["middle"] = middle, ["base"] = parent };
            var result = await new LaunchProfileResolver((id, _) => Task.FromResult(profiles[id])).ResolveAsync("child", default);
            Assert(result.Ancestors.SequenceEqual(["middle", "base"]) && result.Detail.MainClass == "fixture.Main" && result.Detail.JavaVersion!.MajorVersion == 21);
            Assert(result.Detail.Assets == "child-assets" && result.Detail.AssetIndex!.Id == "child-index" && result.Detail.Libraries.Single().Url == "https://child.test/" && result.Detail.Downloads["client"].Url == "https://child.test/client");
            Assert(result.Detail.Arguments!.Value.GetProperty("game").EnumerateArray().Select(value => value.GetString()).SequenceEqual(["--parent", "--middle", "--child"]));
            Assert(parent.Libraries.Single().Url == "https://parent.test/" && parent.Downloads["client"].Url == "https://parent.test/client");
        });
        foreach (var mode in new[] { "cycle", "depth", "path", "missing", "main" }) Test("启动继承拒绝错误链 " + mode, async () =>
        {
            var reads = 0; var resolver = new LaunchProfileResolver((id, _) =>
            {
                reads++; if (mode == "missing") throw new FileNotFoundException("fixture parent");
                return Task.FromResult(new VersionDetail { Id = id, MainClass = mode == "main" ? "" : "Main", InheritsFrom = mode switch
                { "cycle" => id, "depth" => "level" + reads, "path" => "../escape", _ => null } });
            });
            if (mode == "missing") await Reject<FileNotFoundException>(() => resolver.ResolveAsync("child", default));
            else await Reject<InvalidDataException>(() => resolver.ResolveAsync("child", default));
            Assert(reads <= 32);
        });
        Test("启动继承预取消与忽略取消的迟到读取不发布", async () =>
        {
            using var cancellation = new CancellationTokenSource(); var reads = 0; var pending = new TaskCompletionSource<VersionDetail>();
            var resolver = new LaunchProfileResolver((_, _) => { reads++; return pending.Task; });
            await Reject<OperationCanceledException>(() => resolver.ResolveAsync("child", new(true))); Assert(reads == 0);
            var result = resolver.ResolveAsync("child", cancellation.Token); cancellation.Cancel(); pending.SetResult(new() { Id = "child", MainClass = "Main" });
            await Reject<OperationCanceledException>(() => result); Assert(reads == 1);
        });
        Test("启动仅JVM继承扩展不遮蔽旧式游戏参数", async () =>
        {
            var resolver = new LaunchProfileResolver((id, _) => Task.FromResult(id == "base"
                ? new VersionDetail { Id = id, MainClass = "Main", MinecraftArguments = "--username ${auth_player_name}", Arguments = JsonSerializer.SerializeToElement(new { jvm = new[] { "-Dparent=1" } }) }
                : new VersionDetail { Id = id, InheritsFrom = "base", Arguments = JsonSerializer.SerializeToElement(new { jvm = new[] { "-Dchild=1" } }) }));
            var resolved = await resolver.ResolveAsync("child", default); var args = Args(resolved.Detail, root);
            Assert(args.Contains("-Dparent=1") && args.Contains("-Dchild=1") && args[^1] == "Player Name");
        });
        Test("启动每层继承均验证即使坏字段被子版本覆盖", async () =>
        {
            var validated = 0;
            var resolver = new LaunchProfileResolver((id, _) => Task.FromResult(new VersionDetail { Id = id, MainClass = "Main", InheritsFrom = id == "child" ? "base" : null,
                Libraries = [new() { Name = "g:a:1", Downloads = new() { Artifact = new() { Path = id == "base" ? "../bad" : "a.jar" } } }] }),
                profile => { validated++; ManifestPaths.ValidateVersion(profile, root, root); });
            await Reject<InvalidDataException>(() => resolver.ResolveAsync("child", default)); Assert(validated == 2);
        });
        check("启动依赖同时计划普通库与64位native且native-only不进classpath", () =>
        {
            var detail = new VersionDetail { Libraries = [new() { Name = "g:both:1", Downloads = new()
            { Artifact = new() { Path = "both.jar", Url = "https://fixture.test/both", Sha1 = new string('a', 40), Size = 5 }, Classifiers = new()
            { ["natives-windows"] = new() { Path = "native.jar", Url = "https://fixture.test/native", Size = 6 }, ["natives-windows-arm64"] = new() { Path = "arm.jar" }, ["natives-linux"] = new() { Path = "linux.jar" } } } },
                new() { Name = "g:only:1", Downloads = new() { Classifiers = new() { ["natives-windows-64"] = new() { Path = "only.jar" } } } }] };
            var plan = LaunchDependencies.Plan(detail); Assert(plan.Count == 3 && plan.Count(file => file.Native) == 2 && plan[0].Sha1 == new string('a', 40) && plan[0].Size == 5);
            Assert(LaunchDependencies.ClasspathPath(detail.Libraries[1]) is null);
        });
        check("启动依赖保留Maven自定义仓库且冲突校验值不可被去重吞掉", () =>
        {
            var detail = new VersionDetail { Libraries = [new() { Name = "g:a:1", Url = "https://fixture.test/repository/" }] };
            Assert(LaunchDependencies.Plan(detail).Single().Url == "https://fixture.test/repository/g/a/1/a-1.jar");
            detail.Libraries = [new() { Downloads = new() { Artifact = new() { Path = "same.jar", Sha1 = new string('a', 40) } } }, new() { Downloads = new() { Artifact = new() { Path = "same.jar", Sha1 = new string('b', 40) } } }];
            Throws<InvalidDataException>(() => LaunchDependencies.Plan(detail));
        });
        check("启动依赖规则顺序与非Windows过滤保持一致", () =>
        {
            var detail = new VersionDetail { Libraries = [new() { Name = "g:ok:1" }, new() { Name = "g:linux:1", Rules = [new() { Action = "allow", Os = new() { Name = "linux" } }] },
                new() { Name = "g:blocked:1", Rules = [new() { Action = "allow" }, new() { Action = "disallow", Os = new() { Name = "windows" } }] }] };
            Assert(LaunchDependencies.Plan(detail).Select(file => file.Path).SequenceEqual(["g/ok/1/ok-1.jar"]));
        });
        check("启动依赖拒绝负大小坏哈希与缺失native路径", () =>
        {
            foreach (var artifact in new[] { new Artifact { Path = "a.jar", Size = -1 }, new Artifact { Path = "a.jar", Sha1 = "bad" }, new Artifact() })
            {
                var detail = new VersionDetail { Libraries = [new() { Downloads = new() { Classifiers = new() { ["natives-windows"] = artifact } } }] };
                Throws<InvalidDataException>(() => LaunchDependencies.Plan(detail));
            }
        });
        check("启动参数只保留一份classpath且保留模块路径与带空格值", () =>
        {
            var detail = Profile("""{"jvm":["-cp","${classpath}","--class-path=wrong","--module-path","${library_directory}/module dir","-Dfixture=${game_directory}"],"game":["--username","${auth_player_name}",""]}""");
            var args = Args(detail, root); Assert(args.Count(value => value == "-cp") == 1 && !args.Contains("wrong") && args.Contains(Path.Combine(root, "libraries") + "/module dir") && args.Contains("Player Name") && args[^1] == "");
        });
        check("启动占位符仅替换原始模板不二次解释玩家名", () =>
        {
            var detail = Profile("""{"game":["${auth_player_name}","${auth_access_token}","${unknown}"]}""");
            var args = Args(detail, root, "${auth_access_token}");
            Assert(args[^3] == "${auth_access_token}" && args[^2] == "fixture-token" && args[^1] == "${unknown}");
        });
        check("启动参数Windows规则数组值和过滤后的classpath成对处理", () =>
        {
            var detail = Profile("""{"jvm":[{"rules":[{"action":"allow","os":{"name":"osx"}}],"value":["-cp","wrong"]},{"rules":[{"action":"allow","os":{"name":"windows","arch":"amd64"}}],"value":["-Dallowed=true"]}],"game":[{"rules":[{"action":"allow","features":{"is_demo_user":true}}],"value":"--demo"}]}""");
            var args = Args(detail, root); Assert(args.Contains("-Dallowed=true") && !args.Contains("wrong") && !args.Contains("--demo") && args.Count(value => value == "-cp") == 1);
        });
        check("启动旧式参数保留引号内空格和空字符串及离线UUID", () =>
        {
            var detail = new VersionDetail { MainClass = "Main", MinecraftArguments = "--name \"${auth_player_name}\" --fixture \"two words\" \"\" --uuid ${auth_uuid}" };
            var args = Args(detail, root, "Notch"); Assert(args.Contains("two words") && args.Contains("") && args[^1] == "b50ad385829d3141a2167e7d7539ba7f");
        });
        foreach (var json in new[] { "[]", "{\"game\":{}}", "{\"jvm\":[\"-cp\"]}", "{\"game\":[7]}", "{\"game\":[{\"value\":[7]}]}" })
            check("启动无效参数明确拒绝 " + json, () => Throws<InvalidDataException>(() => Args(Profile(json), root)));
        if (memoryOnly) return;
        string Area() { var path = Path.Combine(root, "launch-prepare-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
        Test("启动缺失native先补齐校验再解压且普通库保留SHA1大小", async () =>
        {
            var area = Area(); var native = Path.Combine(area, "fixture-native.jar"); Zip(native, ("nested/fixture.dll", "dll"));
            var nativeBytes = File.ReadAllBytes(native); var bytes = new byte[] { 1, 2, 3 }; var count = 0;
            var detail = new VersionDetail { Libraries = [new() { Downloads = new() { Artifact = new() { Path = "ordinary.jar", Url = "https://fixture.test/lib", Sha1 = Hash(bytes), Size = bytes.Length },
                Classifiers = new() { ["natives-windows"] = new() { Path = "native.jar", Url = "https://fixture.test/native", Sha1 = Hash(nativeBytes), Size = nativeBytes.Length } } } }] };
            var local = Path.Combine(area, "libraries"); Directory.CreateDirectory(local);
            var prepare = new LaunchDependencies(local, path => Path.Combine(local, path), (file, target, token) =>
            { count++; Assert(file.Sha1?.Length == 40 && file.Size > 0); return File.WriteAllBytesAsync(target, file.Native ? nativeBytes : bytes, token); });
            Assert((await prepare.EnsureAsync(detail, null, default)).Count == 0 && count == 2);
            var natives = Path.Combine(area, "natives"); LaunchNatives.Extract([Path.Combine(local, "native.jar")], natives, default);
            Assert(File.ReadAllText(Path.Combine(natives, "fixture.dll")) == "dll");
            Assert((await prepare.EnsureAsync(detail, null, default)).Count == 0 && count == 2);
        });
        Test("启动同大小坏库仍会修复且外部引用源不写入", async () =>
        {
            var area = Area(); var external = Path.Combine(area, "external.jar"); File.WriteAllBytes(external, [9, 9, 9]);
            var local = Path.Combine(area, "local"); Directory.CreateDirectory(local); var bytes = new byte[] { 1, 2, 3 };
            var detail = new VersionDetail { Libraries = [new() { Downloads = new() { Artifact = new() { Path = "a.jar", Sha1 = Hash(bytes), Size = 3 } } }] };
            var prepare = new LaunchDependencies(local, _ => external, (file, target, token) => File.WriteAllBytesAsync(target, bytes, token));
            Assert((await prepare.EnsureAsync(detail, null, default)).Count == 0 && File.ReadAllBytes(external).SequenceEqual(new byte[] { 9, 9, 9 }) && File.ReadAllBytes(Path.Combine(local, "a.jar")).SequenceEqual(bytes));
        });
        Test("启动补库失败或返回坏内容不能误报完整", async () =>
        {
            foreach (var mode in new[] { "throw", "bad" })
            {
                var local = Area(); var detail = new VersionDetail { Libraries = [new() { Downloads = new() { Artifact = new() { Path = "a.jar", Sha1 = new string('a', 40), Size = 3 } } }] };
                var service = new LaunchDependencies(local, path => Path.Combine(local, path), (_, target, token) => mode == "throw" ? throw new IOException("fixture") : File.WriteAllBytesAsync(target, [1, 2, 3], token));
                Assert((await service.EnsureAsync(detail, null, default)).SequenceEqual(["a.jar"]));
            }
        });
        Test("启动补库取消与迟到下载不发布完整结果", async () =>
        {
            var local = Area(); var pending = new TaskCompletionSource(); using var cancellation = new CancellationTokenSource(); var calls = 0;
            var service = new LaunchDependencies(local, path => Path.Combine(local, path), async (_, target, _) => { calls++; await pending.Task; File.WriteAllBytes(target, [1]); });
            var detail = new VersionDetail { Libraries = [new() { Downloads = new() { Artifact = new() { Path = "a.jar" } } }] };
            await Reject<OperationCanceledException>(() => service.EnsureAsync(detail, null, new(true))); Assert(calls == 0);
            var task = service.EnsureAsync(detail, null, cancellation.Token); cancellation.Cancel(); pending.SetResult(); await Reject<OperationCanceledException>(() => task);
        });
        Test("启动依赖全量预检在下载任何文件之前完成", async () =>
        {
            var local = Area(); var calls = 0;
            var detail = new VersionDetail { Libraries = [new() { Downloads = new() { Artifact = new() { Path = "good.jar" } } }, new() { Downloads = new() { Artifact = new() { Path = "../escape.jar" } } }] };
            var prepare = new LaunchDependencies(local, path => Path.Combine(local, path), (_, _, _) => { calls++; return Task.CompletedTask; });
            await Reject<InvalidDataException>(() => prepare.EnsureAsync(detail, null, default)); Assert(calls == 0 && !Directory.EnumerateFileSystemEntries(local).Any());
        });
        Test("启动依赖真实下载引擎保留校验并换源且不截断旧库", async () =>
        {
            var local = Area(); var target = Path.Combine(local, "lib.jar"); File.WriteAllBytes(target, [9, 9, 9]); var bytes = new byte[] { 1, 2, 3 }; var count = 0;
            using var http = new HttpClient(new Handler(request =>
            { count++; return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(request.RequestUri!.Host == "bad.test" ? [7, 7, 7] : bytes) }; }));
            var detail = new VersionDetail { Libraries = [new() { Downloads = new() { Artifact = new() { Path = "lib.jar", Url = "https://bad.test/lib", Sha1 = Hash(bytes), Size = 3 } } }] };
            var prepare = new LaunchDependencies(local, path => Path.Combine(local, path), async (file, path, token) =>
            { await DownloadEngine.DownloadCoreAsync([new(file.Url!), new("https://good.test/lib")], path, file.Sha1, file.Size, null, token, http); });
            Assert((await prepare.EnsureAsync(detail, null, default)).Count == 0 && count == 2 && File.ReadAllBytes(target).SequenceEqual(bytes));
        });
        Test("启动native全部包预检失败不覆盖旧DLL", async () =>
        {
            var area = Area(); var good = Path.Combine(area, "good.jar"); var bad = Path.Combine(area, "bad.jar"); var natives = Path.Combine(area, "natives"); Directory.CreateDirectory(natives);
            Zip(good, ("fixture.dll", "new")); File.WriteAllText(bad, "not zip"); File.WriteAllText(Path.Combine(natives, "fixture.dll"), "old");
            Throws<InvalidDataException>(() => LaunchNatives.Extract([good, bad], natives, default)); Assert(File.ReadAllText(Path.Combine(natives, "fixture.dll")) == "old"); await Task.CompletedTask;
        });
        check("启动native路径穿越与预取消不产生文件", () =>
        {
            var area = Area(); var jar = Path.Combine(area, "bad.jar"); var natives = Path.Combine(area, "natives"); Zip(jar, ("../escape.dll", "bad"));
            Throws<InvalidDataException>(() => LaunchNatives.Extract([jar], natives, default)); Assert(!Directory.Exists(natives));
            Throws<OperationCanceledException>(() => LaunchNatives.Extract([jar], natives, new(true)));
        });
        check("启动native原子替换不留下临时文件且忽略非DLL", () =>
        {
            var area = Area(); var jar = Path.Combine(area, "native.jar"); var natives = Path.Combine(area, "natives"); Zip(jar, ("sub/a.dll", "dll"), ("META-INF/manifest.txt", "not native"));
            LaunchNatives.Extract([jar], natives, default); Assert(Directory.GetFiles(natives).Length == 1 && File.ReadAllText(Path.Combine(natives, "a.dll")) == "dll");
            LaunchNatives.Extract([jar], natives, default); Assert(!Directory.GetFiles(natives, ".mtl-native-*").Any());
        });
        check("启动native替换硬链接本体不影响外部文件", () =>
        {
            var area = Area(); var outside = Path.Combine(area, "outside.dll"); File.WriteAllText(outside, "old");
            var natives = Path.Combine(area, "natives"); Directory.CreateDirectory(natives); var jar = Path.Combine(area, "native.jar"); Zip(jar, ("a.dll", "new"));
            if (!CreateHardLink(Path.Combine(natives, "a.dll"), outside, IntPtr.Zero)) throw new IOException("测试硬链接创建失败");
            LaunchNatives.Extract([jar], natives, default); Assert(File.ReadAllText(outside) == "old" && File.ReadAllText(Path.Combine(natives, "a.dll")) == "new");
        });
    }
    private static VersionDetail Profile(string json) { using var document = JsonDocument.Parse(json); return new() { MainClass = "fixture.Main", Arguments = document.RootElement.Clone() }; }
    private static List<string> Args(VersionDetail detail, string root, string player = "Player Name") => LaunchArguments.Build(detail, "fixture", root, Path.Combine(root, "natives"), "client.jar;library.jar", Path.Combine(root, "assets"), player, "", "fixture-token", false, "", 2048, Path.Combine(root, "libraries"));
    private static string Hash(byte[] value) => Convert.ToHexString(SHA1.HashData(value));
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string file, string existing, IntPtr security);
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(send(request)); }
    private static void Zip(string path, params (string Name, string Text)[] files)
    { using var archive = new ZipArchive(File.Create(path), ZipArchiveMode.Create); foreach (var file in files) { using var writer = new StreamWriter(archive.CreateEntry(file.Name).Open()); writer.Write(file.Text); } }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("启动准备断言失败"); }
    private static void Throws<T>(Action action) where T : Exception { try { action(); } catch (T) { return; } throw new Exception("未拒绝 " + typeof(T).Name); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new Exception("未拒绝 " + typeof(T).Name); }
}
