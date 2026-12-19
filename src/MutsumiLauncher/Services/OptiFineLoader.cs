using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace MutsumiLauncher.Services;

/// <summary>BMCLAPI 的 OptiFine 条目，例如 type=HD_U、patch=J1 → OptiFine_1.21.1_HD_U_J1.jar。</summary>
public sealed record OptiFineBuild(string Type, string Patch, string FileName)
{
    /// <summary>界面上显示的版本号，例如 HD_U_J1。</summary>
    public string Display => string.IsNullOrEmpty(Patch) ? Type : $"{Type}_{Patch}";

    public bool IsPreview => FileName.StartsWith("preview_", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// OptiFine 安装：调用官方安装器的命令行入口（optifine.Installer），
/// 把 APPDATA 指到临时目录，让安装器只在临时 .minecraft 里生成版本与依赖。
/// </summary>
public sealed class OptiFineLoader
{
    private static readonly HttpClient Http = HttpUtil.Create(TimeSpan.FromMinutes(5));

    private const string MavenBase = DownloadSources.Bmclapi + "/maven/com/optifine";

    /// <summary>列出某个游戏版本可用的 OptiFine（正式版在前，预览版在后）。</summary>
    public static async Task<IReadOnlyList<OptiFineBuild>> GetVersionsAsync(string gameVersion,
        CancellationToken cancellationToken = default)
    {
        var url = $"{DownloadSources.Bmclapi}/optifine/{Uri.EscapeDataString(gameVersion)}";
        var json = await Http.GetStringAsync(url, cancellationToken);

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];

        var builds = new List<OptiFineBuild>();

        foreach (var item in document.RootElement.EnumerateArray())
        {
            var fileName = ReadString(item, "filename");
            var type = ReadString(item, "type");
            var patch = ReadString(item, "patch");

            if (string.IsNullOrWhiteSpace(fileName)) continue;
            if (string.IsNullOrWhiteSpace(type)) continue;
            if (!fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;

            builds.Add(new OptiFineBuild(type, patch, fileName));
        }

        return builds
            .DistinctBy(build => build.FileName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(build => build.IsPreview ? 1 : 0)
            .ToList();
    }

    /// <summary>安装 OptiFine，返回生成的版本 ID。基础原版必须已安装。</summary>
    public async Task<string> InstallAsync(string gameVersion, OptiFineBuild build,
        IProgress<InstallProgress>? progress = null, string? instanceName = null,
        CancellationToken cancellationToken = default, string? baseVersionId = null)
    {
        using var operation = DataOperationGate.EnterOperation();
        var vanillaId = baseVersionId ?? gameVersion;
        var vanillaDir = ManifestPaths.VersionDirectory(GamePaths.VersionsDir, vanillaId);
        SafePaths.FileName(build.FileName);
        if (!string.IsNullOrWhiteSpace(instanceName)) SafePaths.FileName(instanceName.Trim());
        using var sourceInstance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, vanillaDir);
        using var targetInstance = string.IsNullOrWhiteSpace(instanceName) ? null :
            InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, InstanceService.DirFor(instanceName.Trim()));
        var vanillaJson = Path.Combine(vanillaDir, $"{vanillaId}.json");
        if (!File.Exists(vanillaJson))
            throw new InvalidOperationException($"请先安装原版 {gameVersion}");

        // 临时目录放在游戏目录里，不再往 C 盘的 %TEMP% 写
        Directory.CreateDirectory(GamePaths.TempDir);
        var temp = Path.Combine(GamePaths.TempDir, "optifine-" + Guid.NewGuid().ToString("N"));
        var minecraft = Path.Combine(temp, ".minecraft");
        var installer = ManifestPaths.DownloadFile(minecraft, build.FileName);
        var preserveTemp = false;

        try
        {
            progress?.Report(new InstallProgress(3, "准备安装环境…"));

            // 安装器只认识 .minecraft 结构：版本目录 + launcher_profiles.json
            var tempVanilla = Path.Combine(minecraft, "versions", gameVersion);
            InstallationTransaction.CopyTree(vanillaDir, tempVanilla, cancellationToken);
            InstallationTransaction.RenameProfile(tempVanilla, vanillaId, gameVersion);
            await File.WriteAllTextAsync(Path.Combine(minecraft, "launcher_profiles.json"),
                "{\"profiles\":{},\"settings\":{},\"version\":\"3\"}", cancellationToken);

            progress?.Report(new InstallProgress(10, "下载 OptiFine 安装器…"));
            await DownloadInstallerAsync(gameVersion, build, installer, cancellationToken);

            var java = await JavaSelector.PickAsync(gameVersion, cancellationToken, detail: JsonSerializer.Deserialize<VersionDetail>(File.ReadAllText(vanillaJson)));
            if (java is null) throw new InvalidOperationException("没有可用的 Java 运行时");

            progress?.Report(new InstallProgress(25, "运行 OptiFine 安装器（打补丁中）…"));
            var log = await RunInstallerAsync(java.ExecutablePath, installer, minecraft, temp,
                cancellationToken);

            var versionsRoot = Path.Combine(minecraft, "versions");
            var produced = Directory.Exists(versionsRoot)
                ? Directory.GetDirectories(versionsRoot)
                    .Where(dir => !Path.GetFileName(dir)
                        .Equals(gameVersion, StringComparison.OrdinalIgnoreCase))
                    .ToList()
                : [];

            if (produced.Count == 0)
                throw new InvalidOperationException("OptiFine 安装器没有生成版本目录：\n" + Tail(log));

            var producedDir = produced[0];
            var producedId = Path.GetFileName(producedDir);

            progress?.Report(new InstallProgress(80, "复制 OptiFine 依赖…"));
            var libraries = Path.Combine(minecraft, "libraries");
            if (Directory.Exists(libraries)) InstallationTransaction.CopyTree(libraries, GamePaths.LibrariesDir, cancellationToken, shared: true);

            var finalName = string.IsNullOrWhiteSpace(instanceName) ? producedId : instanceName.Trim();
            using var finalInstance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, InstanceService.DirFor(finalName));
            using var transaction = new InstallationTransaction(GamePaths.VersionsDir, finalName);
            InstallationTransaction.CopyTree(producedDir, transaction.DirectoryPath, cancellationToken);
            InstallationTransaction.RenameProfile(transaction.DirectoryPath, producedId, finalName);
            ManifestPaths.ValidateVersion(JsonSerializer.Deserialize<VersionDetail>(File.ReadAllText(Path.Combine(transaction.DirectoryPath, finalName + ".json")))!, GamePaths.LibrariesDir, GamePaths.AssetsDir);
            transaction.Commit(cancellationToken);

            progress?.Report(new InstallProgress(92, "OptiFine 安装完成"));
            AppLog.Info($"optifine installed: {finalName} ({build.FileName})");
            return finalName;
        }
        catch (ProcessCleanupException) { preserveTemp = true; throw; }
        finally
        {
            try
            {
                if (!preserveTemp) Directory.Delete(temp, true);
            }
            catch
            {
                // 临时目录清理失败不影响结果
            }
        }
    }

