using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MutsumiLauncher.Services;

public enum LoaderKind
{
    Forge,
    NeoForge,
}

/// <summary>Forge / NeoForge 安装：下载官方安装器并在临时目录执行 --installClient，再合并结果。</summary>
public sealed class ForgeLoader
{
    private static readonly HttpClient Http = HttpUtil.Create(TimeSpan.FromMinutes(10));

    private const string NeoForgeOriginBase = "https://maven.neoforged.net";

    /// <summary>NeoForge 官方 maven 国内直连不通，走 Cloudflare 反代（路径：/&lt;host&gt;/&lt;path&gt;）。</summary>
    private const string NeoForgeCdnBase = "https://mtl.dpdns.org/maven.neoforged.net";

    private static string NeoForgeVersionListUrl(string baseUrl)
        => $"{baseUrl}/api/maven/versions/releases/net/neoforged/neoforge";

    private static string NeoForgeInstallerUrl(string baseUrl, string version)
        => $"{baseUrl}/releases/net/neoforged/neoforge/{version}/neoforge-{version}-installer.jar";

    public static async Task<IReadOnlyList<string>> GetVersionsAsync(LoaderKind kind, string gameVersion,
        CancellationToken cancellationToken = default)
    {
        return kind == LoaderKind.Forge
            ? await GetForgeVersionsAsync(gameVersion, cancellationToken)
            : await GetNeoForgeVersionsAsync(gameVersion, cancellationToken);
    }

