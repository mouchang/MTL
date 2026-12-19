using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MutsumiLauncher.Services;

public sealed record LaunchProgress(double Percent, string Message);

public sealed record LaunchResult(bool Started, string Message, string? LogPath, int ProcessId = 0);

public sealed record LaunchOptions(string PlayerName, string Uuid, string AccessToken, bool IsMicrosoft,
    string Xuid,
    string JavaPath, int MemoryMb, bool VersionIsolation);

/// <summary>准备并启动一个已安装版本：解压 natives、拼 classpath、替换参数、选 Java、拉资源索引。</summary>
public sealed class GameLauncher
{
    private static readonly GameProcessSupervisor Processes = new();

    /// <summary>当前正在运行的游戏进程（供启动面板强制关闭）。</summary>
    public static Process? ActiveProcess => Processes.ActiveProcess;

    /// <summary>最近一次游戏进程的退出码（供启动面板判断是否崩溃）。</summary>
    public static int? LastExitCode => Processes.State.ExitCode;
    internal static GameProcessState ProcessState => Processes.State;

    public static bool KillActive() => Processes.KillActive();

    public static IReadOnlyList<string> InstalledVersions()
        => InstalledVersions(GamePaths.VersionsDir);

    internal static IReadOnlyList<string> InstalledVersions(string versionsDirectory)
    {
        if (!Directory.Exists(versionsDirectory)) return [];

        return Directory.EnumerateDirectories(versionsDirectory)
            .Where(dir => !Path.GetFileName(dir).StartsWith(PackImportTransaction.Prefix, StringComparison.OrdinalIgnoreCase))
            .Where(dir => !Path.GetFileName(dir).StartsWith(InstallationTransaction.Prefix, StringComparison.OrdinalIgnoreCase))
            .Where(dir => File.Exists(Path.Combine(dir, $"{Path.GetFileName(dir)}.json")))
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .OrderByDescending(name => name, NaturalNameComparer.Instance)
            .ToList();
    }

    /// <summary>版本名自然排序：1.9 &lt; 1.21（字符串排序会把 1.9 排在 1.21 前面）。</summary>
    private sealed class NaturalNameComparer : IComparer<string>
    {
        public static readonly NaturalNameComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            var i = 0;
            var j = 0;

            while (i < x.Length && j < y.Length)
            {
                if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
                {
                    var startX = i;
                    while (i < x.Length && char.IsAsciiDigit(x[i])) i++;

                    var startY = j;
                    while (j < y.Length && char.IsAsciiDigit(y[j])) j++;

                    var numberX = x.AsSpan(startX, i - startX).TrimStart('0');
                    var numberY = y.AsSpan(startY, j - startY).TrimStart('0');

                    if (numberX.Length != numberY.Length) return numberX.Length.CompareTo(numberY.Length);

                    var numeric = numberX.SequenceCompareTo(numberY);
                    if (numeric != 0) return numeric;

                    continue;
                }

                var compare = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                if (compare != 0) return compare;

                i++;
                j++;
            }

