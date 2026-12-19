using System.IO;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class ExternalSourceTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        if (memoryOnly) return;
        string Fixture()
        {
            var directory = Path.Combine(root, "external-source-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return directory;
        }
        void Put(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        void Assert(bool value) { if (!value) throw new InvalidOperationException("外部引用断言失败"); }
        void Reject(string rootPath, string version, string versions)
        {
            var result = ExternalSourceService.CreateShadowCore(rootPath, version, versions, (_, _) => true, out var error);
            if (result is not null || string.IsNullOrWhiteSpace(error)) throw new Exception("损坏的外部继承链未被拒绝");
        }
        check("外部引用继承循环在创建文件前拒绝", () =>
        {
            var rootPath = Fixture(); var versions = Path.Combine(rootPath, "target", "versions");
            Put(Path.Combine(rootPath, "versions", "child", "child.json"), "{\"inheritsFrom\":\"parent\"}");
            Put(Path.Combine(rootPath, "versions", "parent", "parent.json"), "{\"inheritsFrom\":\"child\"}");
            Reject(rootPath, "child", versions);
            Assert(!Directory.Exists(versions));
        });
        check("外部引用继承深度有界且预检不留下父目录", () =>
        {
            var rootPath = Fixture(); var versions = Path.Combine(rootPath, "target", "versions");
            for (var i = 0; i <= 33; i++) Put(Path.Combine(rootPath, "versions", "v" + i, "v" + i + ".json"), i == 33 ? "{}" : "{\"inheritsFrom\":\"v" + (i + 1) + "\"}");
            Reject(rootPath, "v0", versions);
            Assert(!Directory.Exists(versions));
        });
        check("外部引用缺失及格式错误父版本不产生影子实例", () =>
        {
            foreach (var parentJson in new[] { "missing", "[]", "{\"inheritsFrom\":7}" })
            {
                var rootPath = Fixture(); var versions = Path.Combine(rootPath, "target", "versions");
                Put(Path.Combine(rootPath, "versions", "child", "child.json"), "{\"inheritsFrom\":\"parent\"}");
                if (parentJson != "missing") Put(Path.Combine(rootPath, "versions", "parent", "parent.json"), parentJson);
                Reject(rootPath, "child", versions);
                Assert(!Directory.Exists(versions));
            }
        });
        check("外部引用父jar链接失败回滚本次创建且保留源", () =>
        {
            var rootPath = Fixture(); var versions = Path.Combine(rootPath, "target", "versions");
            Put(Path.Combine(rootPath, "versions", "child", "child.json"), "{\"inheritsFrom\":\"parent\"}");
            Put(Path.Combine(rootPath, "versions", "parent", "parent.json"), "{}");
            Put(Path.Combine(rootPath, "versions", "parent", "parent.jar"), "external-client");
            var result = ExternalSourceService.CreateShadowCore(rootPath, "child", versions, (_, _) => false, out var error);
            Assert(result is null && !string.IsNullOrWhiteSpace(error));
            Assert(!Directory.Exists(Path.Combine(versions, "ref-child")) && !Directory.Exists(Path.Combine(versions, "parent")));
            Assert(File.ReadAllText(Path.Combine(rootPath, "versions", "parent", "parent.jar")) == "external-client");
        });
        check("外部引用成功写入原子profile标记和实际创建父链", () =>
        {
            var rootPath = Fixture(); var versions = Path.Combine(rootPath, "target", "versions");
            Put(Path.Combine(rootPath, "versions", "child", "child.json"), "{\"inheritsFrom\":\"parent\"}");
            Put(Path.Combine(rootPath, "versions", "parent", "parent.json"), "{}");
            var result = ExternalSourceService.CreateShadowCore(rootPath, "child", versions, (_, _) => true, out var error);
            Assert(result == "ref-child" && error is null);
            using var marker = JsonDocument.Parse(File.ReadAllText(Path.Combine(versions, "ref-child", ".mtl-ref.json")));
            Assert(marker.RootElement.GetProperty("CreatedAncestors").EnumerateArray().Select(value => value.GetString()).SequenceEqual(["parent"]));
            Assert(File.Exists(Path.Combine(versions, "parent", "parent.json")) && File.Exists(Path.Combine(versions, "ref-child", "ref-child.json")));
        });
        check("外部影子名净化后再通过路径边界", () =>
        {
            var rootPath = Fixture(); var versions = Path.Combine(rootPath, "target", "versions");
            Put(Path.Combine(rootPath, "versions", "1.20.4-forge", "1.20.4-forge.json"), "{}");
            Assert(ExternalSourceService.CreateShadowCore(rootPath, "1.20.4-forge", versions, (_, _) => true, out _) == "ref-1.20.4-forge");
            Assert(!Directory.Exists(Path.Combine(rootPath, "versions", "ref-1.20.4-forge")));
        });
        check("父版本依赖按inheritsFrom精确匹配并忽略损坏profile", () =>
        {
            var versions = Fixture();
            Put(Path.Combine(versions, "malformed", "malformed.json"), "{");
            Put(Path.Combine(versions, "unrelated", "unrelated.json"), "{\"description\":\"parent\"}");
            Assert(!ExternalSourceService.IsAncestorUsed(versions, "parent"));
            Put(Path.Combine(versions, "child", "child.json"), "{\"inheritsFrom\":\"parent\"}");
            Assert(ExternalSourceService.IsAncestorUsed(versions, "parent"));
            Assert(!ExternalSourceService.IsAncestorUsed(versions, "parent-extra"));
        });
    }
}
