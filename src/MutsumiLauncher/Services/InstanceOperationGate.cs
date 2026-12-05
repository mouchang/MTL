using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>按实际路径协调本进程的实例使用、运行和破坏性操作。Use 可嵌套，Exclusive/Running 不等待。</summary>
internal static class InstanceOperationGate
{
    internal enum Kind { Use, Running, Exclusive }
    private static readonly object Sync = new();
    private static readonly List<Lease> Active = [];

    internal static string CanonicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                current = new DirectoryInfo(current).ResolveLinkTarget(true)?.FullName
                          ?? throw new IOException("无法解析目录链接：" + current);
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    internal static Lease Enter(Kind kind, params string[] paths)
    {
        var normalized = paths.Select(CanonicalPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (normalized.Length == 0) throw new ArgumentException("必须指定操作目录。");
        lock (Sync)
        {
            if (Active.Any(other => (kind != Kind.Use || other.Mode != Kind.Use)
                && normalized.Any(path => other.Paths.Any(existing => Overlaps(path, existing)))))
                throw new InvalidOperationException("该实例或存档正在运行/操作中，请先退出游戏或等待文件操作完成。");
            var lease = new Lease(kind, normalized);
            Active.Add(lease);
            return lease;
        }
    }

    private static bool Overlaps(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase)
        || a.StartsWith(Path.EndsInDirectorySeparator(b) ? b : b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || b.StartsWith(Path.EndsInDirectorySeparator(a) ? a : a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal sealed class Lease(Kind mode, string[] paths) : IDisposable
    {
        internal Kind Mode { get; } = mode;
        internal string[] Paths { get; } = paths;
        private int _references = 1;
        private int _disposed;
        internal IDisposable Retain()
        {
            lock (Sync)
            {
                if (_references == 0) throw new ObjectDisposedException(nameof(Lease));
                _references++;
                return new Reference(this);
            }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Release();
        }
        private void Release()
        {
            lock (Sync)
            {
                if (_references == 0) return;
                if (--_references == 0) Active.Remove(this);
            }
        }
        private sealed class Reference(Lease lease) : IDisposable
        {
            private int _disposed;
            public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) lease.Release(); }
        }
    }
}
