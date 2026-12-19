using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace MutsumiLauncher.Services;

/// <summary>新实例只在完整准备后可见；不覆盖任何已有非空实例。</summary>
internal sealed class InstallationTransaction : IDisposable
{
    internal const string Prefix = ".mtl-install-";
    private static readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _key;
    private readonly string _target;
    private bool _committed;
    public string DirectoryPath { get; }

    public InstallationTransaction(string root, string name)
    {
        _target = SafePaths.ResolveFile(root, SafePaths.FileName(name));
        _key = InstanceOperationGate.CanonicalPath(_target);
        if (!Active.TryAdd(_key, 0)) throw new IOException("同一目标已有安装任务。");
        DirectoryPath = Path.Combine(root, Prefix + Guid.NewGuid().ToString("N"));
        try
        {
            SafePaths.ResolveFile(root, Path.GetFileName(DirectoryPath));
            RejectOccupiedTarget();
            Directory.CreateDirectory(DirectoryPath);
        }
        catch { Active.TryRemove(_key, out _); throw; }
    }

    private void RejectOccupiedTarget()
    {
        SafePaths.ResolveFile(Path.GetDirectoryName(_target)!, Path.GetFileName(_target));
        if (File.Exists(_target) || Directory.Exists(_target) && Directory.EnumerateFileSystemEntries(_target).Any())
            throw new IOException("目标实例已存在且非空，请使用新名称；不会覆盖已有实例：" + Path.GetFileName(_target));
    }

    public void Commit(CancellationToken token, Action? beforeMove = null)
    {
        if (_committed) throw new InvalidOperationException("安装事务已提交。");
        token.ThrowIfCancellationRequested();
        RejectOccupiedTarget();
        var reservation = DirectoryPath + "-reservation";
        var reserved = false;
        try
        {
            if (Directory.Exists(_target))
            {
                Directory.Move(_target, reservation);
                reserved = true;
                if (Directory.EnumerateFileSystemEntries(reservation).Any())
                    throw new IOException("目标目录在安装期间发生变化，已停止提交。");
            }
            beforeMove?.Invoke();
            token.ThrowIfCancellationRequested();
            Directory.Move(DirectoryPath, _target);
            _committed = true;
        }
        catch (Exception ex)
        {
            if (reserved)
            {
                try { Directory.Move(reservation, _target); }
                catch (Exception rollback)
                {
                    throw new IOException($"安装提交和空目录恢复失败，保留恢复目录：{reservation}", new AggregateException(ex, rollback));
                }
            }
            throw;
        }
        if (reserved)
        {
            try { Directory.Delete(reservation); }
            catch (Exception ex) { AppLog.Error(ex, "cleanup installation reservation"); }
        }
    }

    internal static void RenameProfile(string directory, string oldId, string newId)
    {
        SafePaths.FileName(oldId);
        SafePaths.FileName(newId);
        var path = SafePaths.ResolveFile(directory, oldId + ".json");
        var profile = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                      ?? throw new InvalidDataException("安装结果 JSON 无效。");
        profile["id"] = newId;
        AtomicFile.WriteText(SafePaths.ResolveFile(directory, newId + ".json"), profile.ToJsonString());
        if (!oldId.Equals(newId, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(path);
            var jar = SafePaths.ResolveFile(directory, oldId + ".jar");
            if (File.Exists(jar)) File.Move(jar, SafePaths.ResolveFile(directory, newId + ".jar"));
        }
    }

    internal static void CopyTree(string source, string target, CancellationToken token, bool shared = false)
    {
        SafePaths.ResolveFile(source, ".mtl-probe");
        SafePaths.ResolveFile(target, ".mtl-probe");
        Directory.CreateDirectory(target);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            SafePaths.ResolveFile(source, name);
            var destination = SafePaths.ResolveFile(target, name);
            if (Directory.Exists(entry)) { CopyTree(entry, destination, token, shared); continue; }
            if (!shared) { File.Copy(entry, destination, overwrite: false); continue; }
            // 共享库不直接覆盖，避免中断破坏另一实例；同名不同内容明确冲突。
            var temp = SafePaths.ResolveFile(target, name + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.Copy(entry, temp);
                token.ThrowIfCancellationRequested();
                SafePaths.ResolveFile(target, name);
                if (!File.Exists(destination))
                {
                    try { File.Move(temp, destination); continue; }
                    catch (IOException) when (File.Exists(destination)) { }
                }
                using var a = File.OpenRead(temp);
                using var b = File.OpenRead(destination);
                if (a.Length != b.Length || !SHA256.HashData(a).SequenceEqual(SHA256.HashData(b)))
                    throw new IOException("共享依赖同名但内容不同，未覆盖：" + destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_committed && Directory.Exists(DirectoryPath))
            {
                SafePaths.ResolveFile(DirectoryPath, ".mtl-probe");
                Directory.Delete(DirectoryPath, true);
            }
        }
        catch (Exception ex) { AppLog.Error(ex, "cleanup staged installation"); }
        finally { Active.TryRemove(_key, out _); }
    }
}
