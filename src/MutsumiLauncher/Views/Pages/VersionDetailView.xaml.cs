using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MutsumiLauncher.Services;
using MutsumiLauncher.ViewModels;

namespace MutsumiLauncher.Views.Pages;

public partial class VersionDetailView : UserControl
{
    private VersionEntry? _entry;
    private Action? _onBack;
    private Action<string>? _toast;

    private string? _selectedLoader;
    private string? _selectedLoaderVersion;

    private readonly Dictionary<string, bool> _loaded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OptiFineBuild> _optiFineBuilds = new(StringComparer.Ordinal);
    private readonly VersionLoaderCatalog _catalog;
    private readonly VersionInstallation _installation;
    private readonly Dictionary<string, Controls.LatestOperation> _loaderLoads = new(StringComparer.Ordinal);
    private readonly Controls.LatestOperation _apiLoad = new();
    private readonly Controls.LatestOperation _installedLoad = new();
    private readonly Controls.LatestOperation _installView = new();
    private bool _installing;
    private readonly List<Button> _fabricApiChips = [];
    private ModrinthVersion? _selectedFabricApi;
    private bool _fabricApiLoaded;
    private readonly Dictionary<string, List<Button>> _chips = new(StringComparer.Ordinal);

    public VersionDetailView() : this(new(), new()) { }

    internal VersionDetailView(VersionLoaderCatalog catalog, VersionInstallation installation)
    {
        _catalog = catalog;
        _installation = installation;
        InitializeComponent();
        Unloaded += (_, _) => CancelReads();
        Loaded += (_, _) =>
        {
            _ = LoadInstalledAsync();
            foreach (var kind in new[] { "fabric", "forge", "neoforge", "optifine" })
                if (Panel(kind)?.Visibility == Visibility.Visible && !_loaded.GetValueOrDefault(kind)) _ = PopulateLoaderAsync(kind);
            if (_selectedLoader == "fabric" && !_fabricApiLoaded) _ = LoadFabricApiAsync();
        };
    }

    public void Load(VersionEntry entry, Action onBack, Action<string> toast)
    {
        CancelReads();
        _entry = entry;
        _onBack = onBack;
        _toast = toast;

        VersionText.Text = entry.Name;
        InstanceNameBox.Text = entry.Name;
        VersionCaption.Text = entry.Caption;
        BreadcrumbText.Text = $"原版资源 / {entry.Name}";
        HintText.Text = string.Empty;

        _selectedLoader = null;
        _selectedLoaderVersion = null;
        _selectedFabricApi = null;
        _fabricApiLoaded = false;
        _fabricApiChips.Clear();
        FabricApiVersions.Children.Clear();
        FabricApiSection.Visibility = Visibility.Collapsed;
        _loaded.Clear();
        _chips.Clear();
        _optiFineBuilds.Clear();

        foreach (var kind in new[] { "fabric", "forge", "neoforge", "optifine" })
        {
            var wrap = VersionsPanel(kind);
            wrap?.Children.Clear();
            var panel = Panel(kind);
            if (panel is not null) panel.Visibility = Visibility.Collapsed;
            var chevron = Chevron(kind);
            if (chevron is not null) chevron.Text = "\uE76C";
        }

        FabricRow.IsEnabled = true;
        ForgeRow.IsEnabled = true;
        NeoForgeRow.IsEnabled = true;
        OptiFineRow.IsEnabled = true;

        FabricStatus.Text = ForgeStatus.Text = NeoForgeStatus.Text = OptiFineStatus.Text = "可以添加";
        StartButton.Content = "开始下载";
        StartButton.IsEnabled = !_installing;
        if (IsLoaded) _ = LoadInstalledAsync();
    }

    private void CancelReads()
    {
        foreach (var operation in _loaderLoads.Values) operation.Cancel();
        _apiLoad.Cancel(); _installedLoad.Cancel(); _installView.Cancel();
    }

    private async Task LoadInstalledAsync()
    {
        if (_entry is null) return;
        var game = _entry.Name;
        var operation = _installedLoad.Begin();
        try
        {
            var found = await Task.Run(() => VersionLoaderCatalog.Installed(GamePaths.VersionsDir, game, operation.Token), operation.Token);
            if (!operation.IsCurrent || _selectedLoader is not null) return;
            foreach (var kind in new[] { "fabric", "forge", "neoforge", "optifine" })
                if (Status(kind) is { } status) status.Text = found.Contains(kind) ? "已安装" : "可以添加";
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error(ex, "scan installed loaders");
        }
    }

    private TextBlock? Status(string kind) => kind switch
    {
        "fabric" => FabricStatus,
        "forge" => ForgeStatus,
        "optifine" => OptiFineStatus,
        _ => NeoForgeStatus,
    };

