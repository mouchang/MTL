using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.IO;
using System.IO.Compression;
using MutsumiLauncher.Controls;
using MutsumiLauncher.Services;
using MutsumiLauncher.ViewModels;

internal static class UiInfrastructureTests
{
    internal static void Run(string root, Action<string, Action> check, bool memoryOnly)
    {
        void Sta(string name, Action test) => check(name, () =>
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try { test(); }
                catch (Exception ex) { failure = ex; }
                finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(10))) throw new TimeoutException(name);
            if (failure is not null) throw new InvalidOperationException(name, failure);
        });

        Sta("页面注册不提前构造且重复访问复用实例", () =>
        {
            var pages = new PageRegistry();
            var created = 0;
            pages.Register("one", () => { created++; return new UserControl(); });
            pages.Register("two", () => { created++; return new UserControl(); });
            Assert(created == 0 && pages.Count == 2 && !pages.Created.Any());
            Assert(pages.TryCreate("one", out var first) && first is not null);
            Assert(pages.TryCreate("one", out var second) && ReferenceEquals(first, second));
            Assert(!pages.TryCreate("unknown", out _) && created == 1 && pages.Created.Count() == 1);
        });
        Sta("页面构造失败后允许重试", () =>
        {
            var pages = new PageRegistry();
            var calls = 0;
            pages.Register("page", () => ++calls == 1 ? throw new InvalidOperationException("fixture") : new UserControl());
            try { pages.TryCreate("page", out _); throw new Exception("未抛出"); }
            catch (InvalidOperationException) { }
            Assert(pages.TryCreate("page", out _) && calls == 2);
        });
        Sta("连续替换动画提交最终值且释放时钟", () =>
        {
            var scale = new ScaleTransform();
            var stale = 0;
            UiMotion.To(scale, ScaleTransform.ScaleXProperty, 2, milliseconds: 40, completed: () => stale++);
            // 无动画/低性能路径也必须覆盖先前排队的动画。
            var previousCompleted = stale;
            UiMotion.To(scale, ScaleTransform.ScaleXProperty, .8, animate: false);
            Pump(180);
            Assert(Math.Abs(scale.ScaleX - .8) < .001 && !scale.HasAnimatedProperties && stale == previousCompleted);
        });
        Sta("淡入结束可见且释放时钟", () =>
        {
            var border = new Border { Opacity = 0 };
            UiMotion.Fade(border, 1, milliseconds: 30);
            Pump(180);
            Assert(border.Opacity == 1 && !border.HasAnimatedProperties);
        });
        Sta("真实 HWND 中动画完成后释放且最终值正确", () =>
        {
            var border = new Border { Opacity = 0 };
            var window = new Window { Content = border, Width = 40, Height = 40, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
            try
            {
                window.Show();
                Pump(50);
                UiMotion.Fade(border, 1, milliseconds: 30);
                Pump(300);
                Assert(border.Opacity == 1 && !border.HasAnimatedProperties);
                var slide = new TranslateTransform();
                border.RenderTransform = slide;
                var closed = 0;
                UiMotion.Hide(border, slide, () => closed++);
                var alreadyClosed = closed;
                UiMotion.Show(border, slide);
                Pump(350);
                Assert(closed == alreadyClosed && border.Opacity == 1 && slide.X == 0);
                Assert(!border.HasAnimatedProperties && !slide.HasAnimatedProperties);
            }
            finally { window.Close(); }
        });
        check("元数据缺失保留显示名兜底", () =>
            Assert(ModMetadata.DisplayNameFor((ModMetadata.Info?)null, "fixture") == "fixture"));
        check("只读异步槽替换与释放取消旧任务且拒绝迟到结果", () =>
        {
            using var operations = new LatestOperation();
            var first = operations.Begin();
            Assert(first.IsCurrent);
            var second = operations.Begin();
            Assert(first.Token.IsCancellationRequested && !first.IsCurrent && second.IsCurrent);
            operations.Cancel();
            Assert(second.Token.IsCancellationRequested && !second.IsCurrent);
            operations.Cancel();
        });
        Sta("关闭后立即打开不执行旧关闭回调", () =>
        {
            var host = new Border { Opacity = 1 };
            var slide = new TranslateTransform();
            var closed = 0;
            UiMotion.Hide(host, slide, () => closed++);
            var previousClosed = closed;
            UiMotion.Show(host, slide);
            Pump(350);
            Assert(closed == previousClosed && host.Opacity == 1 && slide.X == 0);
            Assert(!host.HasAnimatedProperties && !slide.HasAnimatedProperties);
        });
        Sta("页面进入可使用冻结的模板变换", () =>
        {
            var frozen = new TranslateTransform();
            frozen.Freeze();
            var page = new Border { RenderTransform = frozen };
            UiMotion.Enter(page, animate: false);
            Assert(page.Opacity == 1 && !page.RenderTransform.IsFrozen);
        });
        Sta("后台刷新风暴合并为一次且不阻塞生产线程", () =>
        {
            var refreshes = 0;
            using var queue = new UiRefreshQueue(Dispatcher.CurrentDispatcher, () => refreshes++);
            Task.Run(() => { for (var i = 0; i < 10000; i++) queue.Request(); }).GetAwaiter().GetResult();
            Assert(refreshes == 0);
            Pump(250);
            Assert(refreshes == 1);
            queue.Request();
            Pump(250);
            Assert(refreshes == 2);
        });
        Sta("刷新队列释放后不执行排队回调", () =>
        {
            var refreshes = 0;
            var queue = new UiRefreshQueue(Dispatcher.CurrentDispatcher, () => refreshes++);
            queue.Request();
            queue.Dispose();
            queue.Request();
            Pump(200);
            Assert(refreshes == 0);
        });
        if (memoryOnly) return;

        void WriteMod(string path, string version)
        {
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            using var writer = new StreamWriter(archive.CreateEntry("fabric.mod.json").Open());
            writer.Write("{\"id\":\"fixture\",\"name\":\"UI inspection fixture\",\"version\":\"" + version + "\"}");
        }
        check("Mod 元数据缓存复用且文件替换后失效", () =>
        {
            var path = Path.Combine(root, "ui-metadata.jar");
            WriteMod(path, "1");
            var first = ModFileInspection.ReadMetadata(path);
            Assert(first.Version == "1" && first.Loader == "Fabric");
            Assert(ReferenceEquals(first, ModFileInspection.ReadMetadata(path)));
            File.Delete(path);
            WriteMod(path, "2.0.0");
            Assert(ModFileInspection.ReadMetadata(path).Version == "2.0.0");
        });
        check("Mod 哈希缓存文件变化后重算", () =>
        {
            var path = Path.Combine(root, "ui-hash.jar");
            File.WriteAllText(path, "fixture-one");
            var first = ModFileInspection.HashOf(path);
            Assert(first == ModFileInspection.HashOf(path));
            File.WriteAllText(path, "fixture-two-longer");
            var second = ModFileInspection.HashOf(path);
            Assert(first.Sha1 != second.Sha1 && second.Sha1 == FileIntegrity.Sha1Of(path).ToLowerInvariant());
        });
        check("消失的 Mod 元数据返回空值不影响页面", () =>
            Assert(ModFileInspection.ReadMetadata(Path.Combine(root, "missing-ui.jar")).Version == string.Empty));
        Sta("Mod 展示管线预取消不发布旧数据", () =>
        {
            var item = new ModFileItem { FullPath = Path.Combine(root, "cancelled-ui.jar"), FileName = "cancelled-ui.jar", DisplayName = "unchanged" };
            ModPresentationLoader.LoadAsync([item], Dispatcher.CurrentDispatcher, new CancellationToken(true)).GetAwaiter().GetResult();
            Assert(item.DisplayName == "unchanged" && item.SizeText.Length == 0);
        });
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition)
    {
        if (!condition) throw new InvalidOperationException("UI 基础设施断言失败");
    }
}
