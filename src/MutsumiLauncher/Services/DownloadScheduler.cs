namespace MutsumiLauncher.Services;

/// <summary>下载连接的动态 FIFO 预算；降低上限不终止在途连接，只暂停发放新租约。探测与正文共享预算。</summary>
internal sealed class DownloadScheduler
{
    private readonly object _sync = new();
    private readonly LinkedList<Waiter> _waiting = new();
    private int _limit;
    private int _active;
    private int _files;

    internal DownloadScheduler(int limit) => Limit = limit;
    internal int Limit
    {
        get { lock (_sync) return _limit; }
        set
        {
            if (value is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(value), "下载连接数必须为 1～256。");
            lock (_sync) { _limit = value; Dispatch(); }
        }
    }
    internal int ActiveFiles => Volatile.Read(ref _files);
    internal IDisposable EnterFile()
    {
        Interlocked.Increment(ref _files);
        return new Lease(() => Interlocked.Decrement(ref _files));
    }
    internal async Task<IDisposable> AcquireAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var waiter = new Waiter(token);
        lock (_sync) { waiter.Node = _waiting.AddLast(waiter); Dispatch(); }
        using var registration = token.Register(() =>
        {
            lock (_sync)
            {
                if (waiter.Node?.List is null) return;
                _waiting.Remove(waiter.Node);
                waiter.Completion.TrySetCanceled(token);
                Dispatch();
            }
        });
        return await waiter.Completion.Task.ConfigureAwait(false);
    }
    private void Dispatch()
    {
        while (_active < _limit && _waiting.First is { } node)
        {
            _waiting.RemoveFirst();
            var waiter = node.Value;
            if (waiter.Token.IsCancellationRequested) { waiter.Completion.TrySetCanceled(waiter.Token); continue; }
            _active++;
            waiter.Completion.SetResult(new Lease(() => { lock (_sync) { _active--; Dispatch(); } }));
        }
    }
    private sealed class Waiter(CancellationToken token)
    {
        internal readonly CancellationToken Token = token;
        internal readonly TaskCompletionSource<IDisposable> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal LinkedListNode<Waiter>? Node;
    }
    private sealed class Lease(Action release) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) release(); }
    }
}

internal readonly record struct DownloadTuning(int MaxPieces, long PieceSize, int StallSeconds, bool AggressiveSwitch)
{
    internal static DownloadTuning For(bool proxied) => proxied ? new(4, 8 * 1024 * 1024, 30, false) : new(8, 4 * 1024 * 1024, 10, true);
    internal int PieceCap(int connections, int activeFiles) => Math.Clamp(connections / Math.Max(1, activeFiles), 1, MaxPieces);

    internal IReadOnlyList<(long Start, long End)> Plan(long size, int cap)
    {
        if (size <= 0 || cap <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        var count = (int)Math.Clamp(size / PieceSize, 1, Math.Min(MaxPieces, cap));
        // 小文件仍可双段，但连接预算为 1 时不能强制至少两段。
        if (cap > 1) count = Math.Max(2, count);
        count = (int)Math.Min(size, count);
        var width = size / count;
        var extra = size % count;
        var pieces = new List<(long, long)>(count);
        var start = 0L;
        for (var index = 0; index < count; index++)
        {
            var length = width + (index < extra ? 1 : 0);
            pieces.Add((start, start + length - 1));
            start += length;
        }
        return pieces;
    }
}