    private TextBlock? Chevron(string kind) => kind switch
    {
        "fabric" => FabricChevron,
        "forge" => ForgeChevron,
        "optifine" => OptiFineChevron,
        _ => NeoForgeChevron,
    };

    private WrapPanel VersionsPanel(string kind) => kind switch
    {
        "fabric" => FabricVersions,
        "forge" => ForgeVersions,
        "optifine" => OptiFineVersions,
        _ => NeoForgeVersions,
    };

    private Border? Panel(string kind) => kind switch
    {
        "fabric" => FabricVersionsPanel,
        "forge" => ForgeVersionsPanel,
        "optifine" => OptiFineVersionsPanel,
        _ => NeoForgeVersionsPanel,
    };

    private TextBlock? Hint(string kind) => kind switch
    {
        "fabric" => FabricVersionsHint,
        "forge" => ForgeVersionsHint,
        "optifine" => OptiFineVersionsHint,
        _ => NeoForgeVersionsHint,
    };

    private static string LoaderName(string kind) => VersionLoaderCatalog.DisplayName(kind);

    private void Back_Click(object sender, RoutedEventArgs e) { CancelReads(); _onBack?.Invoke(); }

    private async void Fabric_Click(object sender, RoutedEventArgs e) => await ToggleLoaderAsync("fabric");

    private async void Forge_Click(object sender, RoutedEventArgs e) => await ToggleLoaderAsync("forge");

    private async void NeoForge_Click(object sender, RoutedEventArgs e) => await ToggleLoaderAsync("neoforge");

    private async void OptiFine_Click(object sender, RoutedEventArgs e) => await ToggleLoaderAsync("optifine");

    private async Task ToggleLoaderAsync(string kind)
    {
        if (_selectedLoaderVersion is not null && _selectedLoader != kind) return;

        var panel = Panel(kind);
        var chevron = Chevron(kind);
        if (panel is null) return;

        if (panel.Visibility == Visibility.Visible)
        {
            if (_loaderLoads.TryGetValue(kind, out var load)) load.Cancel();
            panel.Visibility = Visibility.Collapsed;
            if (chevron is not null) chevron.Text = "\uE76C";
            return;
        }

        panel.Visibility = Visibility.Visible;
        if (chevron is not null) chevron.Text = "\uE70E";

        await PopulateLoaderAsync(kind);
    }

    private async Task PopulateLoaderAsync(string kind)
    {
        if (_entry is null || _loaded.GetValueOrDefault(kind)) return;
        if (!_loaderLoads.TryGetValue(kind, out var slot)) _loaderLoads[kind] = slot = new();
        var operation = slot.Begin();
        var request = new VersionLoaderRequest(_entry.Name, kind);
        var hint = Hint(kind);
        if (hint is not null) hint.Text = $"正在获取 {LoaderName(kind)} 版本…";

        try
        {
            var versions = await _catalog.LoadAsync(request, operation.Token);
            if (!operation.IsCurrent) return;
            var wrap = VersionsPanel(kind);
            wrap.Children.Clear();
            _chips[kind] = [];

            if (versions.Count == 0)
            {
                if (hint is not null) hint.Text = $"{LoaderName(kind)} 暂不支持这个游戏版本。";
                return;
            }

            if (hint is not null) hint.Text = $"选择 {LoaderName(kind)} 版本（共 {versions.Count} 个）：";

            foreach (var version in versions)
            {
                if (version.OptiFine is { } build) _optiFineBuilds[version.Version] = build;
                var chip = CreateChip(kind, version.Version);
                wrap.Children.Add(chip);
                _chips[kind].Add(chip);
            }

            _loaded[kind] = true;
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error(ex, $"load {kind} versions");
            if (operation.IsCurrent && hint is not null) hint.Text = $"获取 {LoaderName(kind)} 版本失败：{ex.Message}";
        }
    }

    private Button CreateChip(string kind, string version)
    {
        var chip = new Button
        {
            Style = (Style)FindResource("GhostButton"),
            Content = new TextBlock
            {
                Text = version,
                FontSize = 12,
                Foreground = (Brush)FindResource("InkSoft"),
            },
            Tag = version,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 6),
        };