    private static async Task DownloadInstallerAsync(string gameVersion, OptiFineBuild build,
        string target, CancellationToken cancellationToken)
    {
        // 主路径走 BMCLAPI 的 optifine 转发（会 302 到 maven），失败再用 maven 直链
        var endpoints = new[]
        {
            $"{DownloadSources.Bmclapi}/optifine/{Uri.EscapeDataString(gameVersion)}" +
            $"/{Uri.EscapeDataString(build.Type)}/{Uri.EscapeDataString(build.Patch)}",
            $"{MavenBase}/{Uri.EscapeDataString(gameVersion)}/{Uri.EscapeDataString(build.FileName)}",
        };

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await DownloadEngine.DownloadAsync(endpoints, target, null, null, null, cancellationToken);
    }

    /// <summary>
    /// 安装器的 getWorkingDirectory() 在 Windows 上是 %APPDATA%\\.minecraft，
    /// 所以把子进程的 APPDATA 指到临时目录，改动不会落到用户真实的 .minecraft。
    /// </summary>
    private static async Task<string> RunInstallerAsync(string java, string installer, string workingDir,
        string appData, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(java)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        startInfo.Environment["APPDATA"] = appData;

        // 安装器出错时会弹 Swing 对话框，headless 让它直接抛异常退出而不是卡住
        startInfo.ArgumentList.Add("-Djava.awt.headless=true");
        startInfo.ArgumentList.Add("-cp");
        startInfo.ArgumentList.Add(installer);
        startInfo.ArgumentList.Add("optifine.Installer");

        var result = await InstallerProcess.RunAsync(startInfo, TimeSpan.FromMinutes(10), cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"OptiFine 安装器退出码 {result.ExitCode}：\n{Tail(result.Output)}");

        return result.Output;
    }

    private static string ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string Tail(string text, int lines = 12)
        => string.Join(Environment.NewLine,
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(lines));
}
