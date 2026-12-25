using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MutsumiLauncher.Services;

namespace MutsumiLauncher.Views.Pages;

public partial class SettingsPage : UserControl
{
    private string _repoUrl = "https://github.com/mouchang/MTL";
    private string _ownerUrl = "https://github.com/mouchang";

    private bool _loaded;
    private bool _memoryLoading;
    private bool _themeLoading;
    private bool _isolationLoading;
    private readonly Controls.LatestOperation _javaLoad = new();
    private readonly Controls.LatestOperation _cacheLoad = new();
    private readonly Controls.LatestOperation _pathView = new();
    private readonly Controls.LatestOperation _updateView = new();
    private readonly DirectoryChangeWorkflow _directoryChanges = new();
    private bool _javaReady;
    private bool _clearingCache;

    /// <summary>拖内存滑块会连续触发 ValueChanged，攒一下再落盘，别每跳一格就写一次配置。</summary>
    private readonly System.Windows.Threading.DispatcherTimer _saveDebounce = new()
    {
        Interval = TimeSpan.FromMilliseconds(500),
    };

    public SettingsPage()
    {
        InitializeComponent();

        // 首次显示时把高亮直接放到当前分类（XAML 加载阶段布局还没算好）
        Loaded += (_, _) =>
        {
            if (MemoryAutoRadio is { IsChecked: true } memoryAuto)
                Controls.SlidingHighlight.Move(MemoryIndicator, memoryAuto, MemorySegmentHost, animate: false);
            else if (MemoryManualRadio.IsChecked == true)
                Controls.SlidingHighlight.Move(MemoryIndicator, MemoryManualRadio, MemorySegmentHost, animate: false);

            foreach (var themeRadio in new[] { ThemeLightRadio, ThemeDarkRadio, ThemeCustomRadio })
            {
                if (themeRadio.IsChecked == true)
                {
                    Controls.SlidingHighlight.Move(ThemeIndicator, themeRadio, ThemeSegmentHost, animate: false);
                    break;
                }
            }

            foreach (var child in NavPanel.Children)
            {
                if (child is RadioButton { IsChecked: true } radio)
                {
                    Controls.SlidingHighlight.Move(NavIndicator, radio, NavPanel, animate: false);
                    break;
                }
            }
        };

        _saveDebounce.Tick += (_, _) =>
        {
            _saveDebounce.Stop();
            AppConfig.Current.Save();
        };

        VersionText.Text = AppInfo.DisplayName;
        UpdateStatus.Text = $"版本 {AppInfo.Version} · WPF · .NET 10 · 开源";

        LoadCredits();

        // 开发者信息：仓库地址跟着 UpdateRepo 走，换仓库时这里自动跟着变
        var repo = string.IsNullOrWhiteSpace(AppConfig.Current.UpdateRepo)
            ? "mouchang/MTL"
            : AppConfig.Current.UpdateRepo.Trim();

        _repoUrl = repo.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? repo.TrimEnd('/')
            : $"https://github.com/{repo}";

        var owner = repo.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "mouchang";
        _ownerUrl = $"https://github.com/{owner}";

        DeveloperText.Text = owner;
        RepoText.Text = _repoUrl.Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase);
        LicenseText.Text = "MIT · 可自由使用与修改（保留版权声明）";

        // 调试用：MTL_SETTINGS_TAB=basic|launch|download|about 直接进某个分类
        var tab = Environment.GetEnvironmentVariable("MTL_SETTINGS_TAB");
        if (!string.IsNullOrWhiteSpace(tab))
        {
            foreach (var item in NavPanel.Children)
            {
                if (item is RadioButton { Tag: string tag } radio
                    && tag.Equals(tab, StringComparison.OrdinalIgnoreCase))
                {
                    radio.IsChecked = true;
                    break;
                }
            }
        }

        GameDirText.Text = GamePaths.Root;
        DataDirText.Text = AppPaths.DataRoot;
        LogPathText.Text = AppLog.LogPath;