        chip.Click += (_, _) => SelectLoader(kind, chip, version);
        return chip;
    }

    private void SelectLoader(string kind, Button chip, string version)
    {
        if (_chips.TryGetValue(kind, out var chips))
        {
            foreach (var item in chips)
            {
                var selected = item == chip;
                item.Background = selected ? (Brush)FindResource("Accent") : Brushes.Transparent;

                if (item.Content is TextBlock text)
                {
                    text.Foreground = selected ? Brushes.White : (Brush)FindResource("InkSoft");
                    text.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                }
            }
        }

        _selectedLoader = kind;
        _selectedLoaderVersion = version;

        // 选加载器后默认给一个不冲突的实例名，用户仍可修改
        InstanceNameBox.Text = $"{_entry?.Name}-{LoaderName(kind)}-{version}";

        FabricStatus.Text = "与所选加载器不互通";
        ForgeStatus.Text = "与所选加载器不互通";
        NeoForgeStatus.Text = "与所选加载器不互通";
        OptiFineStatus.Text = "与所选加载器不互通";
        if (Status(kind) is { } status) status.Text = $"已选 {version}";

        FabricRow.IsEnabled = kind == "fabric";
        ForgeRow.IsEnabled = kind == "forge";
        NeoForgeRow.IsEnabled = kind == "neoforge";
        OptiFineRow.IsEnabled = kind == "optifine";

        StartButton.Content = "开始下载";
        HintText.Text = $"已选择 {LoaderName(kind)} {version}，点击「开始下载」。";

        if (kind == "fabric")
            _ = LoadFabricApiAsync();
        else
            FabricApiSection.Visibility = Visibility.Collapsed;
    }

    private async Task LoadFabricApiAsync()
    {
        FabricApiSection.Visibility = Visibility.Visible;

        if (_fabricApiLoaded) return;
        if (_entry is null) return;
        var operation = _apiLoad.Begin();
        var game = _entry.Name;

        FabricApiHint.Text = "正在获取 Fabric API 版本…";
        FabricApiVersions.Children.Clear();
        _fabricApiChips.Clear();

        try
        {
            var matching = await _catalog.FabricApiAsync(game, operation.Token);
            if (!operation.IsCurrent) return;
            _fabricApiLoaded = true;

            AddFabricApiChip(null, "不安装");

            foreach (var version in matching)
                AddFabricApiChip(version, version.VersionNumber);

            if (matching.Count > 0)
                SelectFabricApi(matching[0], _fabricApiChips.Count > 1 ? _fabricApiChips[1] : null);
            else
                FabricApiHint.Text = "这个游戏版本没有可用的 Fabric API，将只安装加载器。";
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error(ex, "load fabric api");
            if (operation.IsCurrent) FabricApiHint.Text = "获取 Fabric API 版本失败：" + ex.Message;
        }
    }

    private void AddFabricApiChip(ModrinthVersion? version, string label)
    {
        var chip = new Button
        {
            Style = (Style)FindResource("GhostButton"),
            Content = new TextBlock { Text = label, FontSize = 12, Foreground = (Brush)FindResource("InkSoft") },
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 6),
        };

        chip.Click += (_, _) => SelectFabricApi(version, chip);
        FabricApiVersions.Children.Add(chip);
        _fabricApiChips.Add(chip);
    }

    private void SelectFabricApi(ModrinthVersion? version, Button? chip)
    {
        _selectedFabricApi = version;

        foreach (var item in _fabricApiChips)
        {
            var selected = chip is not null ? item == chip : false;
            item.Background = selected ? (Brush)FindResource("Accent") : Brushes.Transparent;

            if (item.Content is TextBlock text)
            {
                text.Foreground = selected ? Brushes.White : (Brush)FindResource("InkSoft");
                text.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }

        FabricApiHint.Text = version is null
            ? "Fabric API：不安装"
            : $"Fabric API：已选 {version.VersionNumber}";
    }

    private async void StartDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_entry is null || _installing) return;
        var instanceName = InstanceNameBox.Text.Trim();
        if (instanceName.Length == 0) instanceName = _entry.Name;
        VersionInstallRequest request;
        try
        {
            _optiFineBuilds.TryGetValue(_selectedLoaderVersion ?? "", out var build);
            request = VersionInstallRequest.Capture(_entry.Name, _entry.Url, instanceName, _selectedLoader,
                _selectedLoaderVersion, build, _selectedFabricApi);
        }
        catch (Exception ex) { _toast?.Invoke(ex.Message); return; }
        await InstallVersionAsync(request);
    }

    private async Task InstallVersionAsync(VersionInstallRequest request)
    {
        if (_installing) return;
        _installing = true;
        StartButton.IsEnabled = false;
        var view = _installView.Begin();
        var toast = _toast;
        var task = DownloadCenter.Begin(request.Title);
        try
        {
            var result = await _installation.RunAsync(task, request);
            if (!view.IsCurrent) return;
            if (result.Succeeded)
            {
                if (request.Loader is { } loader && _selectedLoader == loader && _selectedLoaderVersion == request.LoaderVersion
                    && Status(loader) is { } status) status.Text = "已安装";
                HintText.Text = "可以在启动页切换到该版本并启动。";
                toast?.Invoke($"安装完成：{request.InstanceName}");
            }
            else toast?.Invoke(result.Cancelled ? "已取消安装" : "安装失败：" + result.Error);
        }
        finally
        {
            _installing = false;
            StartButton.IsEnabled = true;
        }
    }
}
