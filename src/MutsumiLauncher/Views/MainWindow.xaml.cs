using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MutsumiLauncher.Services;
using MutsumiLauncher.Views.Pages;

namespace MutsumiLauncher.Views;

public partial class MainWindow : Window
{
    private readonly Controls.PageRegistry _pages = new();
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.4) };
    private static readonly string[] MainPages = ["launch", "download", "settings"];
    private readonly DispatcherTimer _navCollapseTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(Controls.PrimaryNavigationMotion.SelectionMilliseconds + 40),
    };
    private readonly Controls.UiRefreshQueue _downloadRefresh;
    private bool _suppressNav;
    private bool _navExpanded;
    private bool _settingsOpen;
    private VersionSettingsView? _settingsView;
    private string _currentPage = "launch";

    public MainWindow()
    {
        InitializeComponent();

        _downloadRefresh = new Controls.UiRefreshQueue(Dispatcher, UpdateDownloadFloater);
        DownloadCenter.Changed += _downloadRefresh.Request;
        ResourceInstallation.InstanceInstalled += OnResourceInstanceInstalled;
        VersionInstallation.InstanceInstalled += OnResourceInstanceInstalled;
        Closed += (_, _) =>
        {
            DownloadCenter.Changed -= _downloadRefresh.Request;
            ResourceInstallation.InstanceInstalled -= OnResourceInstanceInstalled;
            VersionInstallation.InstanceInstalled -= OnResourceInstanceInstalled;
            _downloadRefresh.Dispose();
            _toastTimer.Stop();
            _navCollapseTimer.Stop();
        };

        // 适配小屏 / 高缩放：窗口不超过工作区的 92%
        var work = SystemParameters.WorkArea;
        Width = Math.Min(1120, work.Width * 0.92);
        Height = Math.Min(820, work.Height * 0.92);

        _pages.Register("launch", () => new LaunchPage());
        _pages.Register("download", () => new DownloadPage());
        _pages.Register("settings", () => new SettingsPage());

        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            Controls.UiMotion.Fade(Toast, 0);
        };
        _navCollapseTimer.Tick += (_, _) => SetNavExpanded(false);

        Loaded += (_, _) =>
        {
            Controls.WindowRegionClip.Apply(this, 26);
            // 从别的窗口点开启动器时，窗口经常被挡在后面：先激活，再短暂置顶，
            _ = OfferLayoutMigrationAsync();

            // 等界面画完（ApplicationIdle）再取消置顶，否则系统有时不理会这次前置
            Activate();
            Topmost = true;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                Topmost = false;
                Activate();
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            // 调试用：MTL_START_PAGE=download 可直接进下载页
            var start = Environment.GetEnvironmentVariable("MTL_START_PAGE");
            ShowPage(start is "download" or "settings" ? start : "launch", animate: false);

            if (Environment.GetEnvironmentVariable("MTL_OPEN_SETTINGS") == "1")
            {
                OpenVersionSettings();
            }

            _ = ShowFirstRunAnnouncementAsync();
        };
        SizeChanged += (_, _) => Controls.WindowRegionClip.Apply(this, 26);
    }

    private void OnResourceInstanceInstalled(string instance)
        => Dispatcher.BeginInvoke(new Action(RefreshInstances));

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);

        // 导航层像弹层一样：启动页上点外部自动收起（子页上保持常驻，同设计稿）
        if (_navExpanded && _currentPage == "launch" && !TitleBar.IsMouseOver) SetNavExpanded(false);
    }

    private void ShowPage(string key, bool animate = true)
    {
        if (!_pages.TryCreate(key, out var page) || page is null) return;

        var previous = _currentPage;
        _currentPage = key;

        _suppressNav = true;
        NavLaunch.IsChecked = key == "launch";
        NavDownload.IsChecked = key == "download";
        NavSettings.IsChecked = key == "settings";
        _suppressNav = false;

        // 返回启动页时先让选中高亮到位，再收起顶栏。
        if (key == "launch" && _navExpanded && animate && Controls.UiMotion.LightweightEnabled)
            _navCollapseTimer.Start();
        else
            SetNavExpanded(key != "launch", animate);

        Backdrop.SetResourceReference(System.Windows.Controls.Image.SourceProperty,
            key == "launch" ? "BackdropImage" : "BlurredBackdropImage");

        PageHost.Content = page;

        if (page is LaunchPage launch) launch.RefreshAll();

        // 离开下载页后，不再默认安装到跳转过来的实例
        if (key != "download" && _pages.TryGetValue("download", out var downloadPage)
            && downloadPage is DownloadPage community)
        {
            community.ClearJumpTarget();
        }

        // 切换方向跟随顶栏页签顺序：新页面从那一侧轻滑进来（共享轴过渡）。
        if (key == "launch")
        {
            Controls.UiMotion.Enter(PageHost, animate, slideDistance: 6);
        }
        else
        {
            var previousIndex = Array.IndexOf(MainPages, previous);
            var nextIndex = Array.IndexOf(MainPages, key);
            var fromX = previousIndex >= 0 && nextIndex >= 0 && previousIndex != nextIndex
                ? (nextIndex > previousIndex ? 18 : -18)
                : 0;
            Controls.UiMotion.EnterHorizontal(PageHost, animate, fromX);
        }

        UpdateDownloadFloater();
    }

    private void UpdateDownloadFloater()
    {
        var active = DownloadCenter.ActiveCount;
        var show = active > 0 && DownloadPanelHost.Visibility != Visibility.Visible;
        DownloadFloater.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (!show) return;

        var percent = DownloadCenter.Tasks.Where(task => !task.IsDone)
            .Select(task => task.Percent)
            .DefaultIfEmpty(0)
            .Average();

        FloaterText.Text = $"下载中 {active} 项 · {percent:0}%";
    }

    /// <summary>跳到下载页的社区资源 Mod 页面（会先关掉版本设置浮层）。</summary>
    public void OpenCommunityMod(string? instance, string? gameVersion, string? loader)
    {
        if (_settingsOpen) CloseVersionSettings();

        ShowPage("download");

        if (_pages.TryGetValue("download", out var page) && page is DownloadPage download)
            download.OpenCommunityMod(instance, gameVersion, loader);
    }

    /// <summary>从右侧滑出启动面板，展示进度、进程与强制关闭。</summary>
    public void ShowLaunchPanel(LaunchPanelView panel)
    {
        panel.Closed += HideLaunchPanel;

        LaunchPanelHost.Width = Math.Max(480, ActualWidth * 0.52);
        LaunchPanelHost.Content = panel;
        LaunchPanelHost.Visibility = Visibility.Visible;

        Controls.UiMotion.Show(LaunchPanelHost, LaunchPanelSlide);
    }

    private void HideLaunchPanel()
    {
        if (LaunchPanelHost.Content is null) return;

        Controls.UiMotion.Hide(LaunchPanelHost, LaunchPanelSlide, () =>
        {
            LaunchPanelHost.Visibility = Visibility.Collapsed;
            LaunchPanelHost.Content = null;
        });
    }

    public void OpenLogViewer(string instance)
    {
        var viewer = new LogViewerView();
        viewer.Closed += () =>
        {
            LogHost.Visibility = Visibility.Collapsed;
            LogHost.Content = null;
        };

        viewer.Load(instance);
        LogHost.Content = viewer;
        LogHost.Visibility = Visibility.Visible;
    }

    private void DownloadFloater_Click(object sender, MouseButtonEventArgs e)
    {
        if (DownloadPanelHost.Content is not null) return;

        var panel = new DownloadPanelView();
        panel.Closed += () =>
        {
            DownloadPanelHost.Visibility = Visibility.Collapsed;
            DownloadPanelHost.Content = null;
        };

        DownloadPanelHost.Content = panel;
        DownloadPanelHost.Visibility = Visibility.Visible;
    }

    private void SetNavExpanded(bool expanded, bool animate = true)
    {
        _navCollapseTimer.Stop();
        if (animate && _navExpanded == expanded) return;
        _navExpanded = expanded;
        var translate = (TranslateTransform)NavTabLayer.RenderTransform;
        Controls.UiMotion.Fade(NavBarSurface, expanded ? 1 : 0, animate);
        Controls.UiMotion.To((ScaleTransform)NavBarSurface.RenderTransform, ScaleTransform.ScaleXProperty,
            expanded ? 1 : .96, animate);
        Controls.UiMotion.Fade(NavTabLayer, expanded ? 1 : 0, animate);
        Controls.UiMotion.To(translate, TranslateTransform.YProperty, expanded ? 0 : -6, animate);
        NavTabLayer.IsHitTestVisible = expanded;
        Controls.UiMotion.Fade(CloseChrome, expanded ? 0 : 1, animate);
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressNav || _pages.Count == 0) return;
        if (sender is not RadioButton { Tag: string key }) return;

        if (_settingsOpen) CloseVersionSettings();
        ShowPage(key);
    }

    /// <summary>打开下载页（版本设置的空状态引导用）。</summary>
    public void ShowDownloadPagePublic()
    {
        if (_settingsOpen) CloseVersionSettings();
        ShowPage("download");
    }

    /// <summary>在主窗口内从底部滑出版本设置。</summary>
    public event Action? VersionSelectionChanged;

    /// <summary>实例被安装 / 重命名 / 删除后刷新启动页与版本列表。</summary>
    public void RefreshInstances()
    {
        if (_pages.TryGetValue("launch", out var page) && page is LaunchPage launch) launch.RefreshVersions();
        VersionSelectionChanged?.Invoke();
    }

    public event Action<Account?>? AccountChanged;

    public void OpenAccountPicker()
    {
        AccountService.EnsureDefault();

        var picker = new AccountPickerView();
        picker.Configure(AccountService.All, AccountService.Current);
        picker.AccountChosen += account => AccountChanged?.Invoke(account);
        picker.Closed += () =>
        {
            AccountHost.Visibility = Visibility.Collapsed;
            AccountHost.Content = null;
        };

        AccountHost.Content = picker;
        AccountHost.Visibility = Visibility.Visible;
    }

    public void OpenVersionPicker()
    {
        var versions = GameLauncher.InstalledVersions();

        var picker = new VersionPickerView();
        picker.Configure(versions, AppConfig.Current.SelectedVersion);
        picker.VersionChosen += _ => VersionSelectionChanged?.Invoke();
        picker.Closed += () =>
        {
            VersionPickerHost.Visibility = Visibility.Collapsed;
            VersionPickerHost.Content = null;
        };

        VersionPickerHost.Content = picker;
        VersionPickerHost.Visibility = Visibility.Visible;
    }

    public void OpenVersionSettings()
    {
        if (_settingsOpen) return;
        _navCollapseTimer.Stop();
        _settingsOpen = true;

        if (_settingsView is null)
        {
            _settingsView = new VersionSettingsView();
            _settingsView.CloseRequested += (_, _) => CloseVersionSettings();
            _settingsView.InstanceChanged += _ => RefreshInstances();
        }

        var version = AppConfig.Current.SelectedVersion;
        if (string.IsNullOrWhiteSpace(version) || !Directory.Exists(Path.Combine(GamePaths.VersionsDir, version)))
            version = GameLauncher.InstalledVersions().FirstOrDefault() ?? string.Empty;

        _settingsView.Load(version);

        SettingsHost.Content = _settingsView;
        SettingsHost.Visibility = Visibility.Visible;

        var translate = (TranslateTransform)SettingsHost.RenderTransform;
        Controls.UiMotion.Show(SettingsHost, translate, vertical: true);

        // 主界面标题栏按钮随浮层升起溶解
        Controls.UiMotion.Fade(MenuButton, 0);
        Controls.UiMotion.Fade(CloseButton, 0);
        Controls.UiMotion.Fade(NavTabLayer, 0);
    }

    private void CloseVersionSettings()
    {
        if (!_settingsOpen) return;
        _settingsOpen = false;

        var translate = (TranslateTransform)SettingsHost.RenderTransform;
        Controls.UiMotion.Hide(SettingsHost, translate, () =>
        {
            SettingsHost.Visibility = Visibility.Collapsed;
            SettingsHost.Content = null;

            // 清掉动画后再复原标题栏与导航层状态
            Controls.UiMotion.Fade(MenuButton, 1, animate: false);
            Controls.UiMotion.Fade(CloseButton, 1, animate: false);

            _suppressNav = true;
            NavLaunch.IsChecked = _currentPage == "launch";
            NavDownload.IsChecked = _currentPage == "download";
            NavSettings.IsChecked = _currentPage == "settings";
            _suppressNav = false;

            SetNavExpanded(_currentPage != "launch", animate: false);
        }, vertical: true);
        Controls.UiMotion.Fade(MenuButton, 1);
        Controls.UiMotion.Fade(CloseButton, 1);
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e) => SetNavExpanded(!_navExpanded);

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    /// <summary>
    /// 旧目录布局（game\versions）升级提示：确认后把 versions/libraries/assets
    /// 收进 game\.minecraft\，失败会回滚，不影响下次启动。
    /// </summary>
    private async Task OfferLayoutMigrationAsync()
    {
        if (!GamePaths.NeedsLayoutMigration) return;

        await Task.Delay(600);

        try
        {
            var (files, bytes) = LayoutMigrator.Measure();

            var go = MessageDialog.Show(this, "整理游戏目录",
                $"检测到旧版目录结构：\n{GamePaths.Root}\versions …\n\n" +
                $"整理后这些内容会复制到 .minecraft 子目录里（共 {files} 个文件，" +
                $"{PathMigrator.FormatSize(bytes)}），和主流启动器的目录一致。\n\n" +
                "需要额外磁盘空间。原始目录会保留，不会自动删除；冲突不覆盖。整理过程中请勿修改文件或关闭启动器。",
                "开始整理", "以后再说");

            if (!go) return;

            ShowToast("正在整理游戏目录…");

            var result = await Task.Run(() => LayoutMigrator.Migrate());

            if (!result.Ok)
            {
                MessageDialog.Show(this, "整理失败", result.Error ?? "未知错误", "知道了", null);
                return;
            }

            ShowToast("目录整理完成，原始目录已保留，请确认使用正常后自行清理");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "layout migration");
        }
    }

    /// <summary>首次启动弹一次公告页（代理内核提示 + 免责申明），之后不再出现。</summary>
    private async Task ShowFirstRunAnnouncementAsync()
    {
        if (AppConfig.Current.AnnouncementShown) return;

        // 等主窗口完全画出来再弹，避免公告页卡在启动动画前面
        await Task.Delay(360);

        try
        {
            var dialog = new FirstRunDialog { Owner = this };
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "first run announcement");
        }
    }

    public void ShowToast(string message)
    {
        ToastText.Text = message;
        Controls.UiMotion.Fade(Toast, 1);
        _toastTimer.Stop();
        _toastTimer.Start();
    }
}