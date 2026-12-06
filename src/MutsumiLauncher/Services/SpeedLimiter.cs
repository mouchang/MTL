using System.Diagnostics;

namespace MutsumiLauncher.Services;

/// <summary>
/// 全局下载限速（令牌桶）。所有下载线程共用一份预算，
/// 每个线程读完一块就按额度等待，总带宽稳定在设定值附近。
/// </summary>
public sealed class SpeedLimiter
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Func<double> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private double _tokens;
    private double _lastTime;
    private long _perSecond;

    public SpeedLimiter() : this(() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, Task.Delay) { }
    internal SpeedLimiter(Func<double> now, Func<TimeSpan, CancellationToken, Task> delay) { _now = now; _delay = delay; }

    /// <summary>当前限速（字节/秒），0 表示不限速。</summary>
    public long BytesPerSecond
    {
        get
        {
            lock (_gate) return _perSecond;
        }
    }

    /// <summary>设置限速；设为 0 立即解除限制。</summary>
    public void Configure(long bytesPerSecond)
    {
        lock (_gate)
        {
            if (_perSecond == bytesPerSecond) return;

            _perSecond = Math.Max(0, bytesPerSecond);
            _lastTime = _now();
            _tokens = _perSecond > 0 ? Capacity / 4 : 0;
        }
    }

    /// <summary>预支 <paramref name="bytes"/> 字节额度，不够就等够为止。</summary>
    public async Task AcquireAsync(int bytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes <= 0) return;
        lock (_gate) { if (_perSecond <= 0) return; }
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var remaining = (double)bytes;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TimeSpan wait;
                lock (_gate)
                {
                    if (_perSecond <= 0) return;
                    Refill();
                    var granted = Math.Min(remaining, _tokens);
                    _tokens -= granted; remaining -= granted;
                    if (remaining <= 0) return;
                    // 每次等待都重新结算真实额度；多个下载不能同时花同一份预算，也不能截断长等待丢弃欠额。
                    wait = TimeSpan.FromSeconds(Math.Clamp(remaining / _perSecond, .001, .1));
                }
                await _delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }
        finally { _turn.Release(); }
    }

    private double Capacity => _perSecond > 0 ? Math.Max(128 * 1024, _perSecond / 4.0) : 0;

    private void Refill()
    {
        var now = _now();
        var elapsed = Math.Max(0, now - _lastTime);
        _lastTime = now;

        if (_perSecond <= 0) return;

        _tokens = Math.Min(Capacity, _tokens + elapsed * _perSecond);
    }
}
