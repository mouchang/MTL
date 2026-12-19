using System.IO;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class BoundaryTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Assert(bool value) { if (!value) throw new InvalidOperationException("断言失败"); }
        void Reject(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return; }
            throw new Exception("危险输入/失败未被拒绝");
        }
        string Fixture()
        {
            var directory = Path.Combine(root, "boundary-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return directory;
        }
        void Put(string directory, string name, string text)
        {
            var path = Path.Combine(directory, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        foreach (var url in new[] { "https://example.com/a?x=1&y=2", "http://example.com/中文", "minecraft://example.com/a" })
            check("直接 ShellExecute 合法 URI " + url, () =>
            {
                var info = UrlLauncher.CreateStartInfo(url);
                Assert(info.UseShellExecute && info.ArgumentList.Count == 0 && info.Arguments.Length == 0);
                Assert(info.FileName.StartsWith(url.Split(':')[0] + "://", StringComparison.Ordinal));
            });
        foreach (var url in new[] { "https://example.com/\" & calc & \"", "https://example.com/\nabc", "https-not-a-uri", "file:///C:/evil.exe", "javascript:alert(1)", "cmd.exe", "https:///bad", "https://user:password@example.com", "" })
            check("拒绝危险外部链接 " + url.Replace('\n', ' '), () => Reject(() => UrlLauncher.CreateStartInfo(url)));
        foreach (var name in new[] { "../evil.jar", "C:/evil.jar", "file:stream", "mods/evil.jar", "NUL.jar", "x.", "x " })
            check("下载文件边界 " + name, () => Reject(() => ManifestPaths.DownloadFile(root, name)));
        foreach (var hash in new[] { "../bad", new string('x', 40), new string('a', 39), new string('a', 41) })
            check("拒绝资源对象非法哈希 " + hash[..Math.Min(10, hash.Length)], () => Reject(() => ManifestPaths.AssetObject(root, hash)));
        check("合法 SHA1 对象路径", () => Assert(ManifestPaths.AssetObject(root, new string('a', 40)).EndsWith(new string('a', 40))));
        check("拒绝继承版本路径", () => Reject(() => ManifestPaths.ValidateVersion(new VersionDetail { Id = "fixture", InheritsFrom = "../other" }, root, root)));
        check("拒绝资源索引路径", () => Reject(() => ManifestPaths.ValidateVersion(new VersionDetail { Id = "fixture", AssetIndex = new() { Id = "../index" } }, root, root)));
        check("拒绝库路径穿越", () => Reject(() => ManifestPaths.ValidateVersion(new VersionDetail
        {
            Id = "fixture", Libraries = [new() { Downloads = new() { Artifact = new() { Path = "../outside.jar" } } }]
        }, root, root)));
        check("拒绝 native 库路径穿越", () => Reject(() => ManifestPaths.ValidateVersion(new VersionDetail
        {
            Id = "fixture", Libraries = [new() { Downloads = new() { Classifiers = new() { ["natives-windows"] = new() { Path = "C:/outside.jar" } } } }]
        }, root, root)));
        check("拒绝 Maven 坐标路径穿越", () => Reject(() => GameLauncher.MavenPathFromName("group:../evil:1")));
        check("合法 Maven 带分类和扩展名", () => Assert(GameLauncher.MavenPathFromName("org.example:thing:1.0:natives-windows@jar") == "org/example/thing/1.0/thing-1.0-natives-windows.jar"));
        check("NeoForge 普通和 @jar 坐标 classpath 去重且保持顺序", () =>
        {
            var jar = Path.Combine(root, "client.jar");
            var detail = new VersionDetail { Libraries = [
                new() { Name = "com.google.guava:failureaccess:1.0.1" },
                new() { Name = "com.google.guava:failureaccess:1.0.1@jar" },
                new() { Name = "org.example:other:1" }] };
            var paths = GameLauncher.BuildClasspathCore(detail, jar, p => Path.Combine(root, p), _ => true, out var missing).Split(';');
            Assert(missing.Count == 0 && paths.Length == 3 && paths[0] == jar);
            Assert(paths[1].EndsWith("failureaccess-1.0.1.jar") && paths[2].EndsWith("other-1.jar"));
        });
        check("classpath 路径别名去重但不丢弃不同版本", () =>
        {
            var jar = Path.Combine(root, "client.jar");
            var detail = new VersionDetail { Libraries = [
                new() { Name = "org.example:lib:1" }, new() { Name = "org.example:lib:1@jar" },
                new() { Name = "org.example:lib:2" }] };
            var calls = 0;
            var paths = GameLauncher.BuildClasspathCore(detail, jar,
                p => ++calls == 2 ? Path.Combine(root, "alias", "..", p.ToUpperInvariant()) : Path.Combine(root, p),
                _ => true, out var missing).Split(';');
            Assert(missing.Count == 0 && paths.Length == 3 && paths[1].EndsWith("lib-1.jar") && paths[2].EndsWith("lib-2.jar"));
        });
        check("重复缺库只报告一次且不加入 classpath", () =>
        {
            var jar = Path.Combine(root, "client.jar");
            var detail = new VersionDetail { Libraries = [
                new() { Name = "org.example:lib:1" }, new() { Name = "org.example:lib:1@jar" }] };
            Assert(GameLauncher.BuildClasspathCore(detail, jar, p => Path.Combine(root, p), _ => false, out var missing) == jar);
            Assert(missing.SequenceEqual(new[] { "org/example/lib/1/lib-1.jar" }));
        });
        check("客户端自身和 native-only 库不重复加入 classpath", () =>
        {
            var jar = Path.Combine(root, "client.jar");
            var detail = new VersionDetail { Libraries = [
                new() { Name = "org.example:client:1" },
                new() { Name = "org.example:native:1", Downloads = new() { Classifiers = new() { ["natives-windows"] = new() { Path = "native.jar" } } } }] };
            Assert(GameLauncher.BuildClasspathCore(detail, jar, _ => jar, _ => true, out var missing) == jar && missing.Count == 0);
        });
        check("显式 null 配置拒绝", () => Reject(() => AppConfig.Validate(JsonSerializer.Deserialize<AppConfig>("{\"Accounts\":null}")!)));
        check("不完整账号配置拒绝", () => Reject(() => AppConfig.Validate(new AppConfig { Accounts = [new() { Type = null! }] })));
        check("配置 Save 失败抛出而不是静默成功", () =>
        {
            var config = new AppConfig { Accounts = null! };
            Assert(!config.TrySave(out var error) && !string.IsNullOrWhiteSpace(error));
            Reject(config.Save); // 校验先失败，不读取或写入真实配置。
        });
        if (memoryOnly) return;

        check("布局迁移递归合并同名目录并保留源", () =>
        {
            var dir = Fixture();
            Put(dir, "versions/same/source", "source");
            Put(dir, ".minecraft/versions/same/target", "target");
            var committed = false;
            var result = LayoutMigrator.MigrateCore(dir, () => committed = true);
            Assert(result.Ok && committed);
            Assert(File.ReadAllText(Path.Combine(dir, ".minecraft/versions/same/source")) == "source");
            Assert(File.ReadAllText(Path.Combine(dir, ".minecraft/versions/same/target")) == "target");
            Assert(File.Exists(Path.Combine(dir, "versions/same/source")));
        });
        check("布局迁移同名不同内容拒绝且不提交", () =>
        {
            var dir = Fixture();
            Put(dir, "versions/same/file", "source");
            Put(dir, ".minecraft/versions/same/file", "target");
            var result = LayoutMigrator.MigrateCore(dir, () => throw new Exception("不得提交"));
            Assert(!result.Ok);
            Assert(File.ReadAllText(Path.Combine(dir, "versions/same/file")) == "source");
            Assert(File.ReadAllText(Path.Combine(dir, ".minecraft/versions/same/file")) == "target");
        });
        check("布局迁移相同内容和空目录", () =>
        {
            var dir = Fixture();
            Put(dir, "versions/same/file", "same");
            Put(dir, ".minecraft/versions/same/file", "same");
            Directory.CreateDirectory(Path.Combine(dir, "assets/empty"));
            Assert(LayoutMigrator.MigrateCore(dir, () => { }).Ok);
            Assert(Directory.Exists(Path.Combine(dir, ".minecraft/assets/empty")));
        });
        check("布局迁移保存失败回滚所有目标且保留源", () =>
        {
            var dir = Fixture();
            Put(dir, "versions/new/file", "source");
            Put(dir, "libraries/lib", "source-lib");
            Put(dir, ".minecraft/versions/existing/file", "target");
            var result = LayoutMigrator.MigrateCore(dir, () => throw new IOException("fixture persistence failure"));
            Assert(!result.Ok);
            Assert(File.Exists(Path.Combine(dir, "versions/new/file")));
            Assert(File.Exists(Path.Combine(dir, ".minecraft/versions/existing/file")));
            Assert(!Directory.Exists(Path.Combine(dir, ".minecraft/versions/new")));
            Assert(!Directory.Exists(Path.Combine(dir, ".minecraft/libraries")));
        });
        check("布局迁移检测之前复制过的源变化", () =>
        {
            var dir = Fixture();
            Put(dir, "versions/a/file", "old");
            Put(dir, "libraries/lib", "lib");
            var result = LayoutMigrator.MigrateCore(dir, () => throw new Exception("不得提交"), message =>
            {
                if (message.Contains("libraries")) Put(dir, "versions/a/file", "changed");
            });
            Assert(!result.Ok && !Directory.Exists(Path.Combine(dir, ".minecraft")));
            Assert(File.ReadAllText(Path.Combine(dir, "versions/a/file")) == "changed");
        });
        check("布局迁移拒绝目标文件占位", () =>
        {
            var dir = Fixture();
            Put(dir, "versions/a/file", "source");
            Put(dir, ".minecraft/versions", "target");
            Assert(!LayoutMigrator.MigrateCore(dir, () => throw new Exception("不得提交")).Ok);
            Assert(File.ReadAllText(Path.Combine(dir, ".minecraft/versions")) == "target");
        });
        check("布局迁移拒绝目录链接且不触碰外部", () =>
        {
            var dir = Fixture();
            var outside = Fixture();
            Put(outside, "keep", "keep");
            var link = Path.Combine(dir, "versions");
            Directory.CreateSymbolicLink(link, outside);
            try
            {
                Assert(!LayoutMigrator.MigrateCore(dir, () => throw new Exception("不得提交")).Ok);
                Assert(File.ReadAllText(Path.Combine(outside, "keep")) == "keep");
            }
            finally { Directory.Delete(link); }
        });
        check("布局迁移被数据操作拒绝", () =>
        {
            var dir = Fixture();
            using var operation = DataOperationGate.EnterOperation();
            Assert(!LayoutMigrator.MigrateCore(dir, () => throw new Exception("不得提交")).Ok);
        });
        check("下载拒绝目标和 part 文件链接", () =>
        {
            var dir = Fixture();
            var outside = Path.Combine(Fixture(), "keep");
            File.WriteAllText(outside, "keep");
            foreach (var name in new[] { "file.jar", "file.jar.part" })
            {
                var link = Path.Combine(dir, name);
                File.CreateSymbolicLink(link, outside);
                try { Reject(() => ManifestPaths.DownloadFile(dir, "file.jar")); }
                finally { File.Delete(link); }
            }
            Assert(File.ReadAllText(outside) == "keep");
        });
        check("损坏配置无快照不覆写", () =>
        {
            var path = Path.Combine(Fixture(), "config.json");
            File.WriteAllText(path, "{broken");
            Reject(() => ConfigurationStore.Load<AppConfig>(path, AppConfig.Validate));
            Assert(File.ReadAllText(path) == "{broken");
        });
        check("拒绝恢复保持原配置和快照", () =>
        {
            var path = Path.Combine(Fixture(), "config.json");
            ConfigurationStore.Write(path, "{\"PlayerName\":\"fixture\"}");
            File.WriteAllText(path, "broken");
            Reject(() => ConfigurationStore.Load<AppConfig>(path, AppConfig.Validate, _ => false));
            Assert(File.ReadAllText(path) == "broken");
        });
        check("确认恢复并加密隔离原始损坏配置", () =>
        {
            var dir = Fixture();
            var path = Path.Combine(dir, "config.json");
            ConfigurationStore.Write(path, "{\"PlayerName\":\"fixture\"}");
            const string broken = "broken fixture-old-secret";
            File.WriteAllText(path, broken);
            var config = ConfigurationStore.Load<AppConfig>(path, AppConfig.Validate, _ => true);
            Assert(config.PlayerName == "fixture");
            var quarantine = Directory.GetFiles(dir, "*.dpapi").Single();
            Assert(!File.ReadAllText(quarantine).Contains("fixture-old-secret"));
            Assert(SecretProtection.Unprotect(File.ReadAllText(quarantine)) == broken);
        });
        check("损坏恢复快照不得恢复", () =>
        {
            var path = Path.Combine(Fixture(), "config.json");
            File.WriteAllText(path, "broken");
            File.WriteAllText(ConfigurationStore.RecoveryPath(path), "{\"Accounts\":null}");
            Reject(() => ConfigurationStore.Load<AppConfig>(path, AppConfig.Validate, _ => throw new Exception("不得提示恢复")));
            Assert(File.ReadAllText(path) == "broken");
        });
        check("恢复写入受阻时保留主文件和快照，解除占用后可恢复并重新加载", () =>
        {
            var dir = Fixture();
            var path = Path.Combine(dir, "config.json");
            const string token = "fixture-recovery-refresh-token";
            var json = JsonSerializer.Serialize(new AppConfig
            {
                ThemeMode = "dark", SelectedVersion = "fixture-version", Accounts = [new() { RefreshToken = token }],
            });
            ConfigurationStore.Write(path, json);
            var snapshot = ConfigurationStore.RecoveryPath(path);
            File.WriteAllText(path, "broken");

            var prompts = 0;
            bool Confirm(string _) { prompts++; return true; }
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    ConfigurationStore.Load<AppConfig>(path, AppConfig.Validate, Confirm);
                    throw new InvalidOperationException("恢复不应覆盖正在使用的配置文件");
                }
                catch (ConfigurationPersistenceException ex) when (ex.InnerException is IOException or UnauthorizedAccessException) { }
            }
            if (prompts != 1 || File.ReadAllText(path) != "broken" || File.ReadAllText(snapshot) != json)
                throw new InvalidOperationException($"恢复受阻后文件内容或确认次数不符（确认 {prompts} 次）");
            if (Directory.EnumerateFiles(dir, "*.tmp").Any())
                throw new InvalidOperationException("恢复受阻后留下了临时文件");

            ConfigurationStore.Load<AppConfig>(path, AppConfig.Validate, Confirm);
            var reloaded = ConfigurationStore.Load<AppConfig>(path, AppConfig.Validate, Confirm);
            if (prompts != 2 || reloaded.ThemeMode != "dark" || reloaded.SelectedVersion != "fixture-version")
                throw new InvalidOperationException($"重试后没有从主文件加载原设置（确认 {prompts} 次）");
            if (reloaded.Accounts.Single().RefreshToken != token || File.ReadAllText(path).Contains(token))
                throw new InvalidOperationException("恢复后的令牌无法解密或以明文保存");
            if (File.ReadAllText(snapshot) != json)
                throw new InvalidOperationException("恢复流程改动了快照");
        });
        check("配置原子保存失败保留主文件及恢复快照", () =>
        {
            var path = Path.Combine(Fixture(), "config.json");
            ConfigurationStore.Write(path, "{\"PlayerName\":\"old\"}");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Reject(() => ConfigurationStore.Write(path, "{\"PlayerName\":\"new\"}"));
            Assert(File.ReadAllText(path).Contains("old") && File.ReadAllText(ConfigurationStore.RecoveryPath(path)).Contains("old"));
        });
        check("保存新配置恢复快照不含明文令牌", () =>
        {
            var path = Path.Combine(Fixture(), "config.json");
            var json = JsonSerializer.Serialize(new AppConfig { Accounts = [new() { AccessToken = "fixture-secret-only" }] });
            ConfigurationStore.Write(path, json);
            Assert(!File.ReadAllText(ConfigurationStore.RecoveryPath(path)).Contains("fixture-secret-only"));
        });
        check("双目录配置失败不会污染恢复快照", () =>
        {
            var active = Path.Combine(Fixture(), "config.json");
            var pending = Path.Combine(Fixture(), "config.json");
            ConfigurationStore.Write(active, "old-active");
            ConfigurationStore.Write(pending, "old-pending");
            using (File.Open(active, FileMode.Open, FileAccess.Read, FileShare.Read))
                Reject(() => AppConfig.WriteSnapshot(active, pending, "new"));
            Assert(File.ReadAllText(ConfigurationStore.RecoveryPath(pending)) == "old-pending");
            Assert(File.ReadAllText(pending) == "old-pending");
        });
        check("实例设置复用原子写和恢复", () =>
        {
            var path = Path.Combine(Fixture(), "instance.json");
            ConfigurationStore.Write(path, JsonSerializer.Serialize(new InstanceSettings { MemoryMb = 2048, VersionIsolation = true }));
            File.WriteAllText(path, "broken");
            var value = ConfigurationStore.Load<InstanceSettings>(path, _ => { }, _ => true);
            Assert(value.MemoryMb == 2048 && value.VersionIsolation == true);
        });
        check("主配置缺失时询问恢复而非默认覆写", () =>
        {
            var path = Path.Combine(Fixture(), "config.json");
            ConfigurationStore.Write(path, "{\"PlayerName\":\"fixture\"}");
            File.Delete(path);
            Reject(() => ConfigurationStore.Load<AppConfig>(path, AppConfig.Validate, _ => false));
            Assert(!File.Exists(path));
            Assert(ConfigurationStore.Load<AppConfig>(path, AppConfig.Validate, _ => true).PlayerName == "fixture");
        });
        check("首次配置缺失允许默认值", () =>
        {
            var path = Path.Combine(Fixture(), "config.json");
            Assert(ConfigurationStore.Load<AppConfig>(path, AppConfig.Validate).Accounts.Count == 0);
            Assert(!File.Exists(path));
        });

        check("删除没保存过设置的实例不报错（无 instances 目录）", () =>
        {
            // 复现：导入的 / 没改过设置的实例，instances 目录不存在时旧代码的
            // File.Delete(.json.recovery.json) 会抛 DirectoryNotFoundException。
            var originalEnv = Environment.GetEnvironmentVariable("MTL_GAME_DIR");
            var temp = Path.Combine(root, "delete-fixture-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(temp, ".minecraft", "versions", "imported"));
            try
            {
                Environment.SetEnvironmentVariable("MTL_GAME_DIR", temp);
                GamePaths.Reload();
                var dir = Path.Combine(GamePaths.VersionsDir, "imported");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "imported.json"), "{}");
                Assert(!Directory.Exists(InstanceSettings.Dir));

                InstanceService.Delete("imported");

                Assert(!Directory.Exists(dir));
            }
            finally
            {
                Environment.SetEnvironmentVariable("MTL_GAME_DIR", originalEnv);
                GamePaths.Reload();
            }
        });
    }
}