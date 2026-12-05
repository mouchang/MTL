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
        => EnsureCoreAsync(RuntimeRoot, majorVersion, progress, cancellationToken, GetPackageAsync,
            async (package, path, token) => { await DownloadEngine.DownloadAsync([package.Url], path, expectedSize: package.Size, cancellationToken: token); },
            ValidateRuntimeAsync);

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
