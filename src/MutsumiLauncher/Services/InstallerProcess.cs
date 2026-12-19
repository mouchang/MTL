using System.Diagnostics;
using System.IO;
using System.Text;

namespace MutsumiLauncher.Services;

internal sealed class ProcessCleanupException(string message, Exception inner) : IOException(message, inner);

/// <summary>退出/取消均收齐输出；取消或超时先终止作业内进程树并确认作业清空。</summary>
internal static class InstallerProcess
{
    internal sealed record Result(int ExitCode, string Output);
    internal static async Task<Result> RunAsync(ProcessStartInfo info, TimeSpan limit,
        CancellationToken token, Action<string>? onLine = null)
    {
        token.ThrowIfCancellationRequested();
        info.UseShellExecute = false;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.CreateNoWindow = true;
        using var job = new InstallerProcessJob();
        using var process = new Process { StartInfo = info };
        var output = new StringBuilder();
        var sync = new object();
        void Receive(string? line)
        {
            if (line is null) return;
            lock (sync)
            {
                if (output.Length < 1024 * 1024) output.AppendLine(line);
                try { onLine?.Invoke(line); }
                catch (Exception ex) { AppLog.Error(ex, "installer output observer"); }
            }
        }
        process.OutputDataReceived += (_, e) => Receive(e.Data);
        process.ErrorDataReceived += (_, e) => Receive(e.Data);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limit);
        if (!process.Start()) throw new IOException("无法启动安装子进程。");
        var assigned = false;
        try
        {
            job.Assign(process);
            assigned = true;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(timeout.Token);
            await job.WaitForEmptyAsync(timeout.Token);
            return new(process.ExitCode, output.ToString());
        }
        catch (Exception failure)
        {
            try
            {
                if (assigned) job.Terminate();
                else if (!process.HasExited) process.Kill(entireProcessTree: true);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await process.WaitForExitAsync(stop.Token);
                if (assigned) await job.WaitForEmptyAsync(stop.Token);
                else throw new InvalidOperationException("安装器未加入进程作业，无法确认所有后代进程均已停止。");
            }
            catch (Exception cleanup)
            {
                throw new ProcessCleanupException("无法确认安装子进程停止；为避免继续写入时误删，请保留临时目录：" + info.WorkingDirectory,
                    new AggregateException(failure, cleanup));
            }
            token.ThrowIfCancellationRequested();
            if (failure is OperationCanceledException) throw new TimeoutException("安装子进程超时，已终止并等待退出。", failure);
            throw;
        }
    }
}
