using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.IO;
using System.IO.Compression;
using MutsumiLauncher.Controls;
using MutsumiLauncher.Services;
using MutsumiLauncher.ViewModels;
using MutsumiLauncher.Views;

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
            if (failure is not null) throw new InvalidOperationException($"{name}: {failure}", failure);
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
        Sta("浮层资源、模态交互、加载遮罩、顶栏动画与软件渲染列表", () =>
        {
            // WPF 每个 AppDomain 只能构造一个 Application；实际窗口的静态资源依赖它。
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try
            {
                AddThemeResources(application.Resources);
                VerifyDialogs(application);
                VerifyRoundedWindowRegion();
                VerifyLoadingOverlay();
                VerifyPrimaryNavigationMotion(application);
                VerifyVirtualList(application);
            }
            finally { application.Shutdown(); }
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
        Sta("侧栏快速切换后高亮与目标布局对齐且不受按钮缩放影响", () =>
        {
            var indicator = new Border { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            var first = new RadioButton { Width = 120, Height = 52 };
            var second = new RadioButton
            {
                Width = 100, Height = 38, RenderTransformOrigin = new Point(.5, .5),
                RenderTransform = new ScaleTransform(.9, .9),
            };
            var rows = new StackPanel { Children = { first, second } };
            var host = new Grid { Children = { indicator, rows } };
            var window = new Window
            {
                Content = host, Width = 180, Height = 120, Left = -10000, Top = -10000,
                WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
            };
            try
            {
                window.Show();
                host.UpdateLayout();
                SlidingHighlight.Move(indicator, first, host, animate: false, allowRetry: false);
                SlidingHighlight.Move(indicator, second, host, animate: true);
                Pump(60);
                SlidingHighlight.Move(indicator, first, host, animate: true);
                SlidingHighlight.Move(indicator, second, host, animate: true);
                Pump(UiMotion.SelectionMilliseconds + 150);
                if (Math.Abs(indicator.ActualWidth - second.ActualWidth) > .01
                    || Math.Abs(indicator.ActualHeight - second.ActualHeight) > .01)
                    throw new InvalidOperationException($"高亮尺寸 {indicator.ActualWidth}x{indicator.ActualHeight}，目标尺寸 {second.ActualWidth}x{second.ActualHeight}");
                var indicatorOrigin = indicator.TransformToAncestor(host).Transform(new Point());
                var targetOrigin = second.TransformToAncestor(host).Transform(new Point());
                Assert((indicatorOrigin - targetOrigin).Length < .01);
                Assert(Math.Abs(indicator.RenderTransform.Value.M11 - 1) < .001
                    && Math.Abs(indicator.RenderTransform.Value.M22 - 1) < .001);
                Assert(!indicator.HasAnimatedProperties);
            }
            finally { window.Close(); }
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

    private static void VerifyDialogs(Application application)
    {
        var shadowCard = new Border { Style = (Style)application.FindResource("FloatingDialogCard") };
        var flatCard = new Border { Style = (Style)application.FindResource("FloatingDialogSurface") };
        Assert(shadowCard.CornerRadius.TopLeft == 18 && shadowCard.Effect is System.Windows.Media.Effects.DropShadowEffect);
        Assert(flatCard.CornerRadius.TopLeft == 18 && flatCard.Effect is null);

        var importDialog = new ImportVersionsDialog(Path.GetTempPath(), [new("fixture", 128, 1)]);
        var loginDialog = new MicrosoftLoginDialog("fixture-client-id");
        var worldDirectory = Path.Combine(Path.GetTempPath(), "mtl-empty-save-fixture-" + Guid.NewGuid().ToString("N"));
        var backupsDirectory = Path.Combine(worldDirectory, "backups");
        Directory.CreateDirectory(worldDirectory);
        var savesDialog = new SavesBackupDialog(new SaveWorld("fixture", worldDirectory, null, null, null, 0, null), backupsDirectory);
        var firstRunDialog = new FirstRunDialog();
        try
        {
            VerifyWindowStyle(importDialog, aligned: true);
            VerifyWindowStyle(loginDialog, aligned: false);
            VerifyWindowStyle(savesDialog, aligned: true);
            VerifyWindowStyle(firstRunDialog, aligned: false);
            Assert(((TextBlock)firstRunDialog.FindName("VersionText")).Text.Contains("首次启动公告"));
            firstRunDialog.Show();
            firstRunDialog.Close();
            Assert(firstRunDialog.IsVisible); // 公告倒计时未结束时忽略关闭请求。
            for (var index = 0; index < 5; index++)
                firstRunDialog.GetType().GetMethod("Tick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(firstRunDialog, null);
            firstRunDialog.Close();
            Assert(!firstRunDialog.IsVisible);

            Assert(((TextBlock)savesDialog.FindName("EmptyText")).Visibility == Visibility.Visible);
            Assert(savesDialog.Changed == false);

            var rows = (ItemsControl)importDialog.FindName("VersionList");
            var row = (ImportVersionsDialog.Row)rows.Items[0];
            Assert(row.Selected && ((CheckBox)importDialog.FindName("DeleteSourceCheck")).IsChecked == false);
            Click(importDialog, "SelectNoneButton");
            Assert(!row.Selected);
            Click(importDialog, "StartButton");
            Assert(((TextBlock)importDialog.FindName("StatusText")).Text == "先勾选要导入的版本。");
            Click(importDialog, "SelectAllButton");
            Assert(row.Selected);
            ((CheckBox)importDialog.FindName("CopySharedCheck")).IsChecked = false;
            ((CheckBox)importDialog.FindName("DeleteSourceCheck")).IsChecked = true;
            Click(importDialog, "StartButton");
            Assert(((TextBlock)importDialog.FindName("StatusText")).Text.Contains("请先勾选补齐"));
        }
        finally
        {
            firstRunDialog.Close();
            savesDialog.Close();
            importDialog.Close();
            loginDialog.Close();
            if (Directory.Exists(worldDirectory)) Directory.Delete(worldDirectory, recursive: true);
        }

        foreach (var key in new[] { Key.Enter, Key.Escape })
        {
            var dialog = new MessageDialog();
            VerifyWindowStyle(dialog, aligned: true);
            Assert(ShowAndInteract(dialog, () => RaiseDialogKey(dialog, key)) == (key == Key.Enter));
        }

        var buttonDialog = new MessageDialog();
        Assert(ShowAndInteract(buttonDialog, () => Click(buttonDialog, "CancelButton")) == false);
        var confirmDialog = new MessageDialog();
        Assert(ShowAndInteract(confirmDialog, () => Click(confirmDialog, "OkButton")) == true);
    }

    private static void VerifyWindowStyle(Window window, bool aligned)
    {
        Assert(window.WindowStyle == WindowStyle.None && window.AllowsTransparency
            && window.Background == Brushes.Transparent && !window.ShowInTaskbar
            && window.ResizeMode == ResizeMode.NoResize && window.WindowStartupLocation == WindowStartupLocation.CenterOwner);
        Assert(window.UseLayoutRounding == aligned && window.SnapsToDevicePixels == aligned);
        if (aligned)
            Assert(TextOptions.GetTextFormattingMode(window) == TextFormattingMode.Ideal
                && TextOptions.GetTextRenderingMode(window) == TextRenderingMode.Grayscale);
    }

    private static bool? ShowAndInteract(MessageDialog dialog, Action interact)
    {
        // 如果路由事件失效，关闭对话框并让当前用例失败；不要留下挂起的模态循环。
        var completed = false;
        Exception? failure = null;
        dialog.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                interact();
                completed = !dialog.IsVisible;
            }
            catch (Exception ex) { failure = ex; }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }, DispatcherPriority.Input);
        var result = dialog.ShowDialog();
        if (failure is not null) throw new InvalidOperationException("模态窗口交互失败", failure);
        Assert(completed);
        return result;
    }

    private static void Click(Window window, string name)
        => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void VerifyLoadingOverlay()
    {
        var overlay = new LoadingOverlay { Label = "正在读取" };
        var spinner = (RotateTransform)overlay.FindName("Spin");
        var window = new Window { Content = overlay, Width = 160, Height = 120, ShowInTaskbar = false };
        try
        {
            window.Show();
            Pump(80);
            Assert(overlay.Visibility == Visibility.Collapsed && !spinner.HasAnimatedProperties);
            overlay.Label = "正在安装";
            overlay.IsActive = true;
            Pump(80);
            Assert(overlay.IsVisible && ((TextBlock)overlay.FindName("LabelText")).Text == "正在安装");
            Assert(spinner.HasAnimatedProperties == UiMotion.Enabled);
            overlay.IsActive = false;
            Assert(overlay.Visibility == Visibility.Collapsed && !spinner.HasAnimatedProperties);
            overlay.IsActive = true;
            window.Content = null;
            Pump(80);
            Assert(!overlay.IsLoaded && !spinner.HasAnimatedProperties);
        }
        finally { window.Close(); }
    }

    private static void VerifyRoundedWindowRegion()
    {
        var window = new Window
        {
            Content = new Border { Background = Brushes.White },
            Width = 240,
            Height = 160,
            Left = -10000,
            Top = -10000,
            WindowStyle = WindowStyle.None,
            ShowActivated = false,
            ShowInTaskbar = false,
            AllowsTransparency = false,
            Background = Brushes.White,
        };
        try
        {
            window.Show();
            WindowRegionClip.Apply(window, 26);
            Assert(WindowRegionClip.HasRegion(window));

            window.Width = 320;
            Pump(80);
            WindowRegionClip.Apply(window, 26);
            Assert(WindowRegionClip.HasRegion(window));
        }
        finally { window.Close(); }
    }

    private static void VerifyPrimaryNavigationMotion(Application application)
    {
        var style = (Style)application.FindResource("NavTab");
        var launch = new RadioButton { Style = style, Content = "启动", Width = 90, GroupName = "TestNav", IsChecked = true };
        var download = new RadioButton { Style = style, Content = "下载", Width = 90, GroupName = "TestNav" };
        var settings = new RadioButton { Style = style, Content = "设置", Width = 100, GroupName = "TestNav" };
        var indicator = new Border { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Opacity = 0 };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Children = { launch, download, settings } };
        var host = new Grid { Children = { indicator, tabs } };
        PrimaryNavigationMotion.SetIndicator(tabs, indicator);

        var window = new Window
        {
            Content = host, Width = 420, Height = 80, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
        };
        var previousRenderMode = RenderOptions.ProcessRenderMode;
        try
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            window.Show();
            Pump(80);
            var start = VisualTreeHelper.GetOffset(launch).X;
            var end = VisualTreeHelper.GetOffset(settings).X;
            var transforms = (TransformGroup)indicator.RenderTransform;
            var position = (TranslateTransform)transforms.Children[1];
            Assert(indicator.Opacity == 1 && position.X == start);

            settings.IsChecked = true;
            if (SystemParameters.ClientAreaAnimation)
            {
                Pump(60);
                Assert(position.HasAnimatedProperties && position.X > start && position.X < end);
            }
            else
            {
                Assert(!position.HasAnimatedProperties && position.X == end);
            }

            launch.IsChecked = true;
            download.IsChecked = true;
            Pump(Math.Max(UiMotion.SelectionMilliseconds, PrimaryNavigationMotion.SelectionMilliseconds) + 150);
            Assert(download.IsChecked == true && !position.HasAnimatedProperties
                && position.X == VisualTreeHelper.GetOffset(download).X
                && indicator.ActualWidth == download.ActualWidth);
        }
        finally
        {
            window.Close();
            RenderOptions.ProcessRenderMode = previousRenderMode;
        }
    }

    private static void VerifyVirtualList(Application application)
    {
        const int itemCount = 3000;
        var list = new ItemsControl
        {
            Style = (Style)application.FindResource("VirtualList"),
            ItemsSource = Enumerable.Range(0, itemCount).Select(index => "row-" + index).ToArray(),
        };
        var window = new Window { Content = list, Width = 260, Height = 180, ShowInTaskbar = false };
        var previousRenderMode = RenderOptions.ProcessRenderMode;
        try
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            Assert(!UiMotion.Enabled);
            window.Show();
            Pump(160);
            Assert(list.Items.Count == itemCount && VirtualizingPanel.GetVirtualizationMode(list) == VirtualizationMode.Recycling);
            Assert(list.ItemContainerGenerator.ContainerFromIndex(0) is not null);
            Assert(list.ItemContainerGenerator.ContainerFromIndex(itemCount - 1) is null);
            var initialCount = CountVisualChildren<ContentPresenter>(list);

            var scroll = (ScrollViewer)list.Template.FindName("PART_Scroll", list);
            scroll.ScrollToBottom();
            Pump(160);
            Assert(list.ItemContainerGenerator.ContainerFromIndex(itemCount - 1) is not null);
            Assert(list.ItemContainerGenerator.ContainerFromIndex(0) is null);
            var scrolledCount = CountVisualChildren<ContentPresenter>(list);
            Assert(initialCount is > 0 and < 100 && scrolledCount is > 0 and < 100);
            Console.WriteLine($"虚拟列表（软件渲染，{itemCount} 项）：首屏 {initialCount}、末屏 {scrolledCount} 个可视项。");
        }
        finally
        {
            window.Close();
            RenderOptions.ProcessRenderMode = previousRenderMode;
        }
    }

    private static int CountVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = 0;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T) count++;
            count += CountVisualChildren<T>(child);
        }

        return count;
    }

    private static void AddThemeResources(ResourceDictionary resources)
    {
        foreach (var resource in new[] { "Typography.xaml", "Palette.xaml", "Styles.xaml" })
            resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/MutsumiLauncher;component/Themes/" + resource, UriKind.Relative),
            });
    }

    private static void RaiseDialogKey(MessageDialog dialog, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog), 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        dialog.RaiseEvent(args);
    }

    private static void Assert(bool condition)
    {
        if (!condition) throw new InvalidOperationException("UI 基础设施断言失败");
    }
}
