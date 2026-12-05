using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MutsumiLauncher.Services;
using MutsumiLauncher.ViewModels;
using MutsumiLauncher.Views;

namespace MutsumiLauncher.Views.Pages;

public partial class CommunitySearchView : UserControl
{
    private readonly ModrinthClient _client = new();

    private const int PageSize = 20;

    private string _kind = "mod";
    private string _projectType = "mod";
    private int _page;
    private long _totalHits;
    private int _pageCount = 1;
    private string? _presetGameVersion;
    private string? _presetLoader;

    /// <summary>CurseForge 慢的时候会在后台补抓，用剩下的补刷次数控制自动刷新。</summary>

    private readonly Controls.LatestOperation _search = new();
    private readonly Controls.LatestOperation _prefetch = new();
    private readonly Controls.LatestOperation _refresh = new();
    private readonly Controls.LatestOperation _categories = new();
    private readonly Controls.LatestOperation _versions = new();
    private readonly Controls.LatestOperation _preset = new();
    private ResourceSearchRequest? _request;
    private bool _resumeSearch;

    /// <summary>CurseForge 补刷的重试状态（按页重置）。</summary>
    private int _cfRefreshPage = -1;
    private int _cfRefreshAttempt;

    /// <summary>点击结果行时请求上层打开详情页。</summary>
    public event Action<ModrinthItem, string?>? DetailRequested;

