using System.Diagnostics;
using System.IO;
using MutsumiLauncher.Services;

internal static class GameProcessTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Test(string name, Func<Task> test) => check(name, () => test().GetAwaiter().GetResult());
        Test("游戏进程预取消不创建对象或获取运行租约", async () =>
        {
            var created = 0; var acquired = 0;
            var service = new GameProcessSupervisor(_ => { created++; return new Fake(1); });
            await Reject<OperationCanceledException>(() => Task.FromResult(service.Start(new(), "fixture", () => { acquired++; return new Lease(); }, new(true))));
            Assert(created == 0 && acquired == 0 && !service.State.Running);
        });
        foreach (var mode in new[] { "false", "throw", "lease" }) Test("游戏进程启动前失败释放对象与已获取租约 " + mode, async () =>
        {
            var process = new Fake(1) { StartAction = () => mode == "throw" ? throw new IOException("fixture start") : false };
            var lease = new Lease(); var service = new GameProcessSupervisor(_ => process);
            await Reject<IOException>(() => Task.FromResult(service.Start(new(), "fixture", () => mode == "lease" ? throw new IOException("fixture lease") : lease, default)));
            Assert(process.Disposals == 1 && lease.Disposals == (mode == "lease" ? 0 : 1) && !service.State.Running && service.State.Generation == 0);
        });
        Test("游戏进程启动成功后调用取消不释放在途运行租约", async () =>
        {
            var process = new Fake(7); var lease = new Lease(); using var cancellation = new CancellationTokenSource();
            var service = new GameProcessSupervisor(_ => process, (_, _) => { });
            var started = service.Start(new(), "fixture", () => lease, cancellation.Token); cancellation.Cancel();
            Assert(started.ProcessId == 7 && service.State.Running && lease.Disposals == 0);
            process.Exit(3); await started.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            Assert(!service.State.Running && service.State.ExitCode == 3 && lease.Disposals == 1 && process.Disposals == 1);
        });
        Test("游戏获取租约期间取消在创建进程前释放且不发布状态", async () =>
        {
            using var cancellation = new CancellationTokenSource(); var starts = 0; var lease = new Lease();
            var process = new Fake(1) { StartAction = () => { starts++; return true; } };
            var service = new GameProcessSupervisor(_ => process);
            await Reject<OperationCanceledException>(() => Task.FromResult(service.Start(new(), "fixture", () => { cancellation.Cancel(); return lease; }, cancellation.Token)));
            Assert(starts == 0 && lease.Disposals == 1 && process.Disposals == 1 && !service.State.Running);
        });
        Test("游戏准备作用域退出后保留的实例租约仍保护原目标", async () =>
        {
            var path = Path.Combine(root, "retained-game-fixture");
            var preparation = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, path);
            var process = new Fake(1); var service = new GameProcessSupervisor(_ => process, (_, _) => { });
            var started = service.Start(new(), "fixture", () => new CompositeLease(DataOperationGate.EnterOperation(), preparation.Retain()), default);
            preparation.Dispose();
            try
            {
                await Reject<InvalidOperationException>(() => Task.FromResult(InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, path)));
                await Reject<InvalidOperationException>(() => Task.FromResult(DataOperationGate.EnterMigration()));
            }
            finally { process.Exit(0); await started.Completion; }
            using var migration = DataOperationGate.EnterMigration(); using var deletion = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, path);
        });
        Test("游戏进程快速退出也发布正确PID与退出码且释放恰好一次", async () =>
        {
            for (var index = 0; index < 50; index++)
            {
                var process = new Fake(index + 1); process.Exit(17); var lease = new Lease();
                var service = new GameProcessSupervisor(_ => process, (_, _) => { });
                var started = service.Start(new(), "fixture", () => lease, default);
                await started.Completion.WaitAsync(TimeSpan.FromSeconds(3));
                Assert(started.ProcessId == index + 1 && service.State.ProcessId == index + 1 && service.State.ExitCode == 17 && !service.State.Running && lease.Disposals == 1 && process.Disposals == 1);
            }
        });
        Test("旧游戏进程迟到退出不覆盖新游戏状态与退出码", async () =>
        {
            var old = new Fake(1); var current = new Fake(2); var queue = new Queue<Fake>([old, current]);
            var service = new GameProcessSupervisor(_ => queue.Dequeue(), (_, _) => { }); var aLease = new Lease(); var bLease = new Lease();
            var a = service.Start(new(), "fixture", () => aLease, default); var b = service.Start(new(), "fixture", () => bLease, default);
            current.Exit(5); await b.Completion.WaitAsync(TimeSpan.FromSeconds(3)); Assert(service.State.ExitCode == 5 && service.State.ProcessId == 2);
            old.Exit(9); await a.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            Assert(service.State.ExitCode == 5 && service.State.ProcessId == 2 && aLease.Disposals == 1 && bLease.Disposals == 1);
        });
        Test("旧游戏退出时新游戏仍运行不清空Active或发布旧退出码", async () =>
        {
            var old = new Fake(1); var current = new Fake(2); var queue = new Queue<Fake>([old, current]);
            var service = new GameProcessSupervisor(_ => queue.Dequeue(), (_, _) => { });
            var a = service.Start(new(), "fixture", () => new Lease(), default); var b = service.Start(new(), "fixture", () => new Lease(), default);
            old.Exit(9); await a.Completion.WaitAsync(TimeSpan.FromSeconds(3)); Assert(service.State.Running && service.State.ProcessId == 2 && service.State.ExitCode is null);
            current.Exit(0); await b.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        });
        Test("新游戏启动失败不清空现有运行状态", async () =>
        {
            var current = new Fake(1); var bad = new Fake(2) { StartAction = () => throw new IOException("fixture") }; var queue = new Queue<Fake>([current, bad]);
            var service = new GameProcessSupervisor(_ => queue.Dequeue(), (_, _) => { }); var a = service.Start(new(), "fixture", () => new Lease(), default);
            await Reject<IOException>(() => Task.FromResult(service.Start(new(), "fixture", () => new Lease(), default)));
            Assert(service.State.Running && service.State.ProcessId == 1); current.Exit(0); await a.Completion;
        });
        foreach (var mode in new[] { "reader", "writer", "pid", "wait", "exitcode", "dispose", "lease" }) Test("游戏启动后附属故障不误报启动失败或提前释放 " + mode, async () =>
        {
            var process = new Fake(7) { Failure = mode }; var lease = new Lease { Throw = mode == "lease" };
            var service = new GameProcessSupervisor(_ => process, (_, _) => { if (mode == "writer") throw new IOException("fixture write"); });
            var started = service.Start(new(), "fixture", () => lease, default);
            await Task.Yield(); Assert(lease.Disposals == 0 && service.State.Running); process.Exit(4);
            await started.Completion.WaitAsync(TimeSpan.FromSeconds(3)); Assert(lease.Disposals == 1 && process.Disposals == 1 && !service.State.Running);
            Assert(service.State.ExitCode == (mode == "exitcode" ? null : 4));
        });
        Test("游戏强制终止只发信号且进程退出前继续持有租约", async () =>
        {
            var process = new Fake(7); var lease = new Lease(); var service = new GameProcessSupervisor(_ => process, (_, _) => { });
            Assert(!service.KillActive()); var started = service.Start(new(), "fixture", () => lease, default);
            Assert(service.KillActive() && process.Kills == 1 && lease.Disposals == 0 && service.State.Running);
            process.Exit(-1); await started.Completion; Assert(!service.KillActive() && lease.Disposals == 1);
        });
        Test("游戏启动完成通知异常与取消不会误报失败", async () =>
        {
            var process = new Fake(7); var lease = new Lease(); using var cancellation = new CancellationTokenSource();
            var service = new GameProcessSupervisor(_ => process, (_, _) => { });
            var started = service.Start(new(), "fixture", () => lease, cancellation.Token,
                pid => { Assert(pid == 7); cancellation.Cancel(); throw new IOException("fixture observer"); });
            Assert(started.ProcessId == 7 && lease.Disposals == 0 && service.State.Running);
            process.Exit(0); await started.Completion; Assert(lease.Disposals == 1);
        });
        Test("游戏标准输出错误输出统一串行脱敏且超长无换行内容有界", async () =>
        {
            const string secret = "fixture-game-secret-01929"; LogRedactor.Register(secret); var lines = new List<string>(); var active = 0;
            var process = new Fake(1) { Stdout = new StringReader("stdout " + secret + "\n" + new string('x', 20000) + secret + "\nlast"), Stderr = new StringReader("stderr token=" + secret + "\n") };
            var service = new GameProcessSupervisor(_ => process, (_, line) => { Assert(Interlocked.Increment(ref active) == 1); lines.Add(line); Interlocked.Decrement(ref active); });
            var started = service.Start(new(), "fixture", () => new Lease(), default); process.Exit(0); await started.Completion;
            Assert(lines.Count == 4 && lines.All(line => !line.Contains(secret) && line.Length < 17000) && lines.Contains("[过长日志行已省略]") && lines.Contains("last"));
        });
        Test("游戏日志排空前不发布结束或释放租约", async () =>
        {
            var reader = new ControlledReader(); var process = new Fake(1) { Stdout = reader }; var lease = new Lease();
            var service = new GameProcessSupervisor(_ => process, (_, _) => { }); var started = service.Start(new(), "fixture", () => lease, default);
            await reader.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); process.Exit(0);
            Assert(!started.Completion.IsCompleted && lease.Disposals == 0 && service.State.Running);
            reader.Release.TrySetResult(); await started.Completion.WaitAsync(TimeSpan.FromSeconds(3)); Assert(lease.Disposals == 1 && !service.State.Running);
        });
        Test("游戏退出监听故障且状态探测临时失败时继续保留租约", async () =>
        {
            var process = new Fake(1) { Failure = "wait", ProbeFailures = 2 }; var lease = new Lease();
            var service = new GameProcessSupervisor(_ => process, (_, _) => { });
            var started = service.Start(new(), "fixture", () => lease, default);
            await Until(() => Volatile.Read(ref process.ProbeFailures) <= 0);
            Assert(service.State.Running && lease.Disposals == 0); process.Exit(6);
            await started.Completion.WaitAsync(TimeSpan.FromSeconds(3)); Assert(service.State.ExitCode == 6 && lease.Disposals == 1);
        });
        Test("游戏跨读取块的凭据完整脱敏且高密度双流不丢行", async () =>
        {
            const string secret = "fixture-chunk-secret-71811"; LogRedactor.Register(secret); var lines = new List<string>();
            var process = new Fake(1)
            {
                Stdout = new StringReader(new string('a', 4090) + secret + "\n" + string.Join('\n', Enumerable.Range(0, 1000).Select(i => "out-" + i)) + "\n"),
                Stderr = new StringReader(string.Join('\n', Enumerable.Range(0, 1000).Select(i => "err-" + i)) + "\n"),
            };
            var service = new GameProcessSupervisor(_ => process, (_, line) => lines.Add(line));
            var started = service.Start(new(), "fixture", () => new Lease(), default); process.Exit(0); await started.Completion;
            Assert(lines.Count == 2001 && lines.All(line => !line.Contains(secret)) && lines.Count(line => line.StartsWith("out-")) == 1000 && lines.Count(line => line.StartsWith("err-")) == 1000);
        });
        Test("游戏退出后继承的管道长时间未关闭有界取消读取", async () =>
        {
            var reader = new ControlledReader(); var process = new Fake(1) { Stdout = reader }; var lease = new Lease();
            var service = new GameProcessSupervisor(_ => process, (_, _) => { }, TimeSpan.FromMilliseconds(30));
            var started = service.Start(new(), "fixture", () => lease, default); await reader.Entered.Task; process.Exit(0);
            await started.Completion.WaitAsync(TimeSpan.FromSeconds(3)); Assert(lease.Disposals == 1 && process.Disposals == 1);
        });
        if (memoryOnly) return;
        string Folder() { var path = Path.Combine(root, "game-process-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
        Test("真实游戏监管子进程退出码双流尾部日志与资源释放", async () =>
        {
            var area = Folder(); var log = Path.Combine(area, "game.log"); var lease = new Lease(); var service = new GameProcessSupervisor();
            var started = service.Start(Fixture("--fixture-game-exit", area), log, () => lease, default);
            await started.Completion.WaitAsync(TimeSpan.FromSeconds(15)); var text = File.ReadAllText(log);
            Assert(started.ProcessId > 0 && service.State.ExitCode == 23 && !service.State.Running && service.ActiveProcess is null && lease.Disposals == 1);
            Assert(text.Contains("stdout tail") && text.Contains("stderr tail") && !text.Contains("fixture-process-secret-2911"));
            using var exclusive = new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        });
        Test("真实游戏进程运行期间阻止迁移和实例删除直到退出", async () =>
        {
            var area = Folder(); var marker = Path.Combine(area, "ready");
            var service = new GameProcessSupervisor(); var operation = DataOperationGate.EnterOperation();
            var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, area);
            var lease = new CompositeLease(operation, instance);
            var started = service.Start(Fixture("--fixture-game-running", marker), Path.Combine(area, "game.log"), () => lease, default);
            try
            {
                await Until(() => File.Exists(marker));
                await Reject<InvalidOperationException>(() => Task.FromResult(DataOperationGate.EnterMigration()));
                await Reject<InvalidOperationException>(() => Task.FromResult(InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, area)));
                Assert(service.KillActive()); await started.Completion.WaitAsync(TimeSpan.FromSeconds(15));
                using var migration = DataOperationGate.EnterMigration(); using var deletion = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, area);
                Assert(!service.State.Running);
            }
            finally { service.KillActive(); await started.Completion.WaitAsync(TimeSpan.FromSeconds(15)); }
        });
        Test("真实游戏进程创建失败释放两种运行租约", async () =>
        {
            var area = Folder(); var service = new GameProcessSupervisor();
            await Reject<Exception>(() => Task.FromResult(service.Start(new ProcessStartInfo(Path.Combine(area, "does-not-exist.exe")), Path.Combine(area, "game.log"),
                () => new CompositeLease(DataOperationGate.EnterOperation(), InstanceOperationGate.Enter(InstanceOperationGate.Kind.Running, area)), default)));
            using var migration = DataOperationGate.EnterMigration(); using var deletion = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, area);
            Assert(!service.State.Running);
        });
        Test("真实游戏进程并发双流输出完整排空且写入失败不影响退出", async () =>
        {
            foreach (var brokenLog in new[] { false, true })
            {
                var area = Folder(); var log = brokenLog ? area : Path.Combine(area, "game.log"); var lease = new Lease();
                var service = new GameProcessSupervisor(); var started = service.Start(Fixture("--fixture-game-output", area), log, () => lease, default);
                await started.Completion.WaitAsync(TimeSpan.FromSeconds(20)); Assert(service.State.ExitCode == 0 && lease.Disposals == 1);
                if (!brokenLog)
                {
                    var lines = File.ReadAllLines(log);
                    Assert(lines.Count(line => line.StartsWith("stdout-")) == 300 && lines.Count(line => line.StartsWith("stderr-")) == 300);
                }
            }
        });
    }
    internal static async Task<int> RunFixtureAsync(string mode, string path)
    {
        if (mode == "--fixture-game-output")
        {
            await Task.WhenAll(Task.Run(() => { for (var i = 0; i < 300; i++) Console.WriteLine("stdout-" + i); }),
                Task.Run(() => { for (var i = 0; i < 300; i++) Console.Error.WriteLine("stderr-" + i); })); return 0;
        }
        if (mode == "--fixture-game-exit")
        {
            Console.WriteLine("stdout token=fixture-process-secret-2911"); Console.Error.WriteLine("stderr token=fixture-process-secret-2911");
            Console.Write("stdout tail"); Console.Error.Write("stderr tail"); return 23;
        }
        File.WriteAllText(path, "ready"); await Task.Delay(Timeout.Infinite); return 0;
    }
    private static ProcessStartInfo Fixture(string mode, string path)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path)! };
        info.ArgumentList.Add(typeof(GameProcessTests).Assembly.Location); info.ArgumentList.Add(mode); info.ArgumentList.Add(path); return info;
    }
    private sealed class Fake(int id) : IGameProcess
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _code;
        internal string? Failure; internal int Disposals, Kills, ProbeFailures;
        internal Func<bool> StartAction = () => true;
        internal TextReader Stdout = new StringReader("fixture stdout\n"), Stderr = new StringReader("fixture stderr\n");
        public Process? Native => null;
        public int Id => Failure == "pid" ? throw new IOException("fixture pid") : id;
        public bool Start() => StartAction();
        public TextReader Output => Failure == "reader" ? throw new IOException("fixture reader") : Stdout;
        public TextReader Error => Stderr;
        public Task WaitForExitAsync() => Failure == "wait" ? throw new IOException("fixture wait") : _exit.Task;
        public int ExitCode => Failure == "exitcode" ? throw new IOException("fixture exitcode") : _code;
        public bool HasExited => Interlocked.Decrement(ref ProbeFailures) >= 0 ? throw new IOException("fixture exit probe") : _exit.Task.IsCompleted;
        public void Kill() => Kills++;
        public void Dispose() { Disposals++; if (Failure == "dispose") throw new IOException("fixture dispose"); }
        internal void Exit(int code) { _code = code; _exit.TrySetResult(); }
    }
    private sealed class Lease : IDisposable
    {
        internal int Disposals; internal bool Throw;
        public void Dispose() { Interlocked.Increment(ref Disposals); if (Throw) throw new IOException("fixture lease"); }
    }
    private sealed class CompositeLease(IDisposable operation, IDisposable instance) : IDisposable
    { public void Dispose() { try { instance.Dispose(); } finally { operation.Dispose(); } } }
    private sealed class ControlledReader : TextReader
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        { Entered.TrySetResult(); await Release.Task.WaitAsync(cancellationToken); return 0; }
    }
    private static async Task Until(Func<bool> condition)
    { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)); while (!condition()) await Task.Delay(20, timeout.Token); }
    private static void Assert(bool value) { if (!value) throw new InvalidOperationException("游戏进程断言失败"); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new Exception("未拒绝 " + typeof(T).Name); }
}