    private static async Task<IReadOnlyList<string>> GetForgeVersionsAsync(string gameVersion,
        CancellationToken cancellationToken)
    {
        var xml = await Http.GetStringAsync(
            "https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml", cancellationToken);

        var document = XDocument.Parse(xml);
        var prefix = gameVersion + "-";

        return document.Descendants("version")
            .Select(node => node.Value.Trim())
            .Where(value => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(value => value[prefix.Length..])
            .Distinct()
            .OrderByDescending(ParseVersion)
            .ToList();
    }

    private static async Task<IReadOnlyList<string>> GetNeoForgeVersionsAsync(string gameVersion,
        CancellationToken cancellationToken)
    {
        var json = await GetStringWithFallbackAsync(
            NeoForgeVersionListUrl(NeoForgeCdnBase),
            NeoForgeVersionListUrl(NeoForgeOriginBase), cancellationToken);

        using var document = JsonDocument.Parse(json);
        var prefix = NeoForgePrefix(gameVersion);
        if (string.IsNullOrEmpty(prefix)) return [];

        return document.RootElement.GetProperty("versions")
            .EnumerateArray()
            .Select(element => element.GetString() ?? string.Empty)
            .Where(value => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .OrderByDescending(ParseVersion)
            .ToList();
    }

    /// <summary>1.21.1 → 21.1.；1.20.4 → 20.4.；1.20.1 → 47.（NeoForge 特例）。</summary>
    private static string NeoForgePrefix(string gameVersion)
    {
        // NeoForge 老版本特例：1.20.1 用 47.x
        if (gameVersion == "1.20.1") return "47.";

        var parts = gameVersion.Split('.');

        // 1.21.1 → 21.1.；26.3 这类新版本号 → 26.3.0.
        if (parts.Length >= 3)
            return $"{parts[1]}.{parts[2]}.";

        if (parts.Length == 2)
            return parts[0] == "1" ? $"{parts[1]}.0." : $"{parts[0]}.{parts[1]}.0.";

        return string.Empty;
    }

    private static double ParseVersion(string version)
    {
        var main = version.Split('-')[0];
        var parts = main.Split('.');
        double result = 0;

        for (var i = 0; i < Math.Min(parts.Length, 4); i++)
        {
            if (!double.TryParse(parts[i], out var number)) number = 0;
            result = result * 100 + number;
        }

        return result;
    }

    public async Task<string> InstallAsync(LoaderKind kind, string gameVersion, string loaderVersion,
        IProgress<InstallProgress>? progress = null, string? instanceName = null,
        CancellationToken cancellationToken = default, string? baseVersionId = null)
    {
        // 临时目录放在游戏目录里，不再往 C 盘的 %TEMP% 写
        using var operation = DataOperationGate.EnterOperation();
        SafePaths.FileName(gameVersion);
        SafePaths.FileName(loaderVersion);
        if (!string.IsNullOrWhiteSpace(instanceName)) SafePaths.FileName(instanceName.Trim());
        Directory.CreateDirectory(GamePaths.TempDir);
        var temp = Path.Combine(GamePaths.TempDir, "loader-" + Guid.NewGuid().ToString("N"));
        var vanillaId = baseVersionId ?? gameVersion;
        var vanillaDir = ManifestPaths.VersionDirectory(GamePaths.VersionsDir, vanillaId);
        using var sourceInstance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, vanillaDir);
        using var targetInstance = string.IsNullOrWhiteSpace(instanceName) ? null :
            InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, InstanceService.DirFor(instanceName.Trim()));
        var vanillaJson = Path.Combine(vanillaDir, $"{vanillaId}.json");
        if (!File.Exists(vanillaJson))
            throw new InvalidOperationException($"请先安装原版 {gameVersion}");

        Directory.CreateDirectory(temp);

        try
        {
            progress?.Report(new InstallProgress(3, "准备安装环境…"));

            // 1. 临时游戏目录
            var tempVanilla = Path.Combine(temp, "versions", gameVersion);
            CopyDirectory(vanillaDir, tempVanilla);
            if (vanillaId != gameVersion)
            {
                File.Move(Path.Combine(tempVanilla, vanillaId + ".json"), Path.Combine(tempVanilla, gameVersion + ".json"));
                File.Move(Path.Combine(tempVanilla, vanillaId + ".jar"), Path.Combine(tempVanilla, gameVersion + ".jar"));
                var profilePath = Path.Combine(tempVanilla, gameVersion + ".json");
                var profile = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(profilePath))!.AsObject();
                profile["id"] = gameVersion;
                File.WriteAllText(profilePath, profile.ToJsonString());
            }
            await File.WriteAllTextAsync(Path.Combine(temp, "launcher_profiles.json"),
                "{\"profiles\":{},\"settings\":{},\"version\":\"3\"}", cancellationToken);

            // 2. 下载安装器
            progress?.Report(new InstallProgress(8, "下载安装器…"));
            var installer = Path.Combine(temp, "installer.jar");

            if (kind == LoaderKind.Forge)
            {
                await DownloadAsync(DownloadSources.ForgeInstaller(gameVersion, loaderVersion), installer,
                    cancellationToken);

                // 不再改写安装器 jar：Forge 47.x 会校验自身内容，改过就直接
                // 「A problem installing was detected」。改成给安装器传代理参数。
            }
            else
            {
                try
                {
                    await DownloadAsync(NeoForgeInstallerUrl(NeoForgeCdnBase, loaderVersion), installer,
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    AppLog.Error(ex, "neoforge cdn installer");
                    await DownloadAsync(NeoForgeInstallerUrl(NeoForgeOriginBase, loaderVersion), installer,
                        cancellationToken);
                }

                // 同样不改写 jar（会破坏安装器自身的校验），只传代理参数
            }

            // 3. 选 Java
            var java = await PickJavaAsync(gameVersion);
            if (java is null) throw new InvalidOperationException("没有可用的 Java 运行时");

            // 4. 运行安装器
            progress?.Report(new InstallProgress(20,
                $"运行安装器（可能需要几分钟）…"));
            var log = await RunInstallerAsync(java.ExecutablePath, installer, temp, progress, cancellationToken);

            // 5. 合并结果
            progress?.Report(new InstallProgress(80, "合并安装结果…"));
            var versionsRoot = Path.Combine(temp, "versions");
            var produced = Directory.Exists(versionsRoot)
                ? Directory.GetDirectories(versionsRoot)
                    .Where(dir => !Path.GetFileName(dir).Equals(gameVersion, StringComparison.OrdinalIgnoreCase))
                    .ToList()
                : [];

            if (produced.Count == 0)
                throw new InvalidOperationException("安装器没有生成版本目录：\n" + Tail(log));

            var id = Path.GetFileName(produced[0]);
            var finalName = string.IsNullOrWhiteSpace(instanceName) ? id : instanceName.Trim();
            using var finalInstance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, InstanceService.DirFor(finalName));
            var finalDir = ManifestPaths.VersionDirectory(GamePaths.VersionsDir, finalName);
            CopyDirectory(produced[0], finalDir);

            if (!finalName.Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                var oldJson = Path.Combine(finalDir, $"{id}.json");
                var newJson = Path.Combine(finalDir, $"{finalName}.json");
                if (File.Exists(oldJson))
                {
                    var text = await File.ReadAllTextAsync(oldJson, cancellationToken);
                    File.Delete(oldJson);
                    File.WriteAllText(newJson, text.Replace($"\"id\": \"{id}\"", $"\"id\": \"{finalName}\""));
                }

                id = finalName;
            }

            var tempLibraries = Path.Combine(temp, "libraries");
            if (Directory.Exists(tempLibraries))
                CopyDirectory(tempLibraries, GamePaths.LibrariesDir);

            progress?.Report(new InstallProgress(100, $"已安装 {id}"));
            AppLog.Info($"{(kind == LoaderKind.Forge ? "forge" : "neoforge")} installed: {id}");
            return id;
        }
        finally
        {
            try
            {
                Directory.Delete(temp, true);
            }
            catch
            {
                // 临时目录清理失败不影响结果
            }
        }
    }

    private static async Task<string> RunInstallerAsync(string java, string installer, string workingDir,
        IProgress<InstallProgress>? progress, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(java)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        // 安装器是独立 JVM，自己的 HttpClient/HttpURLConnection 不会用启动器的路由。
        // 给它塞代理参数，凡是开了 Clash 之类本机代理的用户都能正常装。
        if (await HttpUtil.DetectProxyAsync(cancellationToken) is { } proxy)
        {
            startInfo.ArgumentList.Add($"-Dhttp.proxyHost={proxy.Host}");
            startInfo.ArgumentList.Add($"-Dhttp.proxyPort={proxy.Port}");
            startInfo.ArgumentList.Add($"-Dhttps.proxyHost={proxy.Host}");
            startInfo.ArgumentList.Add($"-Dhttps.proxyPort={proxy.Port}");
            startInfo.ArgumentList.Add("-Djava.net.useSystemProxies=true");

            AppLog.Info($"forge installer: 使用代理 {proxy.Host}:{proxy.Port}");
        }

        startInfo.ArgumentList.Add("-jar");
        startInfo.ArgumentList.Add(installer);
        startInfo.ArgumentList.Add("--installClient");
        startInfo.ArgumentList.Add(workingDir);

        using var process = new Process { StartInfo = startInfo };
        var output = new StringBuilder();

        // 安装器会一行行打印 Downloading / Extracting，拿它当进度源：
        // 每行推进一点，进度条就不会一直停在 20% 不动
        var lines = 0;

        void OnLine(string? line)
        {
            if (line is null) return;

            output.AppendLine(line);

            if (!line.Contains("Downloading", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("Extracting", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("Install", StringComparison.OrdinalIgnoreCase)) return;

            lines++;

            // 20% ~ 75% 之间缓慢推进，实际完成后再跳到后面
            var percent = Math.Min(75, 20 + lines * 0.5);
            progress?.Report(new InstallProgress(percent, $"安装 Forge（已处理 {lines} 个文件）…"));
        }

        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await process.WaitForExitAsync(cancellationToken);

        if (process.ExitCode != 0)
        {
            // 安装器把真正的下载错误写进同目录的 installer.log，stdout 里只有崩溃摘要
            var logTail = await TryReadInstallerLogAsync(workingDir, cancellationToken);
            var full = output.ToString();

            // 完整输出进日志：崩溃报告常常把真正的异常夹在中间
            AppLog.Info("forge installer output:\n" + full + logTail);

            throw new InvalidOperationException(
                $"安装器退出码 {process.ExitCode}：\n{Head(full)}{Tail(full)}{logTail}");
        }

        return output.ToString();
    }

    /// <summary>安装器崩溃时把 installer.log 的尾部带上，省得再去翻临时目录。</summary>
    private static async Task<string> TryReadInstallerLogAsync(string workingDir,
        CancellationToken cancellationToken)
    {
        try
        {
            var path = Path.Combine(workingDir, "installer.log");
            if (!File.Exists(path)) return string.Empty;

            var text = await File.ReadAllTextAsync(path, cancellationToken);

            return "\n---- installer.log ----\n" + Tail(text);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static Task<JavaRuntime?> PickJavaAsync(string gameVersion)
        => JavaSelector.PickAsync(gameVersion);

    /// <summary>
    /// 把安装器 jar 内 JSON 里的 maven.neoforged.net 地址替换成 CDN，
    /// 这样安装器自身下载依赖时也走 CDN（无需代理）。
    /// </summary>
    private static async Task PatchInstallerHostsAsync(string jarPath, string cdnBaseUrl,
        string[] hosts, CancellationToken cancellationToken)
    {
        // 不能在 Update 模式下原地删改条目：删一个会打乱其它条目的偏移，
        // 之前生成的 jar 虽然能启动，但安装器读内部配置时直接失败（表现为秒退）。
        // 改成：全部读进内存 → 写一个新 jar → 原子替换。
        var entries = new List<(string Name, byte[] Data)>();
        var patchedCount = 0;

        using (var source = ZipFile.OpenRead(jarPath))
        {
            foreach (var entry in source.Entries)
            {
                using var stream = entry.Open();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken);

                var data = buffer.ToArray();

                if (entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    var text = Encoding.UTF8.GetString(data);
                    var patched = text;

                    // 只替换「主机名」部分：JSON 里的 URL 形态各不相同
                    //（https://host、https:\/\/host 都出现过），
                    // 但替换目标不能再带协议头，否则会变成 https://https://…
                    var mirror = cdnBaseUrl
                        .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
                        .Replace("http://", "", StringComparison.OrdinalIgnoreCase)
                        .TrimEnd('/');

                    foreach (var host in hosts)
                        patched = patched.Replace(host, mirror, StringComparison.OrdinalIgnoreCase);

                    if (patched != text)
                    {
                        data = Encoding.UTF8.GetBytes(patched);
                        patchedCount++;
                    }
                }

                entries.Add((entry.FullName, data));
            }
        }

        var temp = jarPath + ".patched";

        using (var target = ZipFile.Open(temp, ZipArchiveMode.Create))
        {
            foreach (var (name, data) in entries)
            {
                var entry = target.CreateEntry(name, CompressionLevel.Optimal);

                await using var stream = entry.Open();
                await stream.WriteAsync(data, cancellationToken);
            }
        }

        File.Move(temp, jarPath, overwrite: true);

        AppLog.Info($"neoforge installer patched: {patchedCount} entries");
    }

    private static async Task<string> GetStringWithFallbackAsync(string primary, string fallback,
        CancellationToken cancellationToken)
    {
        try
        {
            return await Http.GetStringAsync(primary, cancellationToken);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "cdn request");
            return await Http.GetStringAsync(fallback, cancellationToken);
        }
    }

    private static async Task DownloadAsync(IReadOnlyList<DownloadEndpoint> endpoints, string target,
        CancellationToken cancellationToken)
    {
        await DownloadEngine.DownloadAsync(endpoints, target, null, null, null, cancellationToken);
    }

    private static async Task DownloadAsync(string url, string target, CancellationToken cancellationToken)
    {
        await DownloadEngine.DownloadAsync(new[] { url }, target, null, null, null, cancellationToken);
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);

        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(directory.Replace(source, target, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = file.Replace(source, target, StringComparison.OrdinalIgnoreCase);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    /// <summary>输出开头若干行——真正的异常往往在最前面。</summary>
    private static string Head(string text, int lines = 25)
        => string.Join(Environment.NewLine,
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(lines)) + "\n…\n";

    private static string Tail(string text, int lines = 12)
        => string.Join(Environment.NewLine,
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(lines));
}