        Loaded += async (_, _) =>
        {
            RefreshPaths();
            if (!_loaded)
            {
                _loaded = true;
                LoadTheme();
                LoadIsolation();
                LoadSourceInfo();
                LoadMemoryInfo();
            }
            var cache = _clearingCache ? Task.CompletedTask : LoadCacheInfoAsync();
            var java = _javaReady ? Task.CompletedTask : LoadJavaAsync();
            await Task.WhenAll(cache, java);
        };
        Unloaded += (_, _) =>
        {
            _javaLoad.Cancel();
            _cacheLoad.Cancel();
            _pathView.Cancel();
            _updateView.Cancel();
            if (_saveDebounce.IsEnabled)
            {
                _saveDebounce.Stop();
                AppConfig.Current.Save();
            }
        };
    }

    // ==================== 左侧分类 ====================

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string key } || BasicScroll is null) return;

        // 切换分类时，把滑出来的下载源子页收回去
        if (SourceHost.Visibility == Visibility.Visible) HideSourceImmediately();

        BasicScroll.Visibility = key == "basic" ? Visibility.Visible : Visibility.Collapsed;
        LaunchScroll.Visibility = key == "launch" ? Visibility.Visible : Visibility.Collapsed;
        DownloadScroll.Visibility = key == "download" ? Visibility.Visible : Visibility.Collapsed;
        AboutScroll.Visibility = key == "about" ? Visibility.Visible : Visibility.Collapsed;

        if (sender is RadioButton radio)
        {
            Controls.SlidingHighlight.Move(NavIndicator, radio, NavPanel, animate: true);
        }
    }

    // ==================== 内存 ====================

    private static int TotalMemoryMb => SystemMemory.TotalMb;

    private static string FormatMemory(int mb) =>
        mb >= 1024 ? $"{mb / 1024.0:0.#} GB" : $"{mb} MB";

    private static int AutoMemoryMb() => SystemMemory.AutoMb;

    private void LoadMemoryInfo()
    {
        _memoryLoading = true;

        var config = AppConfig.Current;
        // 以 MemoryAuto 为准：自动模式下 MemoryMb 存的也是那个算出来的值（>0），不能再拿它判断模式
        var manual = !config.MemoryAuto;

        MemoryManualRadio.IsChecked = manual;
        MemoryAutoRadio.IsChecked = !manual;

        MemorySlider.Maximum = Math.Max(4096, TotalMemoryMb);
        MemorySlider.Value = SnapMemory(Math.Clamp(manual ? config.MemoryMb : AutoMemoryMb(),
            512, MemorySlider.Maximum));
        MemorySlider.IsEnabled = manual;

        MemoryHint.Text = $"检测到物理内存 {FormatMemory(TotalMemoryMb)}：自动配置取一半，" +
                          $"手动最多可以拉到 {FormatMemory(TotalMemoryMb)}。版本设置里可以给单个实例单独指定。";
        var shown = (int)MemorySlider.Value;
        MemoryValueText.Text = manual ? FormatMemory(shown) : $"{FormatMemory(shown)}（自动）";

        _memoryLoading = false;
    }

    private void MemoryMode_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton memoryRadio && MemoryIndicator is not null && MemorySegmentHost is not null)
        {
            Controls.SlidingHighlight.Move(MemoryIndicator, memoryRadio, MemorySegmentHost, animate: true);
        }

        if (_memoryLoading || MemorySlider is null) return;

        var manual = MemoryManualRadio.IsChecked == true;
        MemorySlider.IsEnabled = manual;

        var value = manual ? (int)MemorySlider.Value : AutoMemoryMb();

        AppConfig.Current.MemoryMb = value;
        AppConfig.Current.MemoryAuto = !manual;
        AppConfig.Current.Save();

        MemoryValueText.Text = manual ? FormatMemory(value) : $"{FormatMemory(value)}（自动）";
    }

    /// <summary>滑块不在回写过程中，避免吸附时自己触发自己。</summary>
    private bool _memorySnapping;

    /// <summary>
    /// 内存吸附：1 GB 以下按 1 MB 走（512、513…1023），
    /// 1 GB 以上按 0.1 GB 走（1126、1229…），拖起来不会一跳半 G。
    /// </summary>
    private static double SnapMemory(double value)
    {
        if (value < 1024) return Math.Round(value);

        return Math.Round(value / 102.4) * 102.4;
    }

    private void MemorySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_memoryLoading || MemoryValueText is null || MemoryManualRadio?.IsChecked != true) return;
        if (_memorySnapping) return;

        var snapped = SnapMemory(e.NewValue);

        if (Math.Abs(e.NewValue - snapped) >= 0.5)
        {
            _memorySnapping = true;
            MemorySlider.Value = snapped;
            _memorySnapping = false;
        }

        var value = (int)snapped;

        AppConfig.Current.MemoryMb = value;
        AppConfig.Current.MemoryAuto = false;

        _saveDebounce.Stop();
        _saveDebounce.Start();

        MemoryValueText.Text = FormatMemory(value);
    }

    // ==================== 主题 ====================

    private void LoadTheme()
    {
        _themeLoading = true;

        var config = AppConfig.Current;
        var mode = config.ThemeMode switch
        {
            "dark" => AppTheme.Dark,
            "custom" => AppTheme.Custom,
            _ => AppTheme.Light,
        };

        ThemeLightRadio.IsChecked = mode == AppTheme.Light;
        ThemeDarkRadio.IsChecked = mode == AppTheme.Dark;
        ThemeCustomRadio.IsChecked = mode == AppTheme.Custom;

        var darkBase = config.ThemeBase == "dark";
        CustomBaseLightRadio.IsChecked = !darkBase;
        CustomBaseDarkRadio.IsChecked = darkBase;

        ThemeCustomPanel.Visibility = mode == AppTheme.Custom ? Visibility.Visible : Visibility.Collapsed;

        if (mode == AppTheme.Custom) CustomColorList.RefreshColors();

        _themeLoading = false;
    }

    private void ThemeMode_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton themeRadio && ThemeIndicator is not null && ThemeSegmentHost is not null)
        {
            Controls.SlidingHighlight.Move(ThemeIndicator, themeRadio, ThemeSegmentHost, animate: true);
        }

        if (_themeLoading || ThemeCustomPanel is null) return;

        var mode = ThemeDarkRadio.IsChecked == true ? AppTheme.Dark
            : ThemeCustomRadio.IsChecked == true ? AppTheme.Custom
            : AppTheme.Light;

        ThemeCustomPanel.Visibility = mode == AppTheme.Custom ? Visibility.Visible : Visibility.Collapsed;

        // 切到自定义时要带上当前的起始配色，别被 SetTheme 的默认值重置成明亮
        ThemeService.SetTheme(mode, mode == AppTheme.Custom && CustomBaseDarkRadio.IsChecked == true);
        if (mode == AppTheme.Custom) CustomColorList.RefreshColors();
    }

    private void CustomBase_Checked(object sender, RoutedEventArgs e)
    {
        if (_themeLoading || ThemeCustomRadio is null) return;

        var darkBase = CustomBaseDarkRadio.IsChecked == true;

        ThemeCustomRadio.IsChecked = true;
        ThemeCustomPanel.Visibility = Visibility.Visible;

        ThemeService.SetTheme(AppTheme.Custom, darkBase);
        CustomColorList.RefreshColors();
    }

    private void ResetCustom_Click(object sender, RoutedEventArgs e)
    {
        ThemeService.ResetCustomColors();
        CustomColorList.RefreshColors();
    }

    // ==================== 版本隔离 ====================

    private void LoadIsolation()
    {
        _isolationLoading = true;
        IsolationCombo.SelectedIndex = AppConfig.Current.VersionIsolation ? 0 : 1;
        _isolationLoading = false;
    }

    private void Isolation_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isolationLoading) return;

        AppConfig.Current.VersionIsolation = IsolationCombo.SelectedIndex == 0;
        AppConfig.Current.Save();
    }

    // ==================== 其它 ====================

    private async void RefreshJava_Click(object sender, RoutedEventArgs e) => await LoadJavaAsync();

    private void LoadSourceInfo()
    {
        var config = AppConfig.Current;
        var vanillaMode = (config.VanillaMirror ?? "auto").ToLowerInvariant();
        var listMode = (config.VanillaListMirror ?? "auto").ToLowerInvariant();
        var modMode = (config.ModMirror ?? "auto").ToLowerInvariant();

        var vanilla = vanillaMode switch
        {
            "official" => "官方源",
            "mirror" => "镜像（BMCLAPI）",
            _ => "自动（测速后选择）",
        };
        var list = listMode switch
        {
            "official" => "官方源",
            "mirror" => "镜像（BMCLAPI）",
            _ => "自动（失败换源）",
        };
        var mod = modMode switch
        {
            "official" => "官方源",
            _ => "自动（官方优先，自建镜像回退）",
        };

        SourceSummary.Text = $"原版文件：{vanilla}  ·  版本清单：{list}  ·  社区资源：{mod}";
    }

    private void OpenSource_Click(object sender, RoutedEventArgs e)
    {
        var view = new DownloadSourceView();
        view.Load(CloseSource, LoadSourceInfo);

        DownloadScroll.Visibility = Visibility.Collapsed;
        SourceHost.Content = view;
        SourceHost.Visibility = Visibility.Visible;

        Controls.UiMotion.Show(SourceHost, SourceSlide);
    }

    private void CloseSource()
    {
        Controls.UiMotion.Hide(SourceHost, SourceSlide, () =>
        {
            HideSourceImmediately();
            DownloadScroll.Visibility = Visibility.Visible;
        });
    }

    private void HideSourceImmediately()
    {
        SourceHost.Visibility = Visibility.Collapsed;
        SourceHost.Content = null;
        Controls.UiMotion.Fade(SourceHost, 0, animate: false);
        Controls.UiMotion.To(SourceSlide, TranslateTransform.XProperty, 0, animate: false);
    }

    private async Task LoadCacheInfoAsync()
    {
        var operation = _cacheLoad.Begin();
        try
        {
            var size = await Task.Run(() => CacheService.GetSize(operation.Token), operation.Token);
            if (!operation.IsCurrent) return;
            CacheSizeText.Text = $"当前缓存 {CacheService.FormatSize(size)}（版本清单 + 项目图标）";
            CachePathText.Text = string.Join("  ·  ", CacheService.Roots);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception ex) { AppLog.Error(ex, "load cache size"); if (operation.IsCurrent) CacheSizeText.Text = "读取缓存失败：" + ex.Message; }
    }

    private void OpenDeveloper_Click(object sender, RoutedEventArgs e) => OpenUrl(_ownerUrl);

    /// <summary>感谢名单里的一条：项目名 + 用到了什么 + 开源地址。</summary>
    public sealed record CreditEntry(string Name, string Note, string Url);

    private static readonly CreditEntry[] Credits =
    [
        new("PCL-CE（PCL 社区版）",
            "下载引擎的分源与重试策略、文件校验顺序、分页缺失处理、MC百科条目匹配思路都参考了它（Apache-2.0）",
            "https://github.com/PCL-Community/PCL-CE"),
        new("OpenBMCLAPI",
            "原版游戏文件的国内加速镜像（bangbang93 维护）",
            "https://github.com/bangbang93/openbmclapi"),
        new("MCIM",
            "CurseForge 的社区镜像，反代不可用时的兜底（未开源，指向官网）",
            "https://mcimirror.top"),
        new("MC百科",
            "Mod 的中文名、缩写与条目编号数据（由本项目自行抓取）",
            "https://www.mcmod.cn"),
        new("Modrinth / CurseForge",
            "社区资源搜索、项目与版本信息的接口来源",
            "https://modrinth.com"),
        new(".NET 与 WPF",
            "运行框架；界面没有引入任何第三方 UI 库",
            "https://github.com/dotnet/wpf"),
    ];

    private void LoadCredits()
    {
        CreditList.ItemsSource = Credits;
    }

    private void OpenCredit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CreditEntry entry }) OpenUrl(entry.Url);
    }

    private void OpenRepo_Click(object sender, RoutedEventArgs e) => OpenUrl(_repoUrl);

    private void OpenIssues_Click(object sender, RoutedEventArgs e) => OpenUrl(_repoUrl + "/issues");

    private void OpenUrl(string url)
    {
        var error = UrlLauncher.Open(url);
        if (error is not null)
            MessageDialog.Show(Window.GetWindow(this), "打不开链接", error, "知道了", null);
    }

    private void OpenGameDir_Click(object sender, RoutedEventArgs e) => OpenPath(GamePaths.Root);

    // ==================== 数据 / 游戏目录 ====================

    /// <summary>换游戏目录：可选把现有文件一起搬过去，改完需要重启。</summary>
    private async void ChangeGameDir_Click(object sender, RoutedEventArgs e) => await ChangeDirectoryAsync(DirectoryKind.Game);

    /// <summary>换数据目录（配置 / 缓存 / 图标 / 日志）。</summary>
    private async void ChangeDataDir_Click(object sender, RoutedEventArgs e) => await ChangeDirectoryAsync(DirectoryKind.Data);

    private bool _changingPaths;

    private async Task ChangeDirectoryAsync(DirectoryKind kind)
    {
        if (_changingPaths) { Notify("目录变更仍在进行，请等待完成。"); return; }
        _changingPaths = true;
        var view = _pathView.Begin();
        var label = kind == DirectoryKind.Data ? "数据" : "游戏";
        try
        {
            _directoryChanges.EnsureAvailable();
            var picked = PickFolder($"选择新的{label}目录", kind == DirectoryKind.Data ? AppPaths.DataRoot : GamePaths.Root);
            if (picked is null || !view.IsCurrent) return;
            var request = _directoryChanges.Prepare(kind, picked);
            // 原来在 UI 线程递归统计；现在只在后台测量，切页后不再弹出确认框。
            var counts = await _directoryChanges.MeasureAsync(request, view.Token);
            if (!view.IsCurrent) return;
            var hint = kind == DirectoryKind.Data
                ? "要不要一起迁移缓存、图标和日志？（账号和设置始终带到新目录，旧目录保留）"
                : "要不要一起搬过去？（不搬就留在原地，可以自己删）";
            var migrate = MessageDialog.Show(Window.GetWindow(this), $"更换{label}目录",
                $"新目录：{request.Target}\n\n当前有 {counts.Files} 个文件（{PathMigrator.FormatSize(counts.Bytes)}）。\n{hint}",
                "一起迁移", "只换目录");
            if (!view.IsCurrent) return;
            // 确认后的写操作不随切页取消，避免只完成复制却没有提交路径。
            await _directoryChanges.ApplyAsync(request, migrate);
            if (!view.IsCurrent) return;
            RefreshPaths();
            Notify($"{label}目录已保存，重启启动器后生效。旧目录保留，请重启确认后再清理。");
        }
        catch (OperationCanceledException) when (view.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error(ex, "change settings directory");
            if (view.IsCurrent) Notify($"更换{label}目录失败：{ex.Message}");
        }
        finally
        {
            _changingPaths = false;
            // 写任务可能跨越卸载/重新加载；仅刷新当前全局状态，不发布旧提示。
            if (IsLoaded) RefreshPaths();
        }
    }

    private string? PickFolder(string title, string start)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = title,
            Multiselect = false,
        };

        try
        {
            if (Directory.Exists(start)) dialog.InitialDirectory = start;
        }
        catch
        {
            // 初始目录无效就让它自己选
        }

        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FolderName : null;
    }

    /// <summary>提示一下：主窗口有 toast 就用 toast，否则弹个框。</summary>
    private void Notify(string message)
    {
        if (Window.GetWindow(this) is MainWindow main)
        {
            main.ShowToast(message);
            return;
        }

        MessageDialog.Show(Window.GetWindow(this), "提示", message, "知道了", null);
    }

    private void RefreshPaths()
    {
        GameDirText.Text = GamePaths.PendingRoot is { } game ? $"{GamePaths.Root} → {game}（重启生效）" : GamePaths.Root;
        DataDirText.Text = AppPaths.PendingDataRoot is { } data ? $"{AppPaths.DataRoot} → {data}（重启生效）" : AppPaths.DataRoot;
        LogPathText.Text = AppLog.LogPath;
    }


    private void OpenDataDir_Click(object sender, RoutedEventArgs e) => OpenPath(AppPaths.DataRoot);

    private void OpenLogDir_Click(object sender, RoutedEventArgs e)
        => OpenPath(Path.GetDirectoryName(AppLog.LogPath) ?? AppPaths.DataRoot);

    private void OpenPath(string path)
    {
        var error = InstanceService.OpenFolder(path);
        if (error is not null)
            MessageDialog.Show(Window.GetWindow(this), "打开失败", error, "知道了", null);
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckUpdateButton.IsEnabled) return;
        var view = _updateView.Begin();
        var owner = Window.GetWindow(this);
        DownloadTask? updateTask = null;
        CheckUpdateButton.IsEnabled = false;
        UpdateStatus.Text = "正在检查更新…";

        try
        {
            var info = await UpdateService.CheckAsync(view.Token);
            if (!view.IsCurrent) return;

            if (!info.Available)
            {
                UpdateStatus.Text = $"已经是最新版本（{UpdateService.CurrentVersion}）";
                return;
            }

            UpdateStatus.Text = $"发现新版本 {info.LatestVersion}";

            var message = $"当前版本：{UpdateService.CurrentVersion}{Environment.NewLine}"
                          + $"最新版本：{info.LatestVersion}{Environment.NewLine}{Environment.NewLine}"
                          + "是否下载并安装？";

            var confirmed = MessageDialog.Show(owner, "发现新版本", message,
                "下载并安装", "稍后");

            if (!confirmed || !view.IsCurrent) return;

            var task = DownloadCenter.Begin($"下载更新 {info.LatestVersion}");
            updateTask = task;
            var progress = new Progress<InstallProgress>(p =>
            {
                if (view.IsCurrent && task.State == DownloadTaskState.Running) UpdateStatus.Text = $"{p.Message} {p.Percent:0}%";
                DownloadCenter.Report(task, p.Message, p.Percent);
            });

            var setup = await UpdateService.DownloadAsync(info, progress, task.Token);

            DownloadCenter.Complete(task, "更新已下载，正在启动安装程序");
            if (view.IsCurrent) UpdateStatus.Text = "正在启动安装程序…";

            UpdateService.InstallAndExit(setup);
        }
        catch (OperationCanceledException)
        {
            if (updateTask is not null) DownloadCenter.Cancelled(updateTask, "已取消更新");
            if (view.IsCurrent) UpdateStatus.Text = "已取消更新";
        }
        catch (Exception ex)
        {
            if (updateTask is not null) DownloadCenter.Fail(updateTask, "更新失败，未启动安装程序");
            if (view.IsCurrent) UpdateStatus.Text = ex.Message;
            AppLog.Error(ex, "auto update");
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private async void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        if (_clearingCache || sender is not Button button || !button.IsEnabled) return;
        var view = _cacheLoad.Begin();
        _clearingCache = true;
        button.IsEnabled = false;
        try
        {
            var (files, freed) = await Task.Run(CacheService.Clear);
            if (!view.IsCurrent) return;
            CacheSizeText.Text = files == 0
                ? "缓存已经是空的。"
                : $"已清理 {files} 个文件，释放 {CacheService.FormatSize(freed)}。";
        }
        catch (Exception ex) { AppLog.Error(ex, "clear cache"); if (view.IsCurrent) Notify("清理缓存失败：" + ex.Message); }
        finally
        {
            _clearingCache = false;
            button.IsEnabled = true;
            if (!view.IsCurrent && IsLoaded) await LoadCacheInfoAsync();
        }
    }

    private async Task LoadJavaAsync()
    {
        var operation = _javaLoad.Begin();
        _javaReady = false;
        JavaStatus.Text = "正在检测本机 Java…";
        JavaList.ItemsSource = null;

        IReadOnlyList<JavaRuntime> runtimes;
        try
        {
            runtimes = await Task.Run(() => JavaDetector.DetectAsync(operation.Token), operation.Token);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            AppLog.Error(ex, "detect java");
            if (operation.IsCurrent) JavaStatus.Text = $"检测失败：{ex.Message}";
            return;
        }

        if (!operation.IsCurrent) return;
        _javaReady = true;
        JavaList.ItemsSource = runtimes;
        JavaStatus.Text = runtimes.Count == 0
            ? "没有检测到 Java。请安装 JDK（推荐 21 或 25），或稍后手动指定路径。"
            : $"检测到 {runtimes.Count} 个 Java 运行时，版本从高到低排列。版本设置里的 Java 下拉会直接使用这份列表。";
    }
}