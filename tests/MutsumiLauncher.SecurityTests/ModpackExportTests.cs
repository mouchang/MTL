using System.IO;
using System.IO.Compression;
using System.Text.Json;
using MutsumiLauncher.Services;

internal static class ModpackExportTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        if (memoryOnly) return;

        check("导出的 mrpack 给任意命名实例写正确的游戏版本和 Fabric 加载器版本", () =>
        {
            var originalEnv = Environment.GetEnvironmentVariable("MTL_GAME_DIR");
            var temp = Path.Combine(root, "export-fixture-" + Guid.NewGuid().ToString("N"));
            var versionDir = Path.Combine(temp, ".minecraft", "versions", "BlockMember 26.3");
            Directory.CreateDirectory(versionDir);

            // 复现：合并后的实例 inheritsFrom 已去掉，名字也不是标准的 fabric-loader-<ver>-<mc>；
            // 基础版本只在 mtlBaseVersion，加载器版本在 libraries 里。
            File.WriteAllText(Path.Combine(versionDir, "BlockMember 26.3.json"), """
            {"id":"BlockMember 26.3","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","mtlBaseVersion":"26.3","libraries":[{"name":"net.fabricmc:fabric-loader:0.20.1"}]}
            """);

            try
            {
                Environment.SetEnvironmentVariable("MTL_GAME_DIR", temp);
                GamePaths.Reload();
                var output = Path.Combine(temp, "pack.mrpack");
                var options = new ModpackExporter.ExportOptions("BlockMember 26.3", "BlockMember 26.3", "1.0.0",
                    false, false, false, false, false, false);
                ModpackExporter.ExportAsync(options, output).GetAwaiter().GetResult();

                using (var archive = ZipFile.OpenRead(output))
                {
                    var entry = archive.GetEntry("modrinth.index.json")!;
                    using var stream = entry.Open();
                    using var document = JsonDocument.Parse(stream);
                    var dependencies = document.RootElement.GetProperty("dependencies");
                    if (dependencies.GetProperty("minecraft").GetString() != "26.3"
                        || dependencies.GetProperty("fabric-loader").GetString() != "0.20.1")
                        throw new InvalidOperationException("导出的依赖不正确：" + dependencies.GetRawText());
                }

                using (var archive = ZipFile.OpenRead(output))
                {
                    var plan = PackImportPlan.ReadAsync(archive, output, default).GetAwaiter().GetResult();
                    if (plan.Minecraft != "26.3" || plan.Fabric != "0.20.1" || plan.Forge is not null)
                        throw new InvalidOperationException("导出包无法还原为有效的导入计划。");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("MTL_GAME_DIR", originalEnv);
                GamePaths.Reload();
            }
        });
    }
}