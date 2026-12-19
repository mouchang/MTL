using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MutsumiLauncher.Services;

public sealed class AssetIndexFile
{
    [JsonPropertyName("objects")]
    [JsonRequired]
    public Dictionary<string, AssetObject> Objects { get; set; } = [];
}

public sealed class AssetObject
{
    [JsonPropertyName("hash")]
    [JsonRequired]
    public string Hash { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    [JsonRequired]
    public long Size { get; set; }
}

/// <summary>资源索引及对象均校验后提交；任何失败不得报告安装完成。</summary>
public static class AssetInstaller
{
    public static Task EnsureAsync(AssetIndex index, IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => EnsureCoreAsync(GamePaths.AssetsDir, index, progress, cancellationToken,
            (endpoints, target, hash, size, token) => DownloadEngine.DownloadAsync(endpoints, target, hash, size, null, token),
            DownloadSources.AssetAsync);

    internal static async Task EnsureCoreAsync(string assets, AssetIndex index, IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<DownloadEndpoint>, string, string?, long?, CancellationToken, Task<string>> download,
        Func<string, CancellationToken, Task<IReadOnlyList<DownloadEndpoint>>> sources)
    {
        using var operation = DataOperationGate.EnterOperation();
        cancellationToken.ThrowIfCancellationRequested();
        var indexPath = SafePaths.ResolveFile(assets, "indexes/" + SafePaths.FileName(index.Id) + ".json");
        // 官方索引有 SHA-1；缺失则不接受无锚点内容作为资源安装清单。
        if (index.Sha1 is not { Length: 40 } || !index.Sha1.All(Uri.IsHexDigit))
            throw new InvalidDataException("资源索引缺少有效 SHA-1。");
        if (!FileIntegrity.Matches(indexPath, index.Sha1))
        {
            progress?.Report(new InstallProgress(0, "下载并校验资源索引…"));
            var staging = SafePaths.ResolveFile(assets, "indexes/.mtl-index-" + Guid.NewGuid().ToString("N") + ".tmp");
            Directory.CreateDirectory(Path.GetDirectoryName(staging)!);
            try
            {
                await download([new(index.Url, AllowSplit: false)], staging, index.Sha1, null, cancellationToken);
                if (!FileIntegrity.Matches(staging, index.Sha1)) throw new InvalidDataException("资源索引校验失败。");
                ReadObjects(staging, assets); // 解析和全部路径校验成功后才替换旧索引。
                cancellationToken.ThrowIfCancellationRequested();
                SafePaths.ResolveFile(assets, "indexes/" + index.Id + ".json");
                File.Move(staging, indexPath, overwrite: true);
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }

        var objects = ReadObjects(indexPath, assets);
        var completed = 0;
        long bytesDone = 0;
        var failures = new ConcurrentQueue<string>();
        // 固定数量 worker，不为每个对象创建等待中的任务。
        var next = -1;
        var workers = Enumerable.Range(0, Math.Min(16, objects.Count)).Select(_ => Task.Run(async () =>
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var position = Interlocked.Increment(ref next);
                if (position >= objects.Count) return;
                var obj = objects[position];
                try
                {
                    var target = ManifestPaths.AssetObject(assets, obj.Hash);
                    if (!FileIntegrity.Matches(target, obj.Hash, obj.Size))
                    {
                        var endpoints = await sources(obj.Hash, cancellationToken);
                        await download(endpoints, target, obj.Hash, obj.Size, cancellationToken);
                        if (!FileIntegrity.Matches(target, obj.Hash, obj.Size))
                            throw new InvalidDataException("资源对象校验失败。");
                        Interlocked.Add(ref bytesDone, obj.Size);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    failures.Enqueue(obj.Hash);
                    AppLog.Error(ex, $"download asset {obj.Hash}");
                }
                var done = Interlocked.Increment(ref completed);
                // 100% 只在全部校验通过后发出；错误数不会被“完成”掩盖。
                progress?.Report(new InstallProgress(Math.Min(99, 100.0 * done / Math.Max(1, objects.Count)),
                    $"资源文件 {done}/{objects.Count}，失败 {failures.Count}", Interlocked.Read(ref bytesDone)));
            }
        }, cancellationToken)).ToArray();
        await Task.WhenAll(workers); // 返回/抛出前所有 worker 都已停止。
        cancellationToken.ThrowIfCancellationRequested();
        if (!failures.IsEmpty)
            throw new IOException($"资源安装失败：{failures.Count}/{objects.Count} 个对象未通过下载或校验（如 {string.Join("、", failures.Take(3))}），请重试。");
        progress?.Report(new InstallProgress(100, $"资源校验完成，共 {objects.Count} 个文件", bytesDone));
    }

    private static List<AssetObject> ReadObjects(string path, string assets)
    {
        var file = JsonSerializer.Deserialize<AssetIndexFile>(File.ReadAllText(path));
        if (file?.Objects is null) throw new InvalidDataException("资源索引 objects 无效。");
        var objects = new Dictionary<string, AssetObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var obj in file.Objects.Values)
        {
            if (obj is null || obj.Size < 0) throw new InvalidDataException("资源对象大小无效。");
            ManifestPaths.AssetObject(assets, obj.Hash);
            if (objects.TryGetValue(obj.Hash, out var previous) && previous.Size != obj.Size)
                throw new InvalidDataException("相同哈希资源声明了不同大小。");
            objects[obj.Hash] = obj;
        }
        return objects.Values.ToList();
    }
}