    public CommunitySearchView()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            _resumeSearch = true;
            _search.Cancel(); _prefetch.Cancel(); _refresh.Cancel();
            _categories.Cancel(); _versions.Cancel(); _preset.Cancel();
            _prefetchedPage = -1;
            _prefetching = false;
            Loading.IsActive = false;
        };
        Loaded += (_, _) =>
        {
            if (!_resumeSearch) return;
            _resumeSearch = false;
            _ = LoadCategoriesAsync();
            _ = LoadVersionsAsync();
            _ = RunSearchAsync(_page);
        };
    }

    /// <summary>按分类切换标题、搜索占位与筛选条件，并立即拉一次 Modrinth。</summary>
    public void Configure(string kind, string title)
    {
        _preset.Cancel();
        _kind = kind;
        _projectType = ProjectTypeOf(kind);

        TitleText.Text = title;
        SearchNameBox.Placeholder = kind switch
        {
            "pack" => "输入整合包名称",
            "datapack" => "输入数据包名称",
            "resourcepack" => "输入资源包名称",
            "shader" => "输入光影包名称",
            _ => "输入 Mod 名称",
        };

        LoaderCombo.Visibility = kind == "mod" ? Visibility.Visible : Visibility.Collapsed;
        InstallPackButton.Visibility = kind == "pack" ? Visibility.Visible : Visibility.Collapsed;

        SearchNameBox.Text = string.Empty;
        TypeCombo.SelectedIndex = 0;
        _page = 0;

        // 换分类先清空旧结果：否则新分类的标题下面会先显示上一个分类的卡片
        ClearResults();

        _ = LoadVersionsAsync();
        _ = LoadCategoriesAsync();
        _ = RunSearchAsync(0);
    }

    /// <summary>清空结果区，只留加载指示。</summary>
    private void ClearResults()
    {
        _totalHits = 0;
        _pageCount = 0;
        ResultsList.ItemsSource = null;
        ResultsList.RenderTransform = null;
    }

    /// <summary>译名表只覆盖 Mod，其它资源类型不套中文名。</summary>
    private static bool IsMod(string? projectType)
        => string.Equals(projectType, "mod", StringComparison.OrdinalIgnoreCase);

    /// <summary>「类型」下拉：按平台标签动态填充（Modrinth 的分类接口）。</summary>
    private async Task LoadCategoriesAsync()
    {
        var operation = _categories.Begin();
        var projectType = _projectType;
        try
        {
            var categories = await ResourceService.GetCategoriesAsync(projectType, operation.Token);
            if (!operation.IsCurrent) return;

            var loaded = TypeCombo.SelectedItem as ComboBoxItem;
            var current = loaded?.Tag as string ?? string.Empty;

            TypeCombo.Items.Clear();
            TypeCombo.Items.Add(new ComboBoxItem { Content = "全部", Tag = string.Empty });

            foreach (var name in categories)
            {
                if (!CategoryNames.IsVisible(name)) continue;

                TypeCombo.Items.Add(new ComboBoxItem
                {
                    Content = CategoryNames.Chinese(name),
                    Tag = name,
                });
            }

            var index = 0;

            for (var i = 0; i < TypeCombo.Items.Count; i++)
            {
                if (TypeCombo.Items[i] is ComboBoxItem item && (item.Tag as string) == current)
                {
                    index = i;
                    break;
                }
            }

            TypeCombo.SelectedIndex = index;
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error(ex, "load categories");
        }
    }

    /// <summary>预选游戏版本 / 加载器并立即搜索（从版本设置的 Mod 管理跳转过来）。</summary>
    public void Preset(string? gameVersion, string? loader)
    {
        _presetGameVersion = gameVersion;
        _presetLoader = loader;
        _ = ApplyPresetAsync();
    }

    private async Task ApplyPresetAsync()
    {
        var operation = _preset.Begin();
        await LoadVersionsAsync();
        if (!operation.IsCurrent) return;

        if (!string.IsNullOrWhiteSpace(_presetGameVersion))
        {
            var index = -1;

            for (var i = 1; i < VersionCombo.Items.Count; i++)
            {
                if (string.Equals(VersionCombo.Items[i] as string, _presetGameVersion,
                        StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                VersionCombo.Items.Add(_presetGameVersion);
                index = VersionCombo.Items.Count - 1;
            }

            VersionCombo.SelectedIndex = index;
        }

        if (!string.IsNullOrWhiteSpace(_presetLoader))
        {
            for (var i = 1; i < LoaderCombo.Items.Count; i++)
            {
                if (LoaderCombo.Items[i] is ComboBoxItem item
                    && string.Equals(item.Tag as string, _presetLoader, StringComparison.OrdinalIgnoreCase))
                {
                    LoaderCombo.SelectedIndex = i;
                    break;
                }
            }
        }

        await RunSearchAsync(0);
    }

    /// <summary>列表自带的 ScrollViewer 在模板里，取出来滚回顶部。</summary>
    private void ScrollResultsToTop()
    {
        ResultsList.ApplyTemplate();
        ResultsList.UpdateLayout();

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(ResultsList); i++)
        {
            if (VisualTreeHelper.GetChild(ResultsList, i) is ScrollViewer viewer)
            {
                viewer.ScrollToTop();
                return;
            }
        }
    }

    /// <summary>取出列表内部的 ScrollViewer 并挂上滚动监听（模板只生成一次）。</summary>
    private void EnsureScrollHooked()
    {
        if (_resultsScroller is not null) return;

        ResultsList.ApplyTemplate();
        ResultsList.UpdateLayout();

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(ResultsList); i++)
        {
            if (VisualTreeHelper.GetChild(ResultsList, i) is not ScrollViewer viewer) continue;

            _resultsScroller = viewer;
            viewer.ScrollChanged += OnResultsScrolled;
            return;
        }
    }

    private void OnResultsScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (_resultsScroller is not { } viewer) return;
        if (e.ExtentHeight <= 0) return;

        // 差一屏就预取下一页：点「下一页」时数据已经在内存里，切换是瞬时的
        var remaining = viewer.ExtentHeight - viewer.VerticalOffset - viewer.ViewportHeight;

        if (remaining > viewer.ViewportHeight) return;

        PrefetchNextPage(_page);
    }

    /// <summary>后台把下一页的数据抓进聚合缓存（不更新界面）。</summary>
    private void PrefetchNextPage(int currentPage)
    {
        var nextPage = currentPage + 1;

        if (nextPage >= _pageCount) return;
        if (_prefetching || _prefetchedPage == nextPage) return;

        _prefetching = true;
        _prefetchedPage = nextPage;
        var request = _request;
        if (request is null) { _prefetching = false; return; }
        var operation = _prefetch.Begin();
        _ = PrefetchAsync();
        async Task PrefetchAsync()
        {
            try
            {
                await request.LoadAsync(nextPage, PageSize, operation.Token);
            }
            catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                AppLog.Error(ex, "prefetch next page");
                if (operation.IsCurrent) _prefetchedPage = -1;
            }
            finally
            {
                if (operation.IsCurrent) _prefetching = false;
            }
        }
    }

    private ScrollViewer? _resultsScroller;
    private int _prefetchedPage = -1;
    private bool _prefetching;

    /// <summary>输入框里按回车直接搜索，不用移动到按钮上。</summary>
    private void Filter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Return)) return;

        e.Handled = true;
        _ = RunSearchAsync(0);
    }

    private async Task RunSearchAsync(int page = 0)
    {
        var operation = _search.Begin();
        _refresh.Cancel();
        _prefetch.Cancel();
        _prefetching = false;
        _prefetchedPage = -1;
        var request = new ResourceSearchRequest(SourcePlatform(), SearchNameBox.Text.Trim(), _projectType,
            GameVersion(), Loader(), Category(), SortOption());
        if (request != _request)
        {
            _cfRefreshPage = -1;
            _cfRefreshAttempt = 0;
            _prefetchedPage = -1;
        }
        _request = request;
        _page = Math.Max(0, page);
        Loading.IsActive = true;

        try
        {
            var result = await request.LoadAsync(_page, PageSize, operation.Token);

            // 翻页点得太快时，前一次（更慢的）请求可能后返回 —— 别让它覆盖当前页
            if (!operation.IsCurrent) return;

            _totalHits = result.Total;
            _pageCount = result.PageCount;

            // 同一个资源在 Modrinth / CurseForge 的两条结果合并成一张卡片（顶部来源标签切换）
            var items = ResourceService.GroupResults(result.Hits)
                .Select(group =>
                {
                    var card = new SearchResultCard(group);

                    // 译名表只有 Mod 这一套数据，光影 / 资源包 / 整合包不套用
                    if (IsMod(card.Current.Hit.ProjectType))
                        card.ChineseTitle = McmodIndex.ChineseFor(card.Current.Hit.Slug, card.Title)
                                            ?? TranslationTable.ChineseFor(card.Title);

                    return card;
                })
                .ToList();

            ResultsList.ItemsSource = items;
            _ = LoadIconsAsync(items, operation);


            // 翻页后回到顶部，不然还停在上一页的底部
            ScrollResultsToTop();
            EnsureScrollHooked();
            PrefetchNextPage(page);

            // 翻页动画：淡入 + 轻微上浮，让「换了一页」这件事看得见
            Controls.UiMotion.Enter(ResultsList);

            // 不再显示“找到 N 个结果”：CurseForge 的 totalCount 封顶 10000，
            // 聚合又是两边相加，数字既不准也没意义，只在没结果时给个提示
            StatusText.Text = items.Count == 0 ? "没有找到结果，换个关键词或条件试试。" : string.Empty;

            BuildPageBar();

            // CurseForge 还在后台抓：过一会儿自己再刷一次，抓到了就会补进来
            if (result.CurseForgePending) ScheduleCurseForgeRefresh(page);
            else if (_cfRefreshPage == page) _cfRefreshAttempt = 0;
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error(ex, "community search");
            if (!operation.IsCurrent) return;

            ResultsList.ItemsSource = null;
            StatusText.Text = "搜索失败：" + ex.Message;
            PageBar.Visibility = Visibility.Collapsed;
        }
        finally
        {
            // 只有「当前这一代」请求才关掉 loading，否则慢请求会把新请求的转圈提前关掉
            if (operation.IsCurrent) Loading.IsActive = false;
        }
    }

    /// <summary>
    /// CurseForge 走镜像，单次要好几秒。界面上先渲染 Modrinth 的结果，
    /// 这里定时回来补刷，直到这一页的 CurseForge 结果到齐为止。
    /// 之前用一个全局的 3 次预算，翻几页就用光了——那之后的页永远只有 Modrinth。
    /// </summary>
    private void ScheduleCurseForgeRefresh(int page)
    {
        // 换页或换搜索条件时重新计数
        if (_cfRefreshPage != page)
        {
            _cfRefreshPage = page;
            _cfRefreshAttempt = 0;
        }

        if (_cfRefreshAttempt >= 6) return;

        var operation = _refresh.Begin();
        var request = _request;

        // 1.2s → 2.4s → 4.8s …（上限 8s），越往后越不急
        var delayMs = Math.Min(8000, 1200 * Math.Pow(2, _cfRefreshAttempt));

        _ = RefreshAsync();
        async Task RefreshAsync()
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), operation.Token);
                if (!operation.IsCurrent || _page != page || request != _request || _cfRefreshAttempt >= 6) return;
                _cfRefreshAttempt++;
                await RunSearchAsync(page);
            }
            catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
            catch (Exception ex) { AppLog.Error(ex, "refresh community search"); }
        }
    }

    private void BuildPageBar()
    {
        // 页数由服务端算好：聚合模式按合并后的卡片数，单平台按接口返回的总数
        var totalPages = Math.Max(1, _pageCount);

        if (totalPages <= 1)
        {
            PageBar.Visibility = Visibility.Collapsed;
            PagePanel.Children.Clear();
            return;
        }

        PageBar.Visibility = Visibility.Visible;
        PageInfo.Text = string.Empty;
        PagePanel.Children.Clear();

        AddPageButton("上一页", Math.Max(0, _page - 1), enabled: _page > 0);

        // 每轮 6 页；走到本轮最后一页时整轮后移，停在第 6 页也能直接看到 6-11
        var (start, end) = PageWindow.Range(_page, totalPages);

        for (var i = start; i <= end; i++)
        {
            var pageNumber = i;
            var button = new Button
            {
                Style = (Style)FindResource("GhostButton"),
                Content = new TextBlock
                {
                    Text = (pageNumber + 1).ToString(),
                    FontSize = 12,
                    Foreground = pageNumber == _page
                        ? Brushes.White
                        : (Brush)FindResource("InkSoft"),
                },
                Background = pageNumber == _page ? (Brush)FindResource("Accent") : Brushes.Transparent,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 0),
            };
            button.Click += (_, _) => _ = RunSearchAsync(pageNumber);
            PagePanel.Children.Add(button);
        }

        AddPageButton("下一页", _page + 1, enabled: _page < totalPages - 1);
    }

    private void AddPageButton(string text, int page, bool enabled)
    {
        var button = new Button
        {
            Style = (Style)FindResource("GhostButton"),
            Content = new TextBlock
            {
                Text = text,
                FontSize = 12,
                Foreground = enabled ? (Brush)FindResource("InkSoft") : Brushes.Gray,
            },
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 0),
            IsEnabled = enabled,
        };

        button.Click += (_, _) => _ = RunSearchAsync(page);
        PagePanel.Children.Add(button);
    }

    /// <summary>版本下拉来源于 Modrinth 的 game_version 标签。</summary>
    private async Task LoadVersionsAsync()
    {
        var operation = _versions.Begin();
        try
        {
            var tags = await _client.GetGameVersionTagsAsync(operation.Token);
            if (!operation.IsCurrent) return;
            if (tags.Count == 0) return;

            var releases = tags
                .Where(t => t.VersionType.Equals("release", StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Version)
                .ToList();

            var versions = (releases.Count > 0 ? releases : tags.Select(t => t.Version).ToList())
                .Distinct()
                .Take(80)
                .ToList();

            var selected = GameVersion();

            VersionCombo.Items.Clear();
            VersionCombo.Items.Add(AllVersionsLabel);
            foreach (var version in versions)
                VersionCombo.Items.Add(version);

            VersionCombo.SelectedIndex = 0;

            if (selected is not null)
            {
                var index = VersionCombo.Items.IndexOf(selected);

                if (index > 0) VersionCombo.SelectedIndex = index;
            }
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error(ex, "modrinth game versions");
        }
    }

    private static async Task LoadIconsAsync(IReadOnlyList<SearchResultCard> cards, Controls.LatestOperation.Lease operation)
    {
        try
        {
            using var semaphore = new SemaphoreSlim(6);
            var tasks = cards.SelectMany(card => card.Items).Where(item => !string.IsNullOrWhiteSpace(item.IconUrl))
                .Select(async item =>
                {
                    await semaphore.WaitAsync(operation.Token);
                    try
                    {
                        var path = await IconCache.EnsureAsync(item.IconUrl!, $"{item.Platform}-{item.ProjectId}", operation.Token);
                        if (operation.IsCurrent && path is not null) item.IconPath = path;
                    }
                    finally { semaphore.Release(); }
                });
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception ex) { AppLog.Error(ex, "community icons"); }
    }

    private const string AllVersionsLabel = "全部（也可自行输入）";

    /// <summary>版本可以下拉选，也可以手输；输入框里写什么就用什么。</summary>
    private string? GameVersion()
    {
        var text = VersionCombo.Text?.Trim();

        if (string.IsNullOrEmpty(text) || text.StartsWith("全部", StringComparison.Ordinal))
            return null;

        return text;
    }

    private string? Loader() =>
        _kind == "mod" ? (LoaderCombo.SelectedItem as ComboBoxItem)?.Tag as string : null;

    private string? Category() => (TypeCombo.SelectedItem as ComboBoxItem)?.Tag as string;

    private static string ProjectTypeOf(string kind) => kind switch
    {
        "pack" => "modpack",
        "datapack" => "datapack",
        "resourcepack" => "resourcepack",
        "shader" => "shader",
        _ => "mod",
    };

    private static string FolderFor(string projectType) => projectType switch
    {
        "resourcepack" => "resourcepacks",
        "shader" => "shaderpacks",
        "datapack" => "datapacks",
        "modpack" => "modpacks",
        _ => "mods",
    };

    /// <summary>开了版本隔离就装进 versions/&lt;版本&gt;，否则装到游戏根目录。</summary>
    private static string GameDir()
    {
        var config = AppConfig.Current;
        if (config.VersionIsolation && !string.IsNullOrWhiteSpace(config.SelectedVersion))
        {
            var dir = Path.Combine(GamePaths.VersionsDir, config.SelectedVersion);
            if (Directory.Exists(dir)) return dir;
        }

        return GamePaths.Root;
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await RunSearchAsync(0);

    private async void ResetSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchNameBox.Text = string.Empty;
        VersionCombo.SelectedIndex = 0;
        if (LoaderCombo.Visibility == Visibility.Visible) LoaderCombo.SelectedIndex = 0;
        TypeCombo.SelectedIndex = 0;

        await RunSearchAsync(0);
    }

    private void OpenDetail_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchResultCard card })
            DetailRequested?.Invoke(card.Current, GameVersion());
    }

    /// <summary>点来源标签：切换这张卡片用哪个平台的数据（不动列表顺序，也不重新请求）。</summary>
    private void SourceChip_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string platform, DataContext: SearchResultCard card }
            || !Enum.TryParse<ResourcePlatform>(platform, ignoreCase: true, out var target))
            return;

        // 切换前先判断是不是真的有变化，没变化就别弹
        var changed = card.Current.Platform != target;
        card.Select(target);
        if (changed) Pop(sender as FrameworkElement);

        // 别让外层「点整行开详情」也跟着触发
        e.Handled = true;
    }

    /// <summary>来源选择沿用统一短淡入，不再弹跳放大。</summary>
    private static void Pop(FrameworkElement? chip)
    {
        if (chip is null) return;

        Controls.UiMotion.Fade(chip, .65, animate: false);
        Controls.UiMotion.Fade(chip, 1, milliseconds: Controls.UiMotion.SelectionMilliseconds);
    }

    private ResourceSort SortOption() =>
        ((SortCombo.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "updated" => ResourceSort.Updated,
            "relevance" => ResourceSort.Relevance,
            _ => ResourceSort.Downloads,
        };

    private ResourcePlatform? SourcePlatform() =>
        ((SourceCombo.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "curseforge" => ResourcePlatform.CurseForge,
            "modrinth" => ResourcePlatform.Modrinth,
            _ => null,
        };

    private async void InstallPack_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择整合包",
            Filter = "Modrinth 整合包 (*.mrpack)|*.mrpack|所有文件 (*.*)|*.*",
        };

        if (dialog.ShowDialog() != true) return;

        await ImportPackAsync(dialog.FileName);
    }

    private async Task ImportPackAsync(string filePath)
    {
        var owner = Window.GetWindow(this) as MainWindow;
        var task = DownloadCenter.Begin($"导入整合包：{System.IO.Path.GetFileName(filePath)}");
        task.RetryAction = () => ImportPackAsync(filePath);

        try
        {
            var progress = new Progress<InstallProgress>(p =>
            {
                StatusText.Text = p.Message;
                DownloadCenter.Report(task, p.Message, p.Percent);
            });

            var instance = await ModpackImporter.ImportAsync(filePath, progress, task.Token);

            StatusText.Text = $"整合包已导入：{instance}";
            DownloadCenter.Complete(task, $"已导入 {instance}");
            owner?.ShowToast($"整合包已导入：{instance}");
            owner?.RefreshInstances();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消导入";
            DownloadCenter.Cancelled(task);
            owner?.ShowToast("已取消导入");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "import modpack");
            StatusText.Text = "导入失败：" + ex.Message;
            DownloadCenter.Fail(task, "失败：" + ex.Message);
            owner?.ShowToast("导入失败：" + ex.Message);
        }
    }
}