            return (x.Length - i).CompareTo(y.Length - j);
        }
    }

    public async Task<LaunchResult> LaunchAsync(string id, LaunchOptions options,
        IProgress<LaunchProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LogRedactor.Register(options.AccessToken);
        using var operation = DataOperationGate.EnterOperation();
        var versionDir = ManifestPaths.VersionDirectory(GamePaths.VersionsDir, id);
        var plannedGameDir = options.VersionIsolation || ExternalSourceService.IsReference(id) ? versionDir : GamePaths.Root;
        var reference = ExternalSourceService.GetReference(id);
        using var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, versionDir,
            Path.Combine(plannedGameDir, "saves"), Path.Combine(plannedGameDir, "mods"),
            reference is null ? versionDir : Path.Combine(reference.Root, "versions", reference.Version),
            reference is null ? Path.Combine(plannedGameDir, "saves") : Path.Combine(reference.Root, "saves"),
            reference is null ? Path.Combine(plannedGameDir, "mods") : Path.Combine(reference.Root, "mods"));
        var jsonPath = Path.Combine(versionDir, $"{id}.json");
        if (!File.Exists(jsonPath)) return new LaunchResult(false, $"版本 {id} 还没有安装", null);

        var resolved = await new LaunchProfileResolver(async (version, token) =>
        {
            var path = SafePaths.ResolveFile(ManifestPaths.VersionDirectory(GamePaths.VersionsDir, version), version + ".json");
            var profile = JsonSerializer.Deserialize<VersionDetail>(await File.ReadAllTextAsync(path, token))
                ?? throw new InvalidDataException("版本 JSON 解析失败。");
            return profile;
        }, profile =>
        {
            ManifestPaths.ValidateVersion(profile, GamePaths.LibrariesDir, GamePaths.AssetsDir);
            LaunchDependencies.Plan(profile);
        }).ResolveAsync(id, cancellationToken);
        var detail = resolved.Detail;

        ManifestPaths.ValidateVersion(detail, GamePaths.LibrariesDir, GamePaths.AssetsDir);
        LaunchDependencies.Plan(detail); // 在资源下载、联接修复等写任务之前完成全部依赖声明预检。

        // 引用实例：先修一遍 mods / saves 等目录联接（之前建残或外部目录后加的都能补上）
        var isReference = ExternalSourceService.GetReference(id) is not null;

        if (isReference) ExternalSourceService.EnsureLinks(id);
        var referenceAssets = ExternalSourceService.AssetsDirFor(id);
        var assetsDir = referenceAssets ?? GamePaths.AssetsDir;

        if (detail.AssetIndex is { Url.Length: > 0 } assetIndex && referenceAssets is null)
        {
            progress?.Report(new LaunchProgress(3, "检查资源文件…"));
            IProgress<InstallProgress>? assetProgress = progress is null
                ? null
                : new Progress<InstallProgress>(p =>
                    progress.Report(new LaunchProgress(3 + p.Percent * 0.1, p.Message)));
            await AssetInstaller.EnsureAsync(assetIndex, assetProgress, cancellationToken);
        }

        var jarPath = ExternalSourceService.ResolveClientJar(id, versionDir, detail.InheritsFrom)
                      ?? resolved.Ancestors.Select(parent => ExternalSourceService.ResolveClientJar(id, versionDir, parent)).FirstOrDefault(path => path is not null)
                      ?? Path.Combine(versionDir, $"{id}.jar");
        string ResolveLibrary(string path) => ExternalSourceService.ResolveLibrary(id, path) ?? SafePaths.ResolveFile(GamePaths.LibrariesDir, path);
        var dependencies = new LaunchDependencies(GamePaths.LibrariesDir, ResolveLibrary, DownloadDependencyAsync);
        var missing = (await Task.Run(() => dependencies.EnsureAsync(detail, progress, cancellationToken), cancellationToken)).ToList();
        var classpath = BuildClasspathCore(detail, jarPath, ResolveLibrary, File.Exists, out var missingClasspath);
        missing = missing.Concat(missingClasspath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (!File.Exists(jarPath)) missing.Insert(0, jarPath);

        if (missing.Count > 0)
        {
            var names = string.Join("、", missing.Take(3).Select(Path.GetFileName));
            return new LaunchResult(false,
                ExternalSourceService.GetReference(id) is not null
                    ? $"缺少 {missing.Count} 个依赖文件（如 {names}），引用源里也没找到；" +
                      "请确认原目录里的 libraries 完整，或改用「导入」模式。"
                    : $"缺少 {missing.Count} 个依赖文件（如 {names}），请到下载页重新安装该版本以补全文件。",
                null);
        }

        progress?.Report(new LaunchProgress(17, "解压 natives…"));
        var nativesDir = Path.Combine(versionDir, "natives");
        await Task.Run(() => LaunchNatives.Extract(LaunchDependencies.Plan(detail).Where(file => file.Native)
            .Select(file => ResolveLibrary(file.Path)).ToArray(), nativesDir, cancellationToken), cancellationToken);

        // 引用实例必须用影子目录当游戏目录，否则 mods 联接不生效
        var gameDir = options.VersionIsolation || isReference ? versionDir : GamePaths.Root;
        Directory.CreateDirectory(gameDir);

        // Fabric 会在 .fabric/remappedJars 写重映射后的 jar；临时目录也放到游戏目录，避免系统 TEMP 不可写
        var tempDir = Path.Combine(gameDir, "temp");
        Directory.CreateDirectory(tempDir);

        var remapDir = Path.Combine(gameDir, ".fabric", "remappedJars");
        Directory.CreateDirectory(remapDir);

        // 清理上次异常退出留下的半成品（Fabric 遇到会报 can't delete incompletely remapped files）
        try
        {
            foreach (var stale in Directory.EnumerateFiles(remapDir, "*.tmp", SearchOption.AllDirectories))
            {
                try
                {
                    File.Delete(stale);
                }
                catch
                {
                    // 删不掉就交给 Fabric 处理
                }
            }
        }
        catch
        {
            // 忽略
        }

        GameOptions.EnsureLanguage(gameDir);

        progress?.Report(new LaunchProgress(20, "选择 Java…"));
        var java = await PickJavaAsync(detail, options.JavaPath, progress, cancellationToken,
            InstanceService.GetInfo(id).GameVersion);
        if (java is null) return new LaunchResult(false, "没有可用的 Java，请先安装或指定 Java 路径。", null);

        var arguments = LaunchArguments.Build(detail, id, gameDir, nativesDir, classpath, assetsDir,
            options.PlayerName, options.Uuid, options.AccessToken, options.IsMicrosoft, options.Xuid,
            options.MemoryMb, GamePaths.LibrariesDir);

        var logDir = Path.Combine(GamePaths.Root, "logs");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, $"{id}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");

        progress?.Report(new LaunchProgress(90, "启动游戏…"));

        var startInfo = new ProcessStartInfo(java.ExecutablePath)
        {
            WorkingDirectory = GamePaths.Root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        // 不记录完整参数：第三方 profile 可以把 token 放在任意参数中。
        AppLog.Info($"launch prepared: instance={id}, java={java.ExecutablePath}, memory={options.MemoryMb} MB");

        var started = Processes.Start(startInfo, logPath, () => new RunningLeases(instance), cancellationToken,
            _ => progress?.Report(new LaunchProgress(100, $"已启动 {id}（Java {java.Version}）")));
        AppLog.Info($"launch {id} with {java.ExecutablePath}, pid {started.ProcessId}");
        return new LaunchResult(true, $"已启动 {id}（Java {java.Version}）", logPath, started.ProcessId);
    }

    private sealed class RunningLeases : IDisposable
    {
        private readonly IDisposable _operation;
        private readonly IDisposable _instance;
        internal RunningLeases(InstanceOperationGate.Lease instance)
        {
            _operation = DataOperationGate.EnterOperation();
            try { _instance = instance.Retain(); }
            catch { _operation.Dispose(); throw; }
        }
        public void Dispose() { try { _instance.Dispose(); } finally { _operation.Dispose(); } }
    }

    private static async Task DownloadDependencyAsync(LaunchDependency file, string target, CancellationToken token)
    {
        var urls = new List<string>();
        if (!string.IsNullOrWhiteSpace(file.Url)) urls.Add(file.Url);
        urls.Add($"{DownloadSources.Bmclapi}/maven/{file.Path.Replace('\\', '/')}");
        urls.Add($"https://libraries.minecraft.net/{file.Path.Replace('\\', '/')}");
        urls.Add($"https://maven.minecraftforge.net/{file.Path.Replace('\\', '/')}");
        await DownloadEngine.DownloadAsync(urls.Distinct(StringComparer.Ordinal).ToArray(), target, file.Sha1, file.Size, cancellationToken: token);
    }

    internal static string BuildClasspathCore(VersionDetail detail, string jarPath,
        Func<string, string> resolve, Func<string, bool> exists, out List<string> missing)
    {
        var entries = new List<string> { jarPath };
        // 同一 jar 可同时以普通 Maven 坐标及 @jar 坐标出现。NeoForge 的引导器
        // 不接受重复 classpath；按实际 Windows 路径去重，并保留首次出现的顺序。
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(jarPath) };
        missing = [];

        // 只有 natives 的库（jinput-platform 这种）不在 classpath 上：
        // 它们的 downloads.artifact 是空的，按 maven 坐标拼出来的 jar 根本不存在，
        // 以前会被当成“缺失依赖”，导致启动失败。
        var paths = LaunchDependencies.Allowed(detail)
            .Select(LaunchDependencies.ClasspathPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToList();

        foreach (var path in paths)
        {
            var resolved = resolve(path!);
            if (!seen.Add(Path.GetFullPath(resolved))) continue;

            if (exists(resolved)) entries.Add(resolved);
            else missing.Add(path!);
        }

        return string.Join(';', entries);
    }

    /// <summary>没有 downloads.artifact 的库（Fabric/NeoForge 常见）按 maven 坐标推导路径。</summary>
    internal static string? MavenPathFromName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var extension = "jar";
        var at = name.IndexOf('@');
        if (at >= 0)
        {
            extension = name[(at + 1)..];
            name = name[..at];
        }

        var parts = name.Split(':');
        if (parts.Length < 3) return null;

        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? "-" + parts[3] : string.Empty;

        var path = $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.{extension}";
        SafePaths.ValidateRelative(path);
        return path;
    }

    private static async Task<JavaRuntime?> PickJavaAsync(VersionDetail detail, string preferredPath,
        IProgress<LaunchProgress>? progress, CancellationToken cancellationToken, string gameVersion)
    {
        var downloadProgress = progress is null ? null : new Progress<InstallProgress>(p =>
            progress.Report(new LaunchProgress(18 + p.Percent * 0.05, p.Message)));
        return await JavaSelector.PickAsync(gameVersion, cancellationToken, detail, downloadProgress, preferredPath);
    }

}
