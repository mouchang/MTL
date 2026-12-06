using System.Diagnostics;
using System.IO;
using System.Text;

namespace MutsumiLauncher.Services;

internal sealed record GameProcessState(long Generation, int ProcessId, bool Running, int? ExitCode);
internal sealed record GameProcessStart(int ProcessId, Task Completion);

/// <summary>每个游戏独立持有租约直到退出和日志排空。只有最新一次启动可发布全局状态。</summary>
internal sealed class GameProcessSupervisor
{
    private readonly object _sync = new();
    private readonly object _logSync = new();
    private readonly Func<ProcessStartInfo, IGameProcess> _create;
    private readonly Action<string, string> _append;
    private readonly TimeSpan _drainTimeout;
    private IGameProcess? _active;
    private GameProcessState _state = new(0, 0, false, null);
    internal GameProcessSupervisor(Func<ProcessStartInfo, IGameProcess>? create = null, Action<string, string>? append = null,
        TimeSpan? drainTimeout = null)
    {
        _create = create ?? (info => new SystemGameProcess(info));
        _append = append ?? ((path, line) => File.AppendAllText(path, line + Environment.NewLine));
        _drainTimeout = drainTimeout ?? TimeSpan.FromSeconds(3);
    }
    internal GameProcessState State { get { lock (_sync) return _state; } }
    internal Process? ActiveProcess { get { lock (_sync) return _active?.Native; } }

    internal GameProcessStart Start(ProcessStartInfo info, string logPath, Func<IDisposable> acquireLease, CancellationToken token, Action<int>? onStarted = null)
    {
        token.ThrowIfCancellationRequested();
        var process = _create(info);
        IDisposable? lease = null;
        long generation; int pid;
        try
        {
            lease = acquireLease();
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                if (!process.Start()) throw new IOException("未能创建游戏进程。");
                // 创建成功后诊断信息读取失败不能把活进程当成启动失败释放租约。
                try { pid = process.Id; }
                catch (Exception ex) { AppLog.Error(ex, "read started game pid"); pid = 0; }
                generation = _state.Generation + 1;
                _active = process;
                _state = new(generation, pid, true, null);
            }
        }
        catch
        {
            try { lease?.Dispose(); }
            finally { process.Dispose(); }
            throw;
        }
        // 不把启动方 token 传给监管：进程创建成功即提交，之后取消准备任务不能释放运行租约。
        var completion = Task.Run(() => MonitorAsync(process, generation, logPath, lease));
        try { onStarted?.Invoke(pid); }
        catch (Exception ex) { AppLog.Error(ex, "notify started game"); }
        return new(pid, completion);
    }

    internal bool KillActive()
    {
        // 只锁住选择/发送终止信号，不持锁等待退出或日志排空。
        lock (_sync)
        {
            if (_active is null) return false;
            try { if (_active.HasExited) return false; _active.Kill(); return true; }
            catch (Exception ex) { AppLog.Error(ex, "kill game process"); return false; }
        }
    }

    private async Task MonitorAsync(IGameProcess process, long generation, string logPath, IDisposable lease)
    {
        using var drain = new CancellationTokenSource();
        var output = Task.Run(() => PumpAsync(() => process.Output, logPath, drain.Token));
        var error = Task.Run(() => PumpAsync(() => process.Error, logPath, drain.Token));
        int? exit = null;
        try
        {
            try { await process.WaitForExitAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                AppLog.Error(ex, "wait game exit");
                // 监听初始化失败时降级轮询，不能提前释放仍活着的进程租约。
                while (true)
                {
                    try { if (process.HasExited) break; }
                    catch { /* 未能确认已退出时保守保留运行租约，下一轮再查。 */ }
                    await Task.Delay(100).ConfigureAwait(false);
                }
            }
            try { exit = process.ExitCode; }
            catch (Exception ex) { AppLog.Error(ex, "read game exit code"); }
        }
        finally
        {
            // 子进程可能继承 stdout 句柄，不能因此无限持有迁移/实例运行租约。
            drain.CancelAfter(_drainTimeout);
            try { await Task.WhenAll(output, error).ConfigureAwait(false); }
            finally
            {
                lock (_sync)
                {
                    if (_state.Generation == generation)
                    { _active = null; _state = new(generation, _state.ProcessId, false, exit); }
                }
                try { process.Dispose(); }
                catch (Exception ex) { AppLog.Error(ex, "dispose game process"); }
                try { lease.Dispose(); }
                catch (Exception ex) { AppLog.Error(ex, "release game running lease"); }
            }
        }
    }

    private async Task PumpAsync(Func<TextReader> readerFactory, string path, CancellationToken token)
    {
        var writeFailureReported = false;
        try
        {
            var reader = readerFactory(); var chars = new char[4096]; var line = new StringBuilder(); var overflow = false; int count;
            while ((count = await reader.ReadAsync(chars.AsMemory(), token).ConfigureAwait(false)) > 0)
            {
                for (var index = 0; index < count; index++)
                {
                    var value = chars[index];
                    if (value == '\n') { Write(overflow ? "[过长日志行已省略]" : line.ToString().TrimEnd('\r')); line.Clear(); overflow = false; }
                    else if (!overflow)
                    {
                        if (line.Length >= 16384) { overflow = true; line.Clear(); }
                        else line.Append(value);
                    }
                }
            }
            if (overflow || line.Length > 0) Write(overflow ? "[过长日志行已省略]" : line.ToString());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { AppLog.Error(ex, "read game output"); }

        void Write(string value)
        {
            try
            {
                var safe = LogRedactor.Redact(value);
                // stdout/stderr 共用一个写入口，避免并发追加时互相抢占文件导致丢行。
                lock (_logSync) _append(path, safe);
            }
            catch (Exception ex)
            {
                // 日志盘不可写时仍排空管道；避免游戏每行输出都放大成一份完整异常日志。
                if (!writeFailureReported) { writeFailureReported = true; AppLog.Error(ex, "write game output"); }
            }
        }
    }
}

internal interface IGameProcess : IDisposable
{
    Process? Native { get; }
    int Id { get; }
    bool Start();
    TextReader Output { get; }
    TextReader Error { get; }
    Task WaitForExitAsync();
    int ExitCode { get; }
    bool HasExited { get; }
    void Kill();
}

internal sealed class SystemGameProcess(ProcessStartInfo info) : IGameProcess
{
    private readonly Process _process = new() { StartInfo = info };
    public Process Native => _process;
    public int Id => _process.Id;
    public bool Start() => _process.Start();
    public TextReader Output => _process.StandardOutput;
    public TextReader Error => _process.StandardError;
    public Task WaitForExitAsync() => _process.WaitForExitAsync();
    public int ExitCode => _process.ExitCode;
    public bool HasExited => _process.HasExited;
    public void Kill() { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
    public void Dispose() => _process.Dispose();
}
