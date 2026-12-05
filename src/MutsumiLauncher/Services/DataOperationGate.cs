namespace MutsumiLauncher.Services;

/// <summary>普通操作可并行，迁移独占。只协调本进程，不替代跨进程文件锁。</summary>
internal static class DataOperationGate
{
    private static readonly object Sync = new();
    private static int _operations;
    private static bool _migrating;

    public static IDisposable EnterOperation()
    {
        lock (Sync)
        {
            if (_migrating) throw new InvalidOperationException("正在迁移数据，请等待迁移结束后重试。");
            _operations++;
            return new Lease(false);
        }
    }

    public static IDisposable EnterMigration()
    {
        lock (Sync)
        {
            if (_migrating || _operations != 0)
                throw new InvalidOperationException("游戏、安装或文件操作仍在进行，请等待结束后再迁移。");
            _migrating = true;
            return new Lease(true);
        }
    }

    private sealed class Lease(bool migration) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Sync)
            {
                if (migration) _migrating = false;
                else _operations--;
            }
        }
    }
}
