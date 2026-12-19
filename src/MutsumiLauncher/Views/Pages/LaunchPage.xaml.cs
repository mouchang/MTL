using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MutsumiLauncher.Services;
using MutsumiLauncher.Views;

namespace MutsumiLauncher.Views.Pages;

public partial class LaunchPage : UserControl
{
    private IReadOnlyList<string> _versions = [];
    private bool _subscribed;
    private FileSystemWatcher? _watcher;
    private DispatcherTimer? _watcherDebounce;

    public LaunchPage()
    {
        InitializeComponent();
        PatchVersionCombo.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(PatchVersionText_TextChanged));
        PatchVersionCombo.LostKeyboardFocus += PatchVersionCombo_LostKeyboardFocus;
        SizeChanged += (_, _) => UpdatePatchCardVisibility();
        Loaded += (_, _) =>
        {
            RefreshVersions();
            StartWatchingVersions();

            if (!_subscribed && Window.GetWindow(this) is MainWindow main)
            {
                _subscribed = true;
                main.VersionSelectionChanged += RefreshVersions;
                main.AccountChanged += _ => ApplyAccount();
            }

            ApplyAccount();
            _ = LoadPatchIndexAsync();
        };
        Unloaded += (_, _) => StopWatchingVersions();
    }

    /// <summary>实时监听 versions 目录，安装/删除/重命名版本后自动刷新，不用手动点刷新。</summary>
    private void StartWatchingVersions()
    {
        if (_watcher is not null) return;

        try
        {
            Directory.CreateDirectory(GamePaths.VersionsDir);

            if (_watcherDebounce is null)
            {
                _watcherDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
                _watcherDebounce.Tick += (_, _) =>
                {
                    _watcherDebounce.Stop();
                    if (IsLoaded) RefreshVersions();
                };
            }

            _watcher = new FileSystemWatcher(GamePaths.VersionsDir)
            {
                NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName,
                IncludeSubdirectories = false,
            };

            void Schedule()
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_watcherDebounce is null || !IsLoaded) return;
                    _watcherDebounce.Stop();
                    _watcherDebounce.Start();
                }));
            }

            _watcher.Created += (_, _) => Schedule();
            _watcher.Deleted += (_, _) => Schedule();
            _watcher.Renamed += (_, _) => Schedule();
            _watcher.EnableRaisingEvents = true;

            AppLog.Info("watching versions dir: " + GamePaths.VersionsDir);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "watch versions");
        }
    }

    private void StopWatchingVersions()
    {
        try
        {
            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
                _watcher = null;
            }

            _watcherDebounce?.Stop();
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>重新读取版本列表和账号信息（切回启动页 / 安装完成后调用）。</summary>
    public void RefreshAll()
    {
        RefreshVersions();
        ApplyAccount();
    }

    /// <summary>读取已安装版本，恢复上次选择。</summary>
    public void RefreshVersions()
    {
        _versions = GameLauncher.InstalledVersions();
        VersionText.Text = DisplayVersion(SelectedVersion());

        var config = AppConfig.Current;

        if (_versions.Count > 0 && !_versions.Contains(config.SelectedVersion))
        {
            // 当前版本被删除或改名：自动切换到第一个可用版本
            config.SelectedVersion = _versions[0];
            config.Save();
            VersionText.Text = DisplayVersion(config.SelectedVersion);
        }
        else if (string.IsNullOrWhiteSpace(config.SelectedVersion) && _versions.Count > 0)
        {
            config.SelectedVersion = _versions[0];
            config.Save();
        }
    }

    /// <summary>引用实例在界面上标成「版本名（引用）」，内部仍用 ref-xxx。</summary>
    private static string DisplayVersion(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "未安装版本" : ExternalSourceService.DisplayName(name);

    /// <summary>头像显示尺寸，按这个尺寸生成位图才能 1:1 清晰。</summary>
    private const int AvatarSize = 88;

    private void ApplyAccount()
    {
        var account = AccountService.EnsureDefault();
        AccountNameText.Text = account.Name;
        AccountTypeBadge.Text = account.TypeLabel;

        // 微软账号显示皮肤正脸，离线默认史蒂夫
        if (!string.IsNullOrWhiteSpace(account.SkinPath) && File.Exists(account.SkinPath)
            && SkinService.CreateFace(account.SkinPath, AvatarSize) is { } face)
        {
            AvatarImage.Source = face;
        }
        else
        {
            AvatarImage.Source = new BitmapImage(new Uri("pack://application:,,,/Assets/steve-head.png"));
        }
    }

    // ==================== Minecraft 官方更新公告 ====================

    private readonly Controls.LatestOperation _patchIndexOperation = new();
    private readonly Controls.LatestOperation _patchDetailOperation = new();
    private bool _patchStarted;

    /// <summary>窗口太窄时（会和左侧的版本/启动区重叠）把公告卡片收起来。</summary>
    private void UpdatePatchCardVisibility()
        => PatchCard.Visibility = ActualWidth >= 1000 ? Visibility.Visible : Visibility.Collapsed;

    private async Task LoadPatchIndexAsync()
    {
        if (_patchStarted) return;
        _patchStarted = true;

        // 有本地缓存就先显示（秒开），再后台和云端核对目录。
        if (PatchNotesService.TryGetCachedIndex() is { } cached)
        {
            ApplyPatchIndex(cached);
            _ = RefreshPatchIndexAsync();
            return;
        }

        var lease = _patchIndexOperation.Begin();
        PatchMetaText.Text = "正在加载官方更新公告…";

        try
        {
            var index = await PatchNotesService.FetchIndexAsync(lease.Token);
            if (!lease.IsCurrent) return;

            ApplyPatchIndex(index);
        }
        catch (OperationCanceledException)
        {
            _patchStarted = false;
        }
        catch (Exception ex)
        {
            _patchStarted = false;
            AppLog.Error(ex, "load patch notes index");
            if (lease.IsCurrent) PatchMetaText.Text = "官方更新公告加载失败，稍后再试。";
        }
    }

    private void ApplyPatchIndex(IReadOnlyList<PatchNoteEntry> index)
    {
        _patchIndex = index;
        PatchVersionCombo.ItemsSource = index;
        PatchVersionCombo.SelectedItem = index.FirstOrDefault(entry => entry.IsRelease) ?? index[0];
    }

    /// <summary>缓存先显示之后，后台再拉一次官方目录；只有出现新条目才改 UI 列表。</summary>
    private async Task RefreshPatchIndexAsync()
    {
        var lease = _patchIndexOperation.Begin();
        try
        {
            var fresh = await PatchNotesService.FetchIndexAsync(lease.Token);
            if (!lease.IsCurrent || SamePatchIndex(_patchIndex, fresh)) return;

            // 用户正在翻筛选后的下拉时不要打断：只把新目录存下来，等还原列表时生效。
            if (!ReferenceEquals(PatchVersionCombo.ItemsSource, _patchIndex))
            {
                _patchIndex = fresh;
                return;
            }

            ApplyRefreshedPatchIndex(fresh);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Error(ex, "refresh patch notes index"); }
    }

    private static bool SamePatchIndex(IReadOnlyList<PatchNoteEntry> a, IReadOnlyList<PatchNoteEntry> b)
        => a.Count == b.Count
           && a.Zip(b).All(pair => pair.First.Id == pair.Second.Id
                                   && pair.First.Title == pair.Second.Title
                                   && pair.First.Date == pair.Second.Date);

    private void ApplyRefreshedPatchIndex(IReadOnlyList<PatchNoteEntry> fresh)
    {
        var currentId = _currentPatch?.Id;
        var same = fresh.FirstOrDefault(entry => entry.Id == currentId)
                   ?? fresh.FirstOrDefault(entry => entry.IsRelease) ?? fresh[0];

        _patchFiltering = true;
        try
        {
            _patchIndex = fresh;
            PatchVersionCombo.ItemsSource = fresh;
            PatchVersionCombo.SelectedItem = same;
            PatchVersionCombo.Text = same.ToString();
        }
        finally
        {
            _patchFiltering = false;
        }

        _currentPatch = same;
        if (currentId != same.Id) _ = RefreshPatchBodyAsync();
    }

    private PatchNoteEntry? _currentPatch;
    private IReadOnlyList<PatchNoteEntry> _patchIndex = [];
    private bool _patchFiltering;

    /// <summary>可编辑 ComboBox：输入文字时就地过滤版本列表（版本号 / 正式版 / 快照）。</summary>
    private void PatchVersionText_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_patchFiltering || _currentPatch is null) return;

        var text = PatchVersionCombo.Text ?? string.Empty;
        if (string.Equals(text, _currentPatch.ToString(), StringComparison.Ordinal)) return;

        FilterPatchVersions(text);
    }

    private void FilterPatchVersions(string query)
    {
        var text = query.Trim();
        var filtered = _patchIndex
            .Where(entry => text.Length == 0
                || entry.ToString().Contains(text, StringComparison.OrdinalIgnoreCase)
                || entry.Title.Contains(text, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // 换 ItemsSource 会让 WPF 清掉可编辑文本框的 Text 和选区；
        // 先记住选区，过滤后把文字和光标原样放回去（否则光标会跳到最前）。
        var edit = PatchVersionCombo.Template?.FindName("PART_EditableTextBox", PatchVersionCombo) as TextBox;
        var selectionStart = edit?.SelectionStart ?? query.Length;
        var selectionLength = edit?.SelectionLength ?? 0;

        _patchFiltering = true;
        try
        {
            PatchVersionCombo.ItemsSource = filtered;
            PatchVersionCombo.Text = query;
            PatchVersionCombo.IsDropDownOpen = filtered.Count > 0;

            if (edit is not null)
            {
                edit.SelectionStart = Math.Min(selectionStart, edit.Text.Length);
                edit.SelectionLength = Math.Min(selectionLength, edit.Text.Length - edit.SelectionStart);
            }
        }
        finally
        {
            _patchFiltering = false;
        }

        if (filtered.Count == 0 && text.Length > 0)
            (Window.GetWindow(this) as MainWindow)?.ShowToast("没有找到匹配的版本：" + text);
    }

    private void PatchVersionCombo_DropDownClosed(object sender, EventArgs e)
    {
        if (_patchFiltering) return;
        if (!ReferenceEquals(PatchVersionCombo.ItemsSource, _patchIndex)) RestorePatchVersionList();
    }

    private void PatchVersionCombo_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_patchFiltering) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (PatchVersionCombo.IsKeyboardFocusWithin || PatchVersionCombo.IsDropDownOpen || _currentPatch is null) return;
            if (!string.Equals(PatchVersionCombo.Text, _currentPatch.ToString(), StringComparison.Ordinal))
                RestorePatchVersionList();
        }), DispatcherPriority.Input);
    }

    /// <summary>没选中就关掉下拉 / 搜不到时，还原完整列表和当前版本。</summary>
    private void RestorePatchVersionList()
    {
        var current = _patchIndex.FirstOrDefault(entry => entry.Id == _currentPatch?.Id) ?? _currentPatch;

        _patchFiltering = true;
        try
        {
            PatchVersionCombo.ItemsSource = _patchIndex;
            PatchVersionCombo.SelectedItem = current;
            PatchVersionCombo.Text = current?.ToString() ?? string.Empty;
            _currentPatch = current;
        }
        finally
        {
            _patchFiltering = false;
        }
    }

    private void PatchVersion_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var filtered = !ReferenceEquals(PatchVersionCombo.ItemsSource, _patchIndex);

        if (e.Key == Key.Escape && (PatchVersionCombo.IsDropDownOpen || filtered))
        {
            PatchVersionCombo.IsDropDownOpen = false;
            if (filtered) RestorePatchVersionList();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter) return;

        if (PatchVersionCombo.SelectedItem is not PatchNoteEntry
            && PatchVersionCombo.ItemsSource is IEnumerable<PatchNoteEntry> candidates)
        {
            if (candidates.FirstOrDefault() is { } first)
                PatchVersionCombo.SelectedItem = first;
            else if (filtered)
                RestorePatchVersionList();
            e.Handled = true;
        }
    }


    private async void PatchVersion_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_patchFiltering) return;

        _currentPatch = PatchVersionCombo.SelectedItem as PatchNoteEntry;
        if (_currentPatch is not null && PatchVersionCombo.IsEditable
            && PatchVersionCombo.Text != _currentPatch.ToString())
            PatchVersionCombo.Text = _currentPatch.ToString();
        await RefreshPatchBodyAsync();
    }

    private async void PatchWikiToggle_Click(object sender, RoutedEventArgs e) => await RefreshPatchBodyAsync();

    private async Task RefreshPatchBodyAsync()
    {
        if (_currentPatch is not { } entry) return;

        var lease = _patchDetailOperation.Begin();
        var wiki = PatchWikiToggle.IsChecked != true;
        PatchMetaText.Text = entry.Title + " · 正在加载…";

        try
        {
            if (wiki)
            {
                var extract = await PatchNotesService.GetWikiExtractAsync(entry, lease.Token);
                if (!lease.IsCurrent) return;

                if (string.IsNullOrWhiteSpace(extract))
                {
                    PatchMetaText.Text = entry.Title + " · " + DisplayDate(entry.Date);
                    ShowBlocks([new PatchNoteBlock("p", "中文 Minecraft Wiki 暂无该版本的翻译。")]);
                    PatchSourceText.Text = "中文 Minecraft Wiki · zh.minecraft.wiki";
                    return;
                }

                PatchMetaText.Text = entry.Title + " · " + DisplayDate(entry.Date);
                ShowBlocks(PatchNoteWiki.ToBlocks(extract));
                PatchSourceText.Text = "翻译来自 中文 Minecraft Wiki · zh.minecraft.wiki（CC BY-NC-SA 3.0）";
                return;
            }

            var html = await PatchNotesService.GetBodyAsync(entry, lease.Token);
            if (!lease.IsCurrent) return;

            PatchMetaText.Text = entry.Title + " · " + DisplayDate(entry.Date);
            ShowBlocks(PatchNoteHtml.ToBlocks(html));
            PatchSourceText.Text = "内容来自 Minecraft 官方更新日志（英文原文） · launchercontent.mojang.com";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex, wiki ? "load wiki patch translation" : "load patch notes body");
            if (!lease.IsCurrent) return;

            PatchMetaText.Text = entry.Title;
            PatchBodyPanel.Children.Clear();
            PatchBodyPanel.Children.Add(new TextBlock
            {
                Text = (wiki ? "中文 Wiki 翻译没能加载出来：" : "这篇公告没能加载出来：") + ex.Message,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Margin = new Thickness(0, 8, 0, 0),
            });
        }
    }

    private static string DisplayDate(string value)
        => DateTimeOffset.TryParse(value, out var date) ? date.ToLocalTime().ToString("yyyy-MM-dd") : "";

    private void ShowBlocks(IReadOnlyList<PatchNoteBlock> blocks)
    {
        PatchBodyPanel.Children.Clear();

        foreach (var block in blocks)
        {
            var text = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = block.Kind == "li" ? "•  " + block.Text : block.Text,
            };

            switch (block.Kind)
            {
                case "h1":
                    text.FontSize = 19; text.FontWeight = FontWeights.SemiBold; text.Margin = new Thickness(0, 14, 0, 4); break;
                case "h2":
                    text.FontSize = 16; text.FontWeight = FontWeights.SemiBold; text.Margin = new Thickness(0, 14, 0, 4); break;
                case "h3":
                    text.FontSize = 14.5; text.FontWeight = FontWeights.SemiBold; text.Margin = new Thickness(0, 10, 0, 2); break;
                case "h4":
                    text.FontSize = 13.5; text.FontWeight = FontWeights.SemiBold; text.Margin = new Thickness(0, 8, 0, 2); break;
                case "li":
                    text.FontSize = 13.5; text.Margin = new Thickness(8, 0, 0, 3); break;
                case "quote":
                    text.FontSize = 13.5; text.FontStyle = FontStyles.Italic; text.Margin = new Thickness(0, 0, 0, 6); break;
                default:
                    text.FontSize = 13.5; text.Margin = new Thickness(0, 0, 0, 8); break;
            }

            text.SetResourceReference(TextBlock.ForegroundProperty,
                block.Kind is "h1" or "h2" or "h3" or "h4" ? "Ink" : "InkSoft");
            PatchBodyPanel.Children.Add(text);
        }
    }

    private string? SelectedVersion()
    {
        if (_versions.Count == 0) return null;

        var selected = AppConfig.Current.SelectedVersion;
        return _versions.Contains(selected) ? selected : _versions[0];
    }

    private void VersionPill_Click(object sender, RoutedEventArgs e)
    {
        if (_versions.Count == 0)
        {
            (Window.GetWindow(this) as MainWindow)?.ShowToast("还没有安装任何版本，先去下载页装一个吧。");
            return;
        }

        (Window.GetWindow(this) as MainWindow)?.OpenVersionPicker();
    }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var owner = Window.GetWindow(this) as MainWindow;

        var version = SelectedVersion();
        if (version is null)
        {
            owner?.ShowToast("还没有安装任何版本，先去下载页装一个吧。");
            return;
        }

        var config = AppConfig.Current;
        if (config.SelectedVersion != version)
        {
            config.SelectedVersion = version;
            config.Save();
        }

        var original = button.Content;
        button.IsEnabled = false;
        button.Content = "启动中…";

        try
        {
            var account = AccountService.Current ?? AccountService.EnsureDefault();

            // 正版账号：游戏令牌 24 小时过期，启动前用刷新令牌免密续期
            if (account.IsMicrosoft && !await AccountService.EnsureFreshAsync(account))
            {
                var relogin = MessageDialog.Show(owner, "正版账号需要重新登录",
                    "登录状态已过期，请到账号选择里重新登录微软账号。" + Environment.NewLine +
                    "本次将用原账号名以离线模式启动。",
                    "继续启动", "取消");

                if (relogin != true) return;
            }

            var launcher = new GameLauncher();
            var settings = InstanceSettings.Load(version);
            var options = new LaunchOptions(account.Name, account.Uuid, account.AccessToken,
                account.IsMicrosoft, account.Xuid, settings.EffectiveJavaPath, settings.EffectiveMemoryMb,
                settings.EffectiveIsolation);

            var panel = new LaunchPanelView();
            panel.Start(version, settings.EffectiveJavaPath);
            owner?.ShowLaunchPanel(panel);

            var progress = new Progress<LaunchProgress>(panel.Update);

            var result = await launcher.LaunchAsync(version, options, progress);

            if (result.Started)
                panel.SetRunning(result.ProcessId, result.LogPath);
            else
                panel.SetFailed(result.Message);

            owner?.ShowToast(result.Message);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "launch game");
            owner?.ShowToast("启动失败：" + ex.Message);
        }
        finally
        {
            button.Content = original;
            button.IsEnabled = true;
        }
    }

    private void SwitchAccount_Click(object sender, RoutedEventArgs e)
    {
        (Window.GetWindow(this) as MainWindow)?.OpenAccountPicker();
    }

    private void VersionSettings_Click(object sender, RoutedEventArgs e)
    {
        (Window.GetWindow(this) as MainWindow)?.OpenVersionSettings();
    }
}