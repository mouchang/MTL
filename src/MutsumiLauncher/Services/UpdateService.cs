using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace MutsumiLauncher.Services;

public sealed record UpdateInfo(
    bool Available,
    string LatestVersion,
    string? SetupUrl,
    string? Notes,
    string? DirectSetupUrl = null,
    string? ManifestUrl = null,
    string? SignatureUrl = null,
    string? DirectManifestUrl = null,
    string? DirectSignatureUrl = null);

/// <summary>检查 GitHub Releases；只允许安装内置公钥验证过的 Inno Setup 安装包。</summary>
public static class UpdateService
{
    private static readonly ConcurrentDictionary<string, SignedUpdateManifest> VerifiedUpdates =
        new(StringComparer.OrdinalIgnoreCase);
    private const string GitHubApi =
        "https://api.github.com/repos/{0}/releases/latest";

    /// <summary>更新源代理（例如 Cloudflare Worker 的 https://releases.mtl.dpdns.org/gh）。</summary>
    private static string? ProxyBase
    {
        get
        {
            var fromEnv = Environment.GetEnvironmentVariable("MTL_UPDATE_PROXY");
            var value = string.IsNullOrWhiteSpace(fromEnv) ? AppConfig.Current.UpdateProxy : fromEnv;
            return string.IsNullOrWhiteSpace(value) ? null : value.TrimEnd('/');
        }
    }

    private static string Repo => string.IsNullOrWhiteSpace(AppConfig.Current.UpdateRepo)
        ? "mouchang/MTL"
        : AppConfig.Current.UpdateRepo.Trim();

    private static string DirectApi => string.Format(GitHubApi, Repo);

    private static string? _currentVersion;

    /// <summary>完整版本号，带预发布后缀（1.0.0-beta）。比较更新时不能用截断过的数字版本。</summary>
    public static string CurrentVersion
    {
        get
        {
            if (_currentVersion is not null) return _currentVersion;

            // csproj 里通过 AssemblyMetadata 写进来的是 $(Version)，含 -beta 这类后缀
            var metadata = Assembly.GetExecutingAssembly()
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(attribute => attribute.Key == "Version")
                ?.Value;

            if (!string.IsNullOrWhiteSpace(metadata))
            {
                _currentVersion = metadata.Trim();
                return _currentVersion;
            }

            var version = Assembly.GetExecutingAssembly().GetName().Version;
            _currentVersion = version is null ? "1.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
            return _currentVersion;
        }
    }

    public static async Task<UpdateInfo> CheckAsync(CancellationToken cancellationToken = default)
    {
        Exception? proxyError = null;

        if (ProxyBase is { } proxy)
        {
            try
            {
                return await CheckFromAsync(proxy + "/latest", proxy, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                proxyError = ex;
                AppLog.Error(ex, "check update via proxy, falling back to github");
            }
        }

        try
        {
            return await CheckFromAsync(DirectApi, null, cancellationToken);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "check update direct");
            throw proxyError is null
                ? new InvalidOperationException("检查更新失败：" + ex.Message, ex)
                : new InvalidOperationException(
                    "检查更新失败：" + ex.Message + "（代理：" + proxyError.Message + "）", ex);
        }
    }

    private static async Task<UpdateInfo> CheckFromAsync(string apiUrl, string? proxyBase,
        CancellationToken cancellationToken)
    {
        using var http = HttpUtil.Create(TimeSpan.FromSeconds(30));
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"MutsumiLauncher/{CurrentVersion}");

