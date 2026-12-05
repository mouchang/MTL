using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MutsumiLauncher.Services;
using MutsumiLauncher.ViewModels;
using MutsumiLauncher.Views;

namespace MutsumiLauncher.Views.VersionSettings;

public partial class ModManagePage : UserControl, IInstancePage
{
    private string _version = string.Empty;
    private string _filter = "all";
    private string _query = string.Empty;
    private List<ModFileItem> _items = [];

    // MODS 目录实时监听：外部增删文件、我们自己改扩展名都会触发刷新
    private FileSystemWatcher? _modsWatcher;
    private System.Windows.Threading.DispatcherTimer? _refreshDebounce;

    /// <summary>更新进行中：此时不再让监听器插进来刷新，避免打断选中状态。</summary>
    private bool _updating;
    private readonly Controls.LatestOperation _mutationView = new();

    /// <summary>下次重建列表后回到第 1 行（更新完成时置位）。</summary>
    private bool _scrollTopPending;
    private CancellationTokenSource? _presentation;
    private readonly Controls.LatestOperation _updateCheck = new();

    public ModManagePage()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            PlaceFilterIndicator(animate: false);
            if (!string.IsNullOrWhiteSpace(_version)) { StartWatching(ModsDir); Refresh(); }
        };
        Unloaded += (_, _) =>
        {
            _mutationView.Cancel();
            HideUpdateProgress();
            _updateCheck.Cancel();
            _presentation?.Cancel();
            _presentation?.Dispose();
            _presentation = null;
            _modsWatcher?.Dispose();
            _modsWatcher = null;
            _refreshDebounce?.Stop();
            BusyTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && CheckingOverlay.Visibility == Visibility.Visible) StartBusy();
            else BusyTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        };
    }

    public void SetInstance(string version)
    {
        _mutationView.Cancel();
        HideUpdateProgress();
        _version = version;

        var info = InstanceService.GetInfo(version);
        var supported = !info.Loader.Equals("原版", StringComparison.OrdinalIgnoreCase);

        NoLoaderHint.Visibility = supported ? Visibility.Collapsed : Visibility.Visible;
        InstallNewModButton.IsEnabled = supported;
        InstallNewModButton.ToolTip = supported ? null : "原版没有加载器，无法安装 Mod";

        if (IsLoaded) StartWatching(ModsDir);
        Refresh();
    }

    private string ModsDir => InstanceService.ModsDirFor(_version);

    /// <summary>
    /// 监听 mods 目录，文件增删 / 改名（启用禁用）后自动刷新列表。
    /// 用 400ms 防抖：一次下载完成会连着抛出好几个事件。
    /// </summary>
    private void StartWatching(string dir)
    {
        _modsWatcher?.Dispose();
        _modsWatcher = null;

        try
        {
            Directory.CreateDirectory(dir);

            _refreshDebounce ??= CreateDebounceTimer();

            var watcher = new FileSystemWatcher(dir)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true,
            };

            watcher.Created += (_, _) => ScheduleRefresh();
            watcher.Deleted += (_, _) => ScheduleRefresh();
            watcher.Renamed += (_, _) => ScheduleRefresh();
            watcher.Changed += (_, _) => ScheduleRefresh();

            _modsWatcher = watcher;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "watch mods " + dir);
        }
    }

    private System.Windows.Threading.DispatcherTimer CreateDebounceTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(400),
        };

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (IsLoaded && !_updating) Refresh();
        };

        return timer;
    }

    private void ScheduleRefresh()
    {
        if (_updating || _refreshDebounce is null) return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded || _updating) return;
            _refreshDebounce.Stop();
            _refreshDebounce.Start();
        }));
    }

    public void Refresh()
    {
        if (string.IsNullOrWhiteSpace(_version)) return;
        _updateCheck.Cancel();
        StopBusy();

        var dir = ModsDir;
        Directory.CreateDirectory(dir);

        foreach (var item in _items) item.SelectionChanged -= OnSelectionChanged;
        _items = [];

        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                bool enabled;

                if (name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                    enabled = true;
                else if (name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
                    enabled = false;
                else
                    continue;

                var display = enabled
                    ? Path.GetFileNameWithoutExtension(name)
                    : Path.GetFileNameWithoutExtension(name[..^".disabled".Length]);

                // 大小留空，渲染后由后台补：目录里几百个 jar 时同步读会明显卡顿
                _items.Add(new ModFileItem
                {
                    FileName = name,
                    DisplayName = display,   // 先用文件名占位，后台解析 jar 元数据后替换
                    FullPath = file,
                    Enabled = enabled,
                    Initial = Initials(display),
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "scan mods");
        }

        _items = _items
            .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        ApplyCachedUpdates();

        foreach (var item in _items) item.SelectionChanged += OnSelectionChanged;

        SyncUpdateFilter();

        var enabledCount = _items.Count(item => item.Enabled);
        RefreshSelectionBar();

        // 筛选项按数据自动显隐：全部启用时不显示「启用」，没有禁用项时不显示「禁用」
        var anyCount = _items.Count;
        var enabledItems = enabledCount;
        var disabledItems = anyCount - enabledItems;

        AllFilterText.Text = $"全部 ({anyCount})";
        EnabledFilterText.Text = $"启用 ({enabledItems})";
        DisabledFilterText.Text = $"禁用 ({disabledItems})";

        EnabledFilter.Visibility = _filter == "enabled" || (enabledItems > 0 && enabledItems < anyCount)
            ? Visibility.Visible
            : Visibility.Collapsed;

        DisabledFilter.Visibility = _filter == "disabled" || disabledItems > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        ApplyFilter();

        // 计数文字变了宽度就变，高亮块要跟着重新量一次
        PlaceFilterIndicator(animate: false);

        // 界面已经出来了，大小和元数据在后台补
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckUpdatesAsync();

    /// <summary>打开 Mod 板块时自动跑一次（每个版本设置会话只跑一次，由外层控制）。</summary>
    public void AutoCheckUpdates()
    {
        if (string.IsNullOrWhiteSpace(_version)) return;

        AppLog.Info($"mod auto check: version={_version}");
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsLoaded) _ = CheckUpdatesAsync();
        }), System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private async Task CheckUpdatesAsync()
    {
        if (_updating) return;
        if (string.IsNullOrWhiteSpace(_version)) return;
        var info = InstanceService.GetInfo(_version);
        if (info.Loader.Equals("原版", StringComparison.OrdinalIgnoreCase))
        {
            Toast("原版实例没有加载器，无法检查 Mod 更新。");
            return;
        }
        var operation = _updateCheck.Begin();
        var snapshot = _items.ToDictionary(item => item.FullPath, StringComparer.OrdinalIgnoreCase);
        Toast("正在检查 Mod 更新…");
        StartBusy();
        try
        {
            var result = await new ModUpdateDiscovery().FindAsync(snapshot.Values
                .Select(item => new LocalMod(item.FullPath, item.FileName)).ToArray(),
                info.GameVersion, info.Loader, operation.Token);
            if (!operation.IsCurrent) return;
            foreach (var update in result.Updates)
            {
                if (!snapshot.TryGetValue(update.Path, out var item)) continue;
                if (item.Update is not null && item.Update.DatePublished > update.Version.DatePublished) continue;
                item.SetUpdate(update.Version);
                item.ExtraDownloadUrls.Clear();
                item.ExtraDownloadUrls.AddRange(update.AlternateUrls);
            }
            SaveUpdateCache();
            _scrollTopPending = true;
            SyncUpdateFilter();
            var unknown = Math.Max(0, snapshot.Count - result.Matched);
            var message = result.Updates.Count == 0 ? "未发现可更新的 Mod" : $"发现 {result.Updates.Count} 个可更新的 Mod";
            if (unknown > 0) message += $"（其余 {unknown} 个未找到新版）";
            if (result.FailedSources.Count > 0) message += "；部分来源检查失败：" + string.Join("、", result.FailedSources);
            Toast(message);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error(ex, "check updates");
            if (operation.IsCurrent) Toast("检查更新失败：" + ex.Message);
        }
        finally
        {
            if (operation.IsCurrent) StopBusy();
        }
    }

    /// <summary>按当前列表重算「可更新」计数与显隐；没有可更新项时自动回到「全部」。</summary>
    private void SyncUpdateFilter()
    {
        var count = _items.Count(item => item.Update is not null);

        UpdatesFilterText.Text = "可更新 (" + count + ")";

        // 计数归零就藏起来；当前正好停在「可更新」时先切回「全部」
        if (count == 0 && _filter == "updates")
        {
            AllFilter.IsChecked = true;
        }

        UpdatesFilter.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;

        ApplyFilter();
        PlaceFilterIndicator(animate: false);
    }

    private void SaveUpdateCache()
    {
        if (string.IsNullOrWhiteSpace(_version)) return;

        try
        {
            var entries = new Dictionary<string, ModUpdateCache.Entry>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in _items)
            {
                if (item.Update is not { } update) continue;

                var entry = ModUpdateCache.Entry.Capture(update, item.ExtraDownloadUrls);
                if (entry is not null) entries[ModUpdateCache.KeyOf(item.FileName)] = entry;
            }

            ModUpdateCache.Save(_version, entries);
            AppLog.Info($"mod updates cache: 保存 {entries.Count} 条");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "save update cache");
        }
    }

    private async void UpdateMod_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModFileItem item } || item.Update is null)
            return;
        await UpdateManyAsync([item], $"更新 {item.DisplayName}");
    }

    /// <summary>批量更新：挨个走同一条更新流程，失败的跳过继续。</summary>
    private async void UpdateAll_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var targets = _items.Where(item => item.Update is not null).ToList();

        if (targets.Count == 0)
        {
            Toast("没有可更新的 Mod。");
            return;
        }

        await UpdateManyAsync(targets, "更新 " + targets.Count + " 个 Mod");
    }

    /// <summary>批量更新：在下载面板里显示总体进度（第几个 / 百分比）。</summary>
    private async Task UpdateManyAsync(List<ModFileItem> targets, string title)
    {
        if (_updating || targets.Count == 0) return;
        ModUpdateJob[] requests;
        try
        {
            requests = targets.Select(item => ModUpdateWorkflow.Capture(_version, item.FullPath, item.DisplayName,
                item.Enabled, item.Update ?? throw new InvalidOperationException("Mod 更新信息已失效。"), item.ExtraDownloadUrls)).ToArray();
        }
        catch (Exception ex) { Toast("更新参数无效：" + ex.Message); return; }
        var view = _mutationView.Begin();
        var task = DownloadCenter.Begin(title);
        _updating = true;
        _updateCheck.Cancel();
        StopBusy();
        ShowUpdateProgress(title);
        var acceptingProgress = true;
        try
        {
            var progress = new Progress<ModUpdateProgress>(value =>
            {
                if (acceptingProgress && view.IsCurrent) SetUpdateProgress(value.Percent, value.Message);
            });
            var result = await new ModUpdateWorkflow().RunAsync(task, requests, progress);
            if (view.IsCurrent) Toast((result.Cancelled ? "已取消，" : string.Empty) + result.Message);
        }
        finally
        {
            acceptingProgress = false;
            if (view.IsCurrent) HideUpdateProgress();
            _updating = false;
            // 任务的文件目标保持不变，完成后只刷新当前可见页面，不把旧实例模型写回。
            _scrollTopPending = true;
            if (IsLoaded) Refresh();
        }
    }

    /// <summary>把上次检查更新的结果套回列表，刷新/重开实例后徽标不会消失。</summary>
    private void ApplyCachedUpdates()
    {
        if (string.IsNullOrWhiteSpace(_version)) return;

        var cached = ModUpdateCache.Load(_version);
        if (cached.Count == 0) return;

        var applied = 0;

        foreach (var item in _items)
        {
            if (!cached.TryGetValue(ModUpdateCache.KeyOf(item.FileName), out var entry)) continue;
            if (string.IsNullOrWhiteSpace(entry.DownloadUrl)) continue;
            item.SetUpdate(entry.Restore());
            if (!string.IsNullOrWhiteSpace(entry.Sha1) && entry.AlternateUrls is not null)
                item.ExtraDownloadUrls.AddRange(entry.AlternateUrls);

            applied++;
        }

        if (applied > 0) AppLog.Info($"mod updates cache: 还原 {applied} 条");
    }

    // ---------- 更新进度 ----------

    private void ShowUpdateProgress(string text)
    {
        UpdateProgressText.Text = text;
        UpdateProgressValue.Value = 0;
        UpdateProgressBar.Visibility = Visibility.Visible;
    }

    private void SetUpdateProgress(double percent, string text)
    {
        UpdateProgressValue.Value = Math.Clamp(percent, 0, 100);
        UpdateProgressText.Text = text;
    }

    private void HideUpdateProgress() => UpdateProgressBar.Visibility = Visibility.Collapsed;

    // ---------- 多选与批量操作 ----------

    private List<ModFileItem> SelectedItems => _items.Where(item => item.IsSelected).ToList();

    /// <summary>选中状态变化后刷新底部栏。</summary>
    private void OnSelectionChanged(object? sender, EventArgs e) => RefreshSelectionBar();

    private void RefreshSelectionBar()
    {
        var selected = SelectedItems;

        SelectionBar.Visibility = selected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionText.Text = $"已选择 {selected.Count} 个文件";

        SelectEnableButton.IsEnabled = selected.Any(item => !item.Enabled);
        SelectDisableButton.IsEnabled = selected.Any(item => item.Enabled);
        SelectUpdateButton.IsEnabled = selected.Any(item => item.CanUpdate);
        SelectDeleteButton.IsEnabled = selected.Count > 0;
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items) item.IsSelected = false;

        RefreshSelectionBar();
    }

    private async void BatchEnable_Click(object sender, RoutedEventArgs e)
        => await SetEnabledAsync(SelectedItems.Where(item => !item.Enabled).ToList(), true);

    private async void BatchDisable_Click(object sender, RoutedEventArgs e)
        => await SetEnabledAsync(SelectedItems.Where(item => item.Enabled).ToList(), false);

    /// <summary>批量启用/禁用：改扩展名，和单条操作走同一套规则。</summary>
    private async Task SetEnabledAsync(List<ModFileItem> items, bool enabled)
    {
        if (items.Count == 0) return;
        var directory = ModsDir;
        var names = items.Select(item => item.FileName).ToArray();
        await ExecuteFileOperationAsync(() => ModFileOperations.SetEnabledAsync(directory, names, enabled), enabled ? "启用" : "禁用");
    }

    private async void BatchUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var targets = SelectedItems.Where(item => item.CanUpdate).ToList();
        if (targets.Count == 0) return;

        await UpdateManyAsync(targets, "更新 " + targets.Count + " 个 Mod");
    }

    private async void BatchDelete_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedItems;
        if (targets.Count == 0) return;

        var owner = Window.GetWindow(this);
        var directory = ModsDir;
        var names = targets.Select(item => item.FileName).ToArray();
        var answer = MessageBox.Show(owner!, $"确定删除选中的 {targets.Count} 个 Mod 文件吗？此操作不可撤销。",
            "删除 Mod", MessageBoxButton.OKCancel, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.OK) return;
        await ExecuteFileOperationAsync(() => ModFileOperations.DeleteAsync(directory, names), "删除");
    }

    /// <summary>在资源管理器里定位这个文件。</summary>
    private void RevealMod_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModFileItem item }) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{item.FullPath}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "reveal mod");
            Toast("打开资源管理器失败。");
        }
    }

    /// <summary>信息：打不开详情页时按名字去 MC百科搜索（参考 PCL-CE）。</summary>
    private void InfoMod_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModFileItem item }) return;

        // 全名在百科上常常搜不到（比如 C2ME 的英文全名就是无结果的），
        // 优先用索引里的简称，其次中文名。
        // 索引里能精确命中就直接进详情页（和资源模块一致，参考 PCL-CE），
        // 命中不了才退回搜索——宁可多点一次，也别链到错误的条目上。
        var url = McmodIndex.FindExact(null, item.DisplayName) is { } match
            ? McmodService.ClassUrl(match.Id)
            : "https://www.mcmod.cn/s?key=" + Uri.EscapeDataString(item.DisplayName);

        var error = UrlLauncher.Open(url);
        if (error is not null) Toast(error);
    }

    private void ApplyFilter()
    {
        if (ModList is null) return;

        IEnumerable<ModFileItem> items = _items;

        items = _filter switch
        {
            "enabled" => items.Where(item => item.Enabled),
            "disabled" => items.Where(item => !item.Enabled),
            _ => items,
        };

        if (_filter == "updates")
            items = items.Where(item => item.Update is not null);

        if (_query.Length > 0)
            items = items.Where(item =>
                item.DisplayName.Contains(_query, StringComparison.OrdinalIgnoreCase));

        var list = items.ToList();

        AppLog.Info($"mod filter: {_filter} 总={_items.Count} 可更新={_items.Count(item => item.Update is not null)} 显示={list.Count}");

        ModList.ItemsSource = list;
        _presentation?.Cancel();
        _presentation?.Dispose();
        _presentation = new CancellationTokenSource();
        if (IsLoaded) _ = ModPresentationLoader.LoadAsync(list, Dispatcher, _presentation.Token);

        // 更新完成后回到第 1 行：在这里做，列表数据是刚换上的，一定滚得动
        if (_scrollTopPending)
        {
            _scrollTopPending = false;
            ScrollToTop();
        }
        EmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _items.Count == 0
            ? "这个实例还没有安装 Mod。"
            : "没有符合条件的 Mod。";
    }

    private void SearchBox_TextChanged(object? sender, EventArgs e)
    {
        _query = SearchBox.Text.Trim();
        ApplyFilter();
    }

    /// <summary>遮罩里的滑块动画：直接对 TranslateTransform 做动画，不经 Storyboard 的名字解析。</summary>
    private void StartBusy()
    {
        CheckingOverlay.Visibility = Visibility.Visible;

        // 遮罩淡入，别一下子糊上来
        Controls.UiMotion.Fade(CheckingOverlay, 1);
        if (!IsVisible || !Controls.UiMotion.Enabled) return;

        var animation = new DoubleAnimation(-64, 220, TimeSpan.FromSeconds(1.1))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };

        BusyTranslate.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void StopBusy()
    {
        BusyTranslate.BeginAnimation(TranslateTransform.XProperty, null);

        Controls.UiMotion.Fade(CheckingOverlay, 0, completed: () => CheckingOverlay.Visibility = Visibility.Collapsed);
    }

    private void Filter_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string filter }) return;
        _filter = filter;
        ApplyFilter();

        PlaceFilterIndicator(animate: true);
    }

    /// <summary>筛选项的高亮：跟到当前选中的那一项；选中项被数据隐藏时收起来。</summary>
    private void PlaceFilterIndicator(bool animate)
    {
        if (FilterIndicator is null || FilterHost is null) return;

        RadioButton? target = null;

        foreach (var chip in new[] { AllFilter, EnabledFilter, DisabledFilter, UpdatesFilter })
        {
            if (chip is { IsChecked: true } && chip.IsVisible)
            {
                target = chip;
                break;
            }
        }

        if (target is null)
        {
            FilterIndicator.Opacity = 0;
            return;
        }

        FilterIndicator.Opacity = 1;
        Controls.SlidingHighlight.Move(FilterIndicator, target, FilterHost, animate);
    }

    private void InstallNewMod_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_version)) return;

        var info = InstanceService.GetInfo(_version);
        var gameVersion = info.GameVersion;

        var loader = info.Loader switch
        {
            "Fabric" => "fabric",
            "Forge" => "forge",
            "NeoForge" => "neoforge",
            _ => null,
        };

        (Window.GetWindow(this) as MainWindow)?.OpenCommunityMod(_version, gameVersion, loader);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_version)) return;

        InstanceService.OpenFolder(ModsDir);
    }

    private async void InstallFromFile_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_version)) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要安装的 Mod",
            Filter = "Mod 文件 (*.jar)|*.jar|所有文件 (*.*)|*.*",
            Multiselect = true,
        };

        var directory = ModsDir;
        var owner = Window.GetWindow(this);
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true) return;
        var sources = dialog.FileNames;
        await ExecuteFileOperationAsync(() => ModFileOperations.ImportAsync(directory, sources), "安装");
    }

    private async void ToggleMod_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModFileItem item }) return;
        await SetEnabledAsync([item], !item.Enabled);
    }

    private async void DeleteMod_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModFileItem item }) return;

        var owner = Window.GetWindow(this);
        var directory = Path.GetDirectoryName(item.FullPath)!;
        if (!MessageDialog.Show(owner, "删除 Mod", $"确定删除「{item.DisplayName}」吗？", "删除")) return;
        await ExecuteFileOperationAsync(() => ModFileOperations.DeleteAsync(directory, [item.FileName]), "删除");
    }

    private async Task ExecuteFileOperationAsync(Func<Task<ModFileOperationResult>> execute, string action)
    {
        if (_updating) { Toast("正在修改 Mod，请等待完成后再操作。"); return; }
        var view = _mutationView.Begin();
        _updating = true;
        _updateCheck.Cancel();
        StopBusy();
        try
        {
            var result = await execute();
            if (view.IsCurrent)
                Toast($"已{action} {result.Succeeded} 个 Mod" + (result.Failures.Count == 0 ? string.Empty
                    : $"，{result.Failures.Count} 个失败：{result.Failures[0].Message}"));
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "mod file operation");
            if (view.IsCurrent) Toast(action + "失败：" + ex.Message);
        }
        finally
        {
            _updating = false;
            if (IsLoaded) Refresh();
        }
    }

    private static string Initials(string name)
    {
        var cleaned = name.Trim();
        if (cleaned.Length == 0) return "M";

        var first = char.ToUpperInvariant(cleaned[0]);
        return first.ToString();
    }

    private void Toast(string message)
        => (Window.GetWindow(this) as MainWindow)?.ShowToast(message);
}
