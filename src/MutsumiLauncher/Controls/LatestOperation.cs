namespace MutsumiLauncher.Controls;

/// <summary>UI 线程拥有的只读异步操作槽；替换、关闭或切换实例时取消旧任务并拒绝迟到结果。</summary>
internal sealed class LatestOperation : IDisposable
{
    private CancellationTokenSource? _current;
    private long _generation;
    internal Lease Begin()
    {
        Cancel();
        _current = new CancellationTokenSource();
        return new Lease(this, _current.Token, Volatile.Read(ref _generation));
    }
    internal void Cancel()
    {
        var current = _current;
        _current = null;
        Interlocked.Increment(ref _generation);
        if (current is null) return;
        current.Cancel();
        current.Dispose();
    }
    public void Dispose() => Cancel();
    internal readonly record struct Lease(LatestOperation Owner, CancellationToken Token, long Generation)
    {
        internal bool IsCurrent => !Token.IsCancellationRequested && Volatile.Read(ref Owner._generation) == Generation;
    }
}