        using var response = await http.GetAsync(apiUrl, cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return new UpdateInfo(false, CurrentVersion, null, null);

        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("更新源鉴权失败（token 无效）。");

        if (response.StatusCode is System.Net.HttpStatusCode.Forbidden
            or System.Net.HttpStatusCode.TooManyRequests)
            throw new InvalidOperationException("更新源请求受限（403/429）。");

        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var tag = root.TryGetProperty("tag_name", out var tagElement)
            ? tagElement.GetString()?.TrimStart('v', 'V') ?? string.Empty
            : string.Empty;

        var notes = root.TryGetProperty("body", out var bodyElement)
            ? bodyElement.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(tag))
            throw new InvalidDataException("更新源缺少版本号。");
        UpdateTrust.ValidateVersion(tag);
        var urls = new Dictionary<string, string>(StringComparer.Ordinal);

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameElement)
                    ? nameElement.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(name)) continue;
                var assetUrl = asset.TryGetProperty("browser_download_url", out var urlElement)
                    ? urlElement.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(assetUrl)) urls.TryAdd(name, assetUrl);
            }
        }

        string? Asset(string name) => urls.TryGetValue(name, out var value) ? value : null;
        string? Proxy(string? value) => value is null || proxyBase is null ? value
            : $"{proxyBase}/download?url={Uri.EscapeDataString(value)}";
        var directUrl = Asset($"MutsumiLauncher-{tag}-Setup.exe");
        var setupUrl = Proxy(directUrl);
        var manifestUrl = Asset(UpdateTrust.ManifestName);
        var signatureUrl = Asset(UpdateTrust.SignatureName);

        var available = CompareVersion(tag, CurrentVersion) > 0 && !string.IsNullOrWhiteSpace(setupUrl);

        return new UpdateInfo(available, string.IsNullOrWhiteSpace(tag) ? CurrentVersion : tag,
            setupUrl, notes, directUrl, Proxy(manifestUrl), Proxy(signatureUrl), manifestUrl, signatureUrl);
    }

    public static async Task<string> DownloadAsync(UpdateInfo info,
        IProgress<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        UpdateTrust.ValidateVersion(info.LatestVersion);
        if (CompareVersion(info.LatestVersion, CurrentVersion) <= 0)
            throw new InvalidOperationException("拒绝安装旧版或同版本更新。");
        // 先验证小体积清单和签名，再下载可执行文件。旧版无签名资产不能降级放行。
        var manifestBytes = await ReadMetadataAsync(info.ManifestUrl, info.DirectManifestUrl, 64 * 1024, cancellationToken);
        var signature = await ReadMetadataAsync(info.SignatureUrl, info.DirectSignatureUrl, 1024, cancellationToken);
        var manifest = UpdateTrust.VerifyManifest(manifestBytes, signature, info.LatestVersion);

        var candidates = new[]
        {
            info.SetupUrl,
            info.DirectSetupUrl,
        }.Where(url => !string.IsNullOrWhiteSpace(url))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();

        if (candidates.Count == 0)
            throw new InvalidOperationException("这个版本没有提供安装包。");

        var directory = Path.Combine(AppPaths.CacheDir, "update", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var target = SafePaths.ResolveFile(directory, manifest.FileName);
        SafePaths.ResolveFile(directory, manifest.FileName + ".part");

        Exception? lastError = null;

        foreach (var url in candidates)
        {
            try
            {
                SafePaths.ResolveFile(directory, manifest.FileName);
                SafePaths.ResolveFile(directory, manifest.FileName + ".part");
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0)
                    throw new InvalidDataException("更新安装包地址必须使用 HTTPS 且不能包含凭据。");
                await DownloadOneAsync(url, target, manifest.Size, progress, cancellationToken);
                using (var file = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                    UpdateTrust.VerifyInstaller(file, manifest);
                VerifiedUpdates[target] = manifest;
                progress?.Report(new InstallProgress(100, "签名和安装包校验通过"));
                return target;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (File.Exists(target)) File.Delete(target);
                AppLog.Error(ex, $"download update from {url}");
            }
        }

        throw new InvalidOperationException("更新下载失败：" + lastError?.Message, lastError);
    }

    private static async Task DownloadOneAsync(string url, string target, long size,
        IProgress<InstallProgress>? progress, CancellationToken cancellationToken)
    {
        var adapter = progress is null
            ? null
            : new Progress<DownloadProgress>(p =>
                progress.Report(new InstallProgress(
                    p.Total > 0 ? p.Received * 100.0 / p.Total : 0,
                    $"下载更新… {p.Received / 1048576.0:0.0} MB")));

        await DownloadEngine.DownloadAsync(new[] { url }, target, null, size, adapter,
            cancellationToken);

        progress?.Report(new InstallProgress(99, "正在验证安装包…"));
    }

    public static void InstallAndExit(string setupPath)
    {
        setupPath = Path.GetFullPath(setupPath);
        if (!VerifiedUpdates.TryGetValue(setupPath, out var manifest))
            throw new InvalidOperationException("安装包未经本次会话验证，已阻止执行。");
        SafePaths.ResolveFile(Path.GetDirectoryName(setupPath)!, Path.GetFileName(setupPath));
        // 临执行前重验，保持只读共享句柄直到创建安装进程，防止下载后被替换。
        using var file = File.Open(setupPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        UpdateTrust.VerifyInstaller(file, manifest);
        Process.Start(new ProcessStartInfo(setupPath) { UseShellExecute = true });
        System.Windows.Application.Current.Shutdown();
    }

    private static async Task<byte[]> ReadMetadataAsync(string? proxy, string? direct, int limit,
        CancellationToken token)
    {
        var urls = new[] { proxy, direct }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
        if (urls.Count == 0)
            throw new InvalidOperationException("此版本未提供签名更新清单，已禁止自动安装。请从官方 Release 手动获取版本。");
        Exception? last = null;
        using var http = HttpUtil.Create(TimeSpan.FromSeconds(30));
        foreach (var url in urls)
        {
            try
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0)
                    throw new InvalidDataException("更新清单地址必须使用 HTTPS。");
                using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("更新清单过大。");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
                using var output = new MemoryStream();
                var buffer = new byte[4096];
                int read;
                while ((read = await input.ReadAsync(buffer, deadline.Token)) != 0)
                {
                    if (output.Length + read > limit) throw new InvalidDataException("更新清单过大。");
                    output.Write(buffer, 0, read);
                }
                return output.ToArray();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { last = ex; }
        }
        throw new InvalidOperationException("无法获取可信更新清单，已阻止安装。", last);
    }

    /// <summary>
    /// 完整版本比较：`1.0.0-beta` 与 `1.0.0` 不再算同一个版本，
    /// `1.0.0-beta` &lt; `1.0.0-beta.2` &lt; `1.0.0` &lt; `1.0.1`。
    /// </summary>
    private static int CompareVersion(string left, string right)
        => Semver.Parse(left).CompareTo(Semver.Parse(right));
}
