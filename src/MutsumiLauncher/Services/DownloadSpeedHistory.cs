namespace MutsumiLauncher.Services;

/// <summary>一次文件下载的有界速度样本；不足三份不判断慢源，避免不同文件/网络的旧速度互相误伤。</summary>
internal sealed class DownloadSpeedHistory
{
    private readonly object _sync = new();
    private readonly Queue<long> _samples = new();
    internal void Observe(long speed)
    {
        if (speed < 0) return;
        lock (_sync) { _samples.Enqueue(speed); while (_samples.Count > 48) _samples.Dequeue(); }
    }
    internal long SlowThreshold
    {
        get
        {
            lock (_sync)
            {
                if (_samples.Count < 3) return 0;
                var values = _samples.Order().ToArray();
                // 既低于其它分段中位数的1/6，又低于32KiB/s，才视为慢。
                return Math.Min(32 * 1024, values[values.Length / 2] / 6);
            }
        }
    }
}
