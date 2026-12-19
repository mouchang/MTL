using System.Windows.Threading;

namespace MutsumiLauncher.Controls;

/// <summary>将工作线程的频繁通知合并为至多每 100ms 一次 UI 刷新，不阻塞下载线程。</summary>
internal sealed class UiRefreshQueue : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly Action _refresh;
    private int _queued;
    private volatile bool _disposed;
    internal UiRefreshQueue(Dispatcher dispatcher, Action refresh, TimeSpan? interval = null)
    {
        _dispatcher = dispatcher;
        _refresh = refresh;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = interval ?? TimeSpan.FromMilliseconds(100) };
        _timer.Tick += Tick;
    }
    internal void Request()
    {
        if (_disposed || _dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _queued, 1) != 0) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_disposed) _timer.Start();
        }));
    }
    private void Tick(object? sender, EventArgs e)
    {
        _timer.Stop();
        Interlocked.Exchange(ref _queued, 0);
        if (!_disposed) _refresh();
    }
    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= Tick;
    }
}
