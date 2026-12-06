using System.IO;
using MutsumiLauncher.Controls;
using MutsumiLauncher.Services;

internal static class SettingsWorkflowTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        var state = new DirectoryChangeState(Path.Combine(root, "game"), Path.Combine(root, "data"), false, false, false);
        DirectoryChangeWorkflow Workflow(Action<DirectoryKind, string>? commit = null,
            Func<string, string, CancellationToken, PathMigrator.Result>? copy = null,
            Func<DirectoryChangeState>? read = null) => new(read ?? (() => state), commit ?? ((_, _) => { }), copy);
        check("目录变更准备固定类型路径且不按前缀误判兄弟目录", () =>
        {
            var request = Workflow().Prepare(DirectoryKind.Game, Path.Combine(root, "game-other"));
            Assert(request.Kind == DirectoryKind.Game && request.Source == state.GameRoot && request.Target == Path.Combine(root, "game-other"));
            Assert(Workflow().Prepare(DirectoryKind.Data, Path.Combine(root, "new-data")).Source == state.DataRoot);
        });
        check("目录变更拒绝相同与互相包含路径", () =>
        {
            Reject(() => Workflow().Prepare(DirectoryKind.Game, state.GameRoot));
            Reject(() => Workflow().Prepare(DirectoryKind.Game, Path.Combine(state.GameRoot, "child")));
            Reject(() => Workflow().Prepare(DirectoryKind.Game, root));
            Reject(() => Workflow().Prepare(DirectoryKind.Game, ""));
        });
        check("目录变更拒绝待重启活动任务和环境变量覆盖", () =>
        {
            foreach (var blocked in new[] { state with { Pending = true }, state with { ActiveTasks = true }, state with { EnvironmentOverride = true } })
                Reject(() => Workflow(read: () => blocked).Prepare(DirectoryKind.Game, Path.Combine(root, "target")));
        });
        check("目录变更确认后再次检查任务与原目录身份", () =>
        {
            var current = state;
            var calls = 0;
            var workflow = Workflow((_, _) => calls++, read: () => current);
            var request = workflow.Prepare(DirectoryKind.Game, Path.Combine(root, "target"));
            current = state with { ActiveTasks = true };
            Reject(() => workflow.ApplyAsync(request, false).GetAwaiter().GetResult());
            current = state with { GameRoot = Path.Combine(root, "different") };
            Reject(() => workflow.ApplyAsync(request, false).GetAwaiter().GetResult());
            Assert(calls == 0);
        });
        check("目录迁移复制失败不提交新路径", () =>
        {
            var commits = 0;
            var workflow = Workflow((_, _) => commits++, (_, _, _) => new(false, 0, 0, "fixture copy failure"));
            Reject(() => workflow.ApplyAsync(workflow.Prepare(DirectoryKind.Game, Path.Combine(root, "target")), true).GetAwaiter().GetResult());
            Assert(commits == 0);
            using var operation = DataOperationGate.EnterOperation();
        });
        check("目录迁移复制和提交均持有独占租约且后台执行", () =>
        {
            var caller = Environment.CurrentManagedThreadId; var copied = false; var committed = false;
            var workflow = Workflow((kind, target) =>
            {
                Assert(copied && kind == DirectoryKind.Game && target == Path.Combine(root, "target") && caller != Environment.CurrentManagedThreadId);
                Reject(() => DataOperationGate.EnterOperation()); committed = true;
            }, (_, _, _) =>
            {
                Assert(caller != Environment.CurrentManagedThreadId);
                Reject(() => DataOperationGate.EnterOperation()); copied = true; return new(true, 1, 3, null);
            });
            workflow.ApplyAsync(workflow.Prepare(DirectoryKind.Game, Path.Combine(root, "target")), true).GetAwaiter().GetResult();
            Assert(committed);
            using var migration = DataOperationGate.EnterMigration();
        });
        check("目录变更提交失败释放独占租约", () =>
        {
            var workflow = Workflow((_, _) => throw new IOException("fixture commit failure"));
            Reject(() => workflow.ApplyAsync(workflow.Prepare(DirectoryKind.Game, Path.Combine(root, "target")), false).GetAwaiter().GetResult());
            using var operation = DataOperationGate.EnterOperation();
        });
        check("目录变更普通操作进行中拒绝迁移", () =>
        {
            var copies = 0;
            var workflow = Workflow(copy: (_, _, _) => { copies++; return new(true, 0, 0, null); });
            var request = workflow.Prepare(DirectoryKind.Game, Path.Combine(root, "target"));
            using (DataOperationGate.EnterOperation()) Reject(() => workflow.ApplyAsync(request, true).GetAwaiter().GetResult());
            Assert(copies == 0);
        });
        check("目录变更预取消不复制提交或测量", () =>
        {
            var calls = 0;
            var workflow = new DirectoryChangeWorkflow(() => state, (_, _) => calls++, (_, _, _) => { calls++; return new(true, 0, 0, null); },
                (_, _) => { calls++; return (0, 0); });
            var request = workflow.Prepare(DirectoryKind.Game, Path.Combine(root, "target"));
            Cancelled(() => workflow.ApplyAsync(request, true, new(true)).GetAwaiter().GetResult());
            Cancelled(() => workflow.MeasureAsync(request, new(true)).GetAwaiter().GetResult());
            Cancelled(() => PathMigrator.Measure("missing-fixture", new(true)));
            Assert(calls == 0);
        });
        check("目录测量后台执行并传播固定来源和取消令牌", () =>
        {
            var caller = Environment.CurrentManagedThreadId;
            using var cancellation = new CancellationTokenSource();
            var workflow = new DirectoryChangeWorkflow(() => state, (_, _) => { }, measure: (source, token) =>
            {
                Assert(caller != Environment.CurrentManagedThreadId && source == state.GameRoot && token == cancellation.Token);
                return (12, 34);
            });
            var result = workflow.MeasureAsync(workflow.Prepare(DirectoryKind.Game, Path.Combine(root, "target")), cancellation.Token).GetAwaiter().GetResult();
            Assert(result == (12, 34));
        });
        check("目录迁移复制完成前取消不提交路径", () =>
        {
            using var cancellation = new CancellationTokenSource(); var commits = 0;
            var workflow = Workflow((_, _) => commits++, (_, _, _) => { cancellation.Cancel(); return new(true, 1, 3, null); });
            Cancelled(() => workflow.ApplyAsync(workflow.Prepare(DirectoryKind.Game, Path.Combine(root, "target")), true, cancellation.Token).GetAwaiter().GetResult());
            Assert(commits == 0);
            using var operation = DataOperationGate.EnterOperation();
        });
        check("主题颜色输入只接受RGB或ARGB十六进制", () =>
        {
            foreach (var value in new[] { "#aAbBcC", "001122", " #80112233 " }) Assert(ThemeColorEditor.IsValidHex(value));
            foreach (var value in new[] { "", "red", "#FFF", "#GG1122", "##112233", "#1122334455", "11 2233" }) Assert(!ThemeColorEditor.IsValidHex(value));
            Assert(!ThemeColorEditor.IsValidHex(null));
        });
        check("缓存统计预取消在扫描路径前生效", () => Cancelled(() => CacheService.GetSize([Path.Combine(root, "missing-cache")], new(true))));
        if (memoryOnly) return;

        (string Source, string Target) Pair()
        {
            var parent = Path.Combine(root, "settings-" + Guid.NewGuid().ToString("N"));
            var source = Path.Combine(parent, "source"); Directory.CreateDirectory(source);
            return (source, Path.Combine(parent, "target"));
        }
        check("目录服务真实复制校验后提交且保留旧目录", () =>
        {
            var (source, target) = Pair(); File.WriteAllText(Path.Combine(source, "fixture"), "content");
            var committed = false;
            var workflow = new DirectoryChangeWorkflow(() => state with { GameRoot = source }, (_, path) =>
            {
                Assert(path == target && File.ReadAllText(Path.Combine(target, "fixture")) == "content"); committed = true;
            });
            workflow.ApplyAsync(workflow.Prepare(DirectoryKind.Game, target), true).GetAwaiter().GetResult();
            Assert(committed && File.ReadAllText(Path.Combine(source, "fixture")) == "content");
        });
        check("目录服务数据只换路径拒绝非空目标", () =>
        {
            var (source, target) = Pair(); Directory.CreateDirectory(target); File.WriteAllText(Path.Combine(target, "config.json"), "other-config");
            var commits = 0;
            var workflow = new DirectoryChangeWorkflow(() => state with { DataRoot = source }, (_, _) => commits++);
            Reject(() => workflow.ApplyAsync(workflow.Prepare(DirectoryKind.Data, target), false).GetAwaiter().GetResult());
            Assert(commits == 0 && File.ReadAllText(Path.Combine(target, "config.json")) == "other-config");
        });
        check("目录服务迁移冲突不覆盖原文件也不提交", () =>
        {
            var (source, target) = Pair(); Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(source, "fixture"), "old"); File.WriteAllText(Path.Combine(target, "fixture"), "other");
            var commits = 0;
            var workflow = new DirectoryChangeWorkflow(() => state with { GameRoot = source }, (_, _) => commits++);
            Reject(() => workflow.ApplyAsync(workflow.Prepare(DirectoryKind.Game, target), true).GetAwaiter().GetResult());
            Assert(commits == 0 && File.ReadAllText(Path.Combine(source, "fixture")) == "old" && File.ReadAllText(Path.Combine(target, "fixture")) == "other");
        });
        check("缓存服务统计清理限定给定根且不重复统计重叠根", () =>
        {
            var (source, target) = Pair(); Directory.CreateDirectory(Path.Combine(source, "nested")); Directory.CreateDirectory(target);
            File.WriteAllBytes(Path.Combine(source, "one"), new byte[3]); File.WriteAllBytes(Path.Combine(source, "nested", "two"), new byte[5]);
            File.WriteAllText(Path.Combine(target, "keep"), "outside");
            string[] roots = [source, Path.Combine(source, "nested")];
            Assert(CacheService.GetSize(roots) == 8);
            Assert(CacheService.Clear(roots) == (2, 8L) && File.ReadAllText(Path.Combine(target, "keep")) == "outside");
        });
        check("缓存服务拒绝链接目录和文件不影响外部目标", () =>
        {
            var (source, target) = Pair(); Directory.CreateDirectory(target); File.WriteAllText(Path.Combine(target, "keep"), "outside");
            var link = Path.Combine(source, "link"); var fileLink = Path.Combine(source, "linked-file");
            Directory.CreateSymbolicLink(link, target); File.CreateSymbolicLink(fileLink, Path.Combine(target, "keep"));
            try
            {
                Assert(CacheService.GetSize([source]) == 0 && CacheService.Clear([source]) == (0, 0L));
                Assert(File.ReadAllText(Path.Combine(target, "keep")) == "outside");
            }
            finally { File.Delete(fileLink); Directory.Delete(link); }
        });
        check("缓存清理在迁移独占期间拒绝删除", () =>
        {
            var (source, _) = Pair(); File.WriteAllText(Path.Combine(source, "keep"), "fixture");
            using (DataOperationGate.EnterMigration()) Reject(() => CacheService.Clear([source]));
            Assert(File.Exists(Path.Combine(source, "keep")));
        });
    }

    private static void Cancelled(Action action)
    {
        try { action(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("预期取消");
    }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException) { return; }
        throw new Exception("预期拒绝");
    }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("设置工作流断言失败"); }
}
