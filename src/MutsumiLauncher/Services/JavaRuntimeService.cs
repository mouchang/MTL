using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace MutsumiLauncher.Services;

/// <summary>校验下载和实际运行后提交 Java；失败不删除旧运行时。</summary>
public static class JavaRuntimeService
{
    private static readonly HttpClient Http = HttpUtil.Create(TimeSpan.FromMinutes(5));
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);
    public static string RuntimeRoot => Path.Combine(GamePaths.Root, "runtime");
    internal sealed record Package(string Url, string Sha256, long Size);

    public static Task<JavaRuntime?> EnsureAsync(int majorVersion,
        IProgress<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
        => EnsureMojangAsync(RuntimeRoot, majorVersion, progress, cancellationToken);

    internal sealed record MojangRuntimeComponent(string Name, string Version, string ManifestUrl, string ManifestSha1);

    internal sealed record MojangRuntimeFile(string Path, string Url, string Sha1, long Size);

    /// <summary>
    /// 按 PCL-CE 的做法，用 Mojang 官方的 Java 运行时清单（all.json）选组件：
    /// windows-x64 下版本号以主版本开头的第一个可用组件（排除 snapshot）。
    /// </summary>
    internal static MojangRuntimeComponent? SelectMojangComponent(string allJson, int major)
    {
        using var doc = JsonDocument.Parse(allJson);
        if (!doc.RootElement.TryGetProperty("windows-x64", out var platform) || platform.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Mojang Java 运行时清单缺少当前平台。");

        MojangRuntimeComponent? best = null;

        foreach (var component in platform.EnumerateObject())
        {
            if (component.Value.ValueKind != JsonValueKind.Array || component.Value.GetArrayLength() == 0) continue;
            if (component.Name.EndsWith("-snapshot", StringComparison.OrdinalIgnoreCase)) continue;

            var entry = component.Value[0];
            var version = entry.TryGetProperty("version", out var versionElement)
                          && versionElement.TryGetProperty("name", out var nameElement)
                ? nameElement.GetString() ?? string.Empty
                : string.Empty;

            if (!version.StartsWith(major + ".", StringComparison.Ordinal)
                && !version.StartsWith(major + "u", StringComparison.Ordinal)) continue;

            if (!entry.TryGetProperty("manifest", out var manifest)) continue;
            var url = manifest.TryGetProperty("url", out var urlElement) ? urlElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(url)) continue;
            var sha1 = manifest.TryGetProperty("sha1", out var sha1Element) ? sha1Element.GetString() ?? string.Empty : string.Empty;

            if (best is null || string.CompareOrdinal(version, best.Version) > 0)
                best = new MojangRuntimeComponent(component.Name, version, url, sha1);
        }

        return best;
    }

    /// <summary>读取 Mojang 运行时 manifest 的文件列表（只取带 raw 下载信息的文件）。</summary>
    internal static IReadOnlyList<MojangRuntimeFile> ParseMojangRuntimeFiles(string manifestJson)
    {
        using var doc = JsonDocument.Parse(manifestJson);
        if (!doc.RootElement.TryGetProperty("files", out var filesElement) || filesElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Mojang Java 运行时文件清单无效。");

        var files = new List<MojangRuntimeFile>();

        foreach (var file in filesElement.EnumerateObject())
        {
            if (file.Value.ValueKind != JsonValueKind.Object) continue;
            if (!file.Value.TryGetProperty("downloads", out var downloads) || downloads.ValueKind != JsonValueKind.Object) continue;
            if (!downloads.TryGetProperty("raw", out var raw) || raw.ValueKind != JsonValueKind.Object) continue;

            var url = raw.TryGetProperty("url", out var urlElement) ? urlElement.GetString() : null;
            var sha1 = raw.TryGetProperty("sha1", out var sha1Element) ? sha1Element.GetString() : null;
            var size = raw.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var parsedSize) ? parsedSize : -1;

            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(sha1) || sha1.Length != 40
                || !sha1.All(Uri.IsHexDigit) || size <= 0)
                throw new InvalidDataException("Java 运行时文件元数据不完整：" + file.Name);

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                throw new InvalidDataException("Java 运行时文件地址不是 HTTPS：" + file.Name);

            files.Add(new MojangRuntimeFile(file.Name, url, sha1, size));
        }

        return files;
    }

    private static async Task<string> GetRuntimeTextAsync(IReadOnlyList<DownloadEndpoint> endpoints, CancellationToken token)
    {
        Exception? last = null;

        foreach (var endpoint in endpoints)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, endpoint.TimeoutSeconds)));
                var text = await Http.GetStringAsync(endpoint.Url, timeout.Token);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                last = ex;
                AppLog.Error(ex, "fetch Java runtime metadata " + endpoint.Url);
            }
        }

        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("无法获取 Java 运行时元数据。", last);
    }

    private static bool FileSha1Matches(string path, string expected)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return CryptographicOperations.FixedTimeEquals(SHA1.HashData(stream), Convert.FromHexString(expected));
        }
        catch
        {
            return false;
        }
    }

    private static async Task DownloadMojangRuntimeAsync(IReadOnlyList<MojangRuntimeFile> files, string unpacked,
        int major, IProgress<InstallProgress>? progress, CancellationToken token)
    {
        var totalBytes = Math.Max(1L, files.Sum(file => file.Size));
        long doneBytes = 0;
        var doneFiles = 0;
        var copySources = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var limiter = new SemaphoreSlim(4, 4);

        var tasks = files.Select(async file =>
        {
            await limiter.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                var path = SafePaths.ResolveFile(unpacked, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                if (copySources.TryGetValue(file.Sha1, out var source))
                {
                    // Mojang 的运行时里有一批内容完全相同的文件（legal 等），只下载一份再复制
                    if (!File.Exists(path)) File.Copy(source, path, overwrite: true);
                }
                else
                {
                    if (!File.Exists(path) || new FileInfo(path).Length != file.Size || !FileSha1Matches(path, file.Sha1))
                    {
                        await DownloadEngine.DownloadAsync(DownloadSources.JavaRuntimeFile(file.Url), path,
                            file.Sha1, file.Size, null, token);
                    }

                    copySources.TryAdd(file.Sha1, path);
                }

                var bytes = Interlocked.Add(ref doneBytes, file.Size);
                var count = Interlocked.Increment(ref doneFiles);
                progress?.Report(new InstallProgress(70d * bytes / totalBytes,
                    $"下载 Java {major} 运行时（{count}/{files.Count} 个文件）…", bytes));
            }
            finally
            {
                limiter.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    /// <summary>PCL-CE 式 Java 安装：Mojang java-runtime 清单 + BMCLAPI 镜像，按文件逐个校验 SHA-1。</summary>
    internal static async Task<JavaRuntime?> EnsureMojangAsync(string root, int major,
        IProgress<InstallProgress>? progress, CancellationToken token)
    {
        using var operation = DataOperationGate.EnterOperation();
        if (major is <= 0 or > 200) throw new InvalidDataException("Java 主版本无效。");
        var target = SafePaths.ResolveFile(root, $"jre-{major}");
        var gate = Locks.GetOrAdd(InstanceOperationGate.CanonicalPath(target), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        var workspace = Path.Combine(root, ".mtl-java-" + Guid.NewGuid().ToString("N"));
        var preserve = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(target) && await ValidateRuntimeAsync(target, major, token) is { } existing) return existing;

            SafePaths.ResolveFile(root, Path.GetFileName(workspace));
            Directory.CreateDirectory(workspace);
            var unpacked = Path.Combine(workspace, "unpacked");
            Directory.CreateDirectory(unpacked);

            progress?.Report(new InstallProgress(0, $"获取 Java {major} 运行时信息…"));
            var index = await GetRuntimeTextAsync(await DownloadSources.JavaRuntimeIndexAsync(token), token);
            var component = SelectMojangComponent(index, major)
                ?? throw new InvalidDataException($"Mojang 未提供 Java {major} 的运行时。");

            var manifest = await GetRuntimeTextAsync(DownloadSources.JavaRuntimeFile(component.ManifestUrl), token);
            if (component.ManifestSha1.Length == 40)
            {
                var actual = Convert.ToHexString(SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(manifest)));
                if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual), Convert.FromHexString(component.ManifestSha1)))
                    throw new InvalidDataException("Java 运行时清单 SHA-1 校验失败。");
            }

            var files = ParseMojangRuntimeFiles(manifest);
            if (files.Count == 0) throw new InvalidDataException("Java 运行时文件清单为空。");

            await DownloadMojangRuntimeAsync(files, unpacked, major, progress, token);

            progress?.Report(new InstallProgress(75, "验证 Java 运行时…"));
            if (await ValidateRuntimeAsync(unpacked, major, token) is null)
                throw new InvalidDataException("Java 实际运行验证失败或版本/架构不匹配。");
            token.ThrowIfCancellationRequested();

            var backup = SafePaths.ResolveFile(root, ".mtl-java-old-" + Guid.NewGuid().ToString("N"));
            var movedOld = false;
            try
            {
                SafePaths.ResolveFile(root, $"jre-{major}");
                if (Directory.Exists(target)) { Directory.Move(target, backup); movedOld = true; }
                token.ThrowIfCancellationRequested();
                Directory.Move(unpacked, target);
            }
            catch (Exception ex)
            {
                if (movedOld)
                {
                    try { Directory.Move(backup, target); }
                    catch (Exception rollback)
                    {
                        preserve = true;
                        throw new IOException($"Java 提交和回滚失败，旧运行时保留在 {backup}，暂存保留在 {workspace}", new AggregateException(ex, rollback));
                    }
                }
                throw;
            }
            if (movedOld) AppLog.Info("旧 Java 运行时保留于：" + backup);
            progress?.Report(new InstallProgress(100, $"Java {major} 已就绪"));
            return new JavaRuntime
            {
                ExecutablePath = Path.Combine(target, "bin", "java.exe"),
                Home = target,
                Major = major,
                Version = major.ToString(),
                Source = "启动器运行时"
            };
        }
        catch (ProcessCleanupException) { preserve = true; throw; }
        finally
        {
            try
            {
                if (!preserve && Directory.Exists(workspace))
                {
                    SafePaths.ResolveFile(workspace, ".mtl-probe");
                    Directory.Delete(workspace, true);
                }
            }
            catch (Exception ex) { AppLog.Error(ex, "cleanup Java staging"); }
            gate.Release();
        }
    }

    private static async Task<Package> GetPackageAsync(int major, CancellationToken token)
    {
        var url = $"https://api.adoptium.net/v3/assets/latest/{major}/hotspot?architecture=x64&image_type=jre&os=windows&vendor=eclipse";
        using var json = JsonDocument.Parse(await Http.GetStringAsync(url, token));
        var package = json.RootElement.EnumerateArray().First().GetProperty("binary").GetProperty("package");
        return new(package.GetProperty("link").GetString()!, package.GetProperty("checksum").GetString()!, package.GetProperty("size").GetInt64());
    }

    internal static async Task<JavaRuntime?> EnsureCoreAsync(string root, int major, IProgress<InstallProgress>? progress,
        CancellationToken token, Func<int, CancellationToken, Task<Package>> metadata,
        Func<Package, string, CancellationToken, Task> download,
        Func<string, int, CancellationToken, Task<JavaRuntime?>> validate, Action? beforeCommit = null)
    {
        using var operation = DataOperationGate.EnterOperation();
        if (major is <= 0 or > 200) throw new InvalidDataException("Java 主版本无效。");
        var target = SafePaths.ResolveFile(root, $"jre-{major}");
        var gate = Locks.GetOrAdd(InstanceOperationGate.CanonicalPath(target), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        var workspace = Path.Combine(root, ".mtl-java-" + Guid.NewGuid().ToString("N"));
        var preserve = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(target))
            {
                var existing = await validate(target, major, token);
                if (existing is not null) return existing;
            }
            SafePaths.ResolveFile(root, Path.GetFileName(workspace));
            Directory.CreateDirectory(workspace);
            var package = await metadata(major, token);
            if (!Uri.TryCreate(package.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
                || package.Size <= 0 || package.Sha256 is not { Length: 64 } || !package.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Java 下载元数据缺少可信大小/SHA-256/HTTPS 地址。");
            progress?.Report(new InstallProgress(0, $"下载并校验 Java {major}…"));
            var zip = Path.Combine(workspace, "runtime.zip");
            await download(package, zip, token);
            using (var input = File.OpenRead(zip))
            {
                if (input.Length != package.Size || !Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Java 压缩包 SHA-256 或大小校验失败。");
            }
            var unpacked = Path.Combine(workspace, "unpacked");
            progress?.Report(new InstallProgress(70, "解压并验证 Java 运行时…"));
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(zip);
                SafeArchive.Extract(archive, "", unpacked, token);
            }, token);
            var home = unpacked;
            if (!File.Exists(Path.Combine(home, "bin", "java.exe")))
            {
                var nested = Directory.GetDirectories(unpacked);
                if (nested.Length != 1 || Directory.GetFiles(unpacked).Length != 0)
                    throw new InvalidDataException("Java 压缩包目录结构无效。");
                home = nested[0];
            }
            if (await validate(home, major, token) is null) throw new InvalidDataException("Java 实际运行验证失败或版本/架构不匹配。");
            token.ThrowIfCancellationRequested();
            var backup = SafePaths.ResolveFile(root, ".mtl-java-old-" + Guid.NewGuid().ToString("N"));
            var movedOld = false;
            try
            {
                SafePaths.ResolveFile(root, $"jre-{major}");
                if (Directory.Exists(target)) { Directory.Move(target, backup); movedOld = true; }
                beforeCommit?.Invoke();
                token.ThrowIfCancellationRequested();
                Directory.Move(home, target);
            }
            catch (Exception ex)
            {
                if (movedOld)
                {
                    try { Directory.Move(backup, target); }
                    catch (Exception rollback)
                    {
                        preserve = true;
                        throw new IOException($"Java 提交和回滚失败，旧运行时保留在 {backup}，暂存保留在 {workspace}", new AggregateException(ex, rollback));
                    }
                }
                throw;
            }
            if (movedOld) AppLog.Info("旧 Java 运行时保留于：" + backup);
            var result = new JavaRuntime
            {
                ExecutablePath = Path.Combine(target, "bin", "java.exe"),
                Home = target,
                Major = major,
                Version = major.ToString(),
                Source = "启动器运行时"
            };
            progress?.Report(new InstallProgress(100, $"Java {major} 已就绪"));
            return result;
        }
        catch (ProcessCleanupException) { preserve = true; throw; }
        finally
        {
            try
            {
                if (!preserve && Directory.Exists(workspace))
                {
                    SafePaths.ResolveFile(workspace, ".mtl-probe");
                    Directory.Delete(workspace, true);
                }
            }
            catch (Exception ex) { AppLog.Error(ex, "cleanup Java staging"); }
            gate.Release();
        }
    }

    internal static async Task<JavaRuntime?> ValidateRuntimeAsync(string home, int major, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var exe = SafePaths.ResolveFile(home, "bin/java.exe");
        if (!File.Exists(exe)) return null;
        // 本产品下载 windows/x64，不能仅凭目录名认定架构。
        using (var input = File.OpenRead(exe))
        using (var reader = new BinaryReader(input))
        {
            if (input.Length < 64 || reader.ReadUInt16() != 0x5A4D) return null;
            input.Position = 0x3c;
            var offset = reader.ReadInt32();
            if (offset < 0 || offset > input.Length - 6) return null;
            input.Position = offset;
            if (reader.ReadUInt32() != 0x00004550 || reader.ReadUInt16() != 0x8664) return null;
        }
        var runtime = await JavaDetector.ProbeAsync(exe, "启动器运行时", token, execute: true);
        return runtime?.Major == major ? runtime : null;
    }
}