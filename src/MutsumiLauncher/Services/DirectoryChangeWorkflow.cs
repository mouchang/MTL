using System.IO;

namespace MutsumiLauncher.Services;

internal enum DirectoryKind { Game, Data }
internal sealed record DirectoryChangeState(string GameRoot, string DataRoot, bool Pending, bool ActiveTasks, bool EnvironmentOverride);
internal sealed record DirectoryChangeRequest(DirectoryKind Kind, string Source, string Target);

/// <summary>设置页的目录变更编排。测量只读；确认后独占迁移，复制成功才提交下次启动的路径，永不删除旧目录。</summary>
internal sealed class DirectoryChangeWorkflow
{
    private readonly Func<DirectoryChangeState> _state;
    private readonly Action<DirectoryKind, string> _commit;
    private readonly Func<string, string, CancellationToken, PathMigrator.Result> _copy;
    private readonly Func<string, CancellationToken, (int Files, long Bytes)> _measure;

    internal DirectoryChangeWorkflow(Func<DirectoryChangeState>? state = null, Action<DirectoryKind, string>? commit = null,
        Func<string, string, CancellationToken, PathMigrator.Result>? copy = null,
        Func<string, CancellationToken, (int Files, long Bytes)>? measure = null)
    {
        _state = state ?? (() => new(GamePaths.Root, AppPaths.DataRoot,
            AppPaths.PendingDataRoot is not null || GamePaths.PendingRoot is not null,
            GameLauncher.ActiveProcess is not null || DownloadCenter.ActiveCount > 0,
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MTL_GAME_DIR"))));
        _commit = commit ?? ((kind, path) => { if (kind == DirectoryKind.Data) AppPaths.SetDataRoot(path); else GamePaths.SetRoot(path); });
        _copy = copy ?? ((source, target, token) => PathMigrator.CopyDirectory(source, target, cancellationToken: token));
        _measure = measure ?? PathMigrator.Measure;
    }

    internal void EnsureAvailable() => EnsureAvailable(_state());

    private static void EnsureAvailable(DirectoryChangeState state)
    {
        if (state.Pending) throw new InvalidOperationException("已有待生效的目录设置，请先重启启动器。");
        if (state.ActiveTasks) throw new InvalidOperationException("请先退出游戏并等待下载/安装任务结束，再更换目录。");
        if (state.EnvironmentOverride) throw new InvalidOperationException("当前设置了 MTL_GAME_DIR 环境变量，请先移除该覆盖再更换目录。");
    }

    internal DirectoryChangeRequest Prepare(DirectoryKind kind, string target)
    {
        var state = _state();
        EnsureAvailable(state);
        return Validate(new(kind, kind == DirectoryKind.Data ? state.DataRoot : state.GameRoot, target));
    }

    private static DirectoryChangeRequest Validate(DirectoryChangeRequest request)
    {
        if (!Enum.IsDefined(request.Kind)) throw new ArgumentOutOfRangeException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.Source) || string.IsNullOrWhiteSpace(request.Target))
            throw new InvalidDataException("目录不能为空。");
        var normalized = request with { Source = Path.GetFullPath(request.Source), Target = Path.GetFullPath(request.Target) };
        if (PathMigrator.Overlaps(normalized.Source, normalized.Target))
            throw new InvalidDataException("新目录不能和旧目录相同，也不能互相包含。");
        SafePaths.ResolveFile(normalized.Source, ".mtl-probe");
        SafePaths.ResolveFile(normalized.Target, ".mtl-probe");
        return normalized;
    }

    internal Task<(int Files, long Bytes)> MeasureAsync(DirectoryChangeRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            var counts = _measure(request.Source, token);
            token.ThrowIfCancellationRequested();
            return counts;
        }, token);
    }

    internal async Task ApplyAsync(DirectoryChangeRequest request, bool copy, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        request = Validate(request);
        // 对话框打开或测量期间可能启动了任务，不能只依赖点击按钮时的检查。
        var state = _state();
        EnsureAvailable(state);
        var current = request.Kind == DirectoryKind.Data ? state.DataRoot : state.GameRoot;
        if (!InstanceOperationGate.CanonicalPath(current).Equals(InstanceOperationGate.CanonicalPath(request.Source), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前目录已改变，请重新选择。");
        using var migration = DataOperationGate.EnterMigration();
        await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (copy)
            {
                var result = _copy(request.Source, request.Target, token);
                token.ThrowIfCancellationRequested();
                if (!result.Ok) throw new IOException(result.Error ?? "迁移失败，旧目录保留。");
            }
            else if (request.Kind == DirectoryKind.Data && Directory.Exists(request.Target)
                && Directory.EnumerateFileSystemEntries(request.Target).Any())
                throw new IOException("只换目录时请选择空目录，避免覆盖已有配置。");
            token.ThrowIfCancellationRequested();
            _commit(request.Kind, request.Target);
        }, token);
    }
}
