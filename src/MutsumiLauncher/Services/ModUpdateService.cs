using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;

namespace MutsumiLauncher.Services;

internal sealed record ModUpdateRequest(string Directory, string OldFile, string FileName, bool Enabled,
    IReadOnlyList<string> Urls, string? Sha1, long? Size);

/// <summary>下载到独立目录；验证后短事务替换，失败恢复旧文件。</summary>
internal static class ModUpdateService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    public static IDisposable EnterMutation(string directory)
    {
        var path = InstanceOperationGate.CanonicalPath(directory);
        var operation = DataOperationGate.EnterOperation();
        IDisposable instance;
        try { instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, path); }
        catch { operation.Dispose(); throw; }
        var gate = Gates.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        if (!gate.Wait(0))
        {
            operation.Dispose();
            instance.Dispose();
            throw new InvalidOperationException("该实例正在更新 Mod，请等待完成后再修改。");
        }
        return new MutationLease(operation, instance, gate);
    }

    private sealed class MutationLease(IDisposable operation, IDisposable instance, SemaphoreSlim gate) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            gate.Release();
            operation.Dispose();
            instance.Dispose();
        }
    }

    public static async Task ApplyAsync(ModUpdateRequest request, IProgress<DownloadProgress>? progress,
        CancellationToken token, Func<string, CancellationToken, Task>? download = null)
    {
        using var operation = DataOperationGate.EnterOperation();
        var root = InstanceOperationGate.CanonicalPath(request.Directory);
        using var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, root);
        var old = SafePaths.ResolveFile(root, SafePaths.FileName(request.OldFile));
        var name = SafePaths.FileName(request.FileName) + (request.Enabled ? "" : ".disabled");
        var target = SafePaths.ResolveFile(root, name);
        var gate = Gates.GetOrAdd(root, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        string? staging = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(old)) throw new IOException("原 Mod 已被移动或删除，请刷新后重试。");
            if (!old.Equals(target, StringComparison.OrdinalIgnoreCase) && File.Exists(target))
                throw new IOException("目标 Mod 已存在，未覆盖：" + name);
            using var original = new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var originalHash = SHA256.HashData(original);
            staging = SafePaths.ResolveFile(root, ".mtl-mod-update-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            var payload = Path.Combine(staging, "payload");
            if (download is not null) await download(payload, token);
            else await DownloadEngine.DownloadAsync(request.Urls, payload, request.Sha1, request.Size, progress, token);
            token.ThrowIfCancellationRequested();
            if (!FileIntegrity.Matches(payload, request.Sha1, request.Size))
                throw new InvalidDataException("Mod 下载校验失败，原文件未修改。");
            SafePaths.ResolveFile(root, request.OldFile);
            SafePaths.ResolveFile(root, name);
            using (var current = File.OpenRead(old))
                if (!originalHash.SequenceEqual(SHA256.HashData(current)))
                    throw new IOException("原 Mod 在下载期间已改变，未替换。");
            token.ThrowIfCancellationRequested();
            Commit(payload, old, target, Path.Combine(staging, "original"));
        }
        finally
        {
            if (staging is not null && Directory.Exists(staging))
            {
                // 回滚失败时 original 是唯一旧副本，不能清掉。
                if (!File.Exists(Path.Combine(staging, "original")))
                    try { Directory.Delete(staging, recursive: true); }
                    catch (Exception ex) { AppLog.Error(ex, "cleanup mod update"); }
            }
            gate.Release();
        }
    }

    internal static void Commit(string payload, string old, string target, string backup)
    {
        File.Move(old, backup); // 文件占用时在此失败，原文件不动
        var installed = false;
        try
        {
            File.Move(payload, target); // 不覆盖另一个 Mod
            installed = true;
            File.Delete(backup);
        }
        catch
        {
            if (installed) File.Delete(target);
            try { File.Move(backup, old); }
            catch (Exception ex) { throw new IOException("Mod 更新回滚失败，旧文件保留于：" + backup, ex); }
            throw;
        }
    }
}
