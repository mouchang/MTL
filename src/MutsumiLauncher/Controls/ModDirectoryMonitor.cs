using System.IO;
using System.Windows.Threading;
using MutsumiLauncher.Services;

namespace MutsumiLauncher.Controls;

/// <summary>一代目录监听。后台建立订阅，事件风暴只排一个 UI 通知；释放后迟到事件和订阅均丢弃。</summary>
internal sealed class ModDirectoryMonitor : IDisposable
{
    private readonly UiRefreshQueue _queue;
    private readonly Func<string, Action, IDisposable> _subscribe;
    private readonly object _sync = new();
    private IDisposable? _subscription;
    private bool _disposed;

    internal ModDirectoryMonitor(Dispatcher dispatcher, Action refresh, Func<string, Action, IDisposable>? subscribe = null)
    {
        _queue = new(dispatcher, refresh, TimeSpan.FromMilliseconds(400));
        _subscribe = subscribe ?? Subscribe;
    }

    internal async Task StartAsync(string directory)
    {
        try
        {
            var subscription = await Task.Run(() => _subscribe(directory, _queue.Request));
            lock (_sync)
            {
                if (_disposed) subscription.Dispose();
                else { _subscription?.Dispose(); _subscription = subscription; }
            }
        }
        catch (Exception ex) { AppLog.Error(ex, "watch mods " + directory); }
    }

    private static IDisposable Subscribe(string directory, Action changed) => new DirectorySubscription(directory, changed);

    private sealed class DirectorySubscription : IDisposable
    {
        private readonly string _target;
        private readonly Action _changed;
        private readonly object _sync = new();
        private readonly List<FileSystemWatcher> _watchers = [];
        private bool _disposed;
        private int _repairQueued;

        internal DirectorySubscription(string directory, Action changed)
        {
            _target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            _changed = changed;
            try { Rebuild(); }
            catch { Dispose(); throw; }
        }

        private void Rebuild()
        {
            lock (_sync)
            {
                if (_disposed) return;
                foreach (var watcher in _watchers) watcher.Dispose();
                _watchers.Clear();
                SafePaths.ResolveFile(_target, ".mtl-probe");
                // 只订阅 mods 的直接文件和最近已有父目录，不递归监听整个游戏目录。
                var parent = Path.GetDirectoryName(_target) ?? _target;
                while (!Directory.Exists(parent)) parent = Path.GetDirectoryName(parent) ?? throw new DirectoryNotFoundException(_target);
                Add(parent);
                if (Directory.Exists(_target) && !parent.Equals(_target, StringComparison.OrdinalIgnoreCase)) Add(_target);
            }
        }

        private void Add(string directory)
        {
            var watcher = new FileSystemWatcher(directory)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            watcher.Created += (_, e) => Notify(e.FullPath);
            watcher.Deleted += (_, e) => Notify(e.FullPath);
            watcher.Changed += (_, e) => Notify(e.FullPath);
            watcher.Renamed += (_, e) => { Notify(e.FullPath); Notify(e.OldFullPath); };
            watcher.Error += (_, _) => Repair();
            _watchers.Add(watcher);
            watcher.EnableRaisingEvents = true;
        }

        private void Notify(string path)
        {
            if (string.Equals(Path.GetDirectoryName(path), _target, StringComparison.OrdinalIgnoreCase)) _changed();
            else if (path.Equals(_target, StringComparison.OrdinalIgnoreCase)
                || _target.StartsWith(Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) Repair();
        }

        private void Repair()
        {
            _changed(); // 包括缓冲区溢出：重新读快照，不能静默保留旧列表。
            if (Interlocked.Exchange(ref _repairQueued, 1) != 0) return;
            _ = Task.Run(() =>
            {
                try { Rebuild(); }
                catch (Exception ex) { AppLog.Error(ex, "repair mods watcher " + _target); }
                finally { Interlocked.Exchange(ref _repairQueued, 0); _changed(); }
            });
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                foreach (var watcher in _watchers) watcher.Dispose();
                _watchers.Clear();
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _subscription?.Dispose(); _subscription = null;
        }
        _queue.Dispose();
    }
}
