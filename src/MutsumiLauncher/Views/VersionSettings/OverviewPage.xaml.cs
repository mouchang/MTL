using System.IO;
using System.Windows;
using System.Windows.Controls;
using MutsumiLauncher.Services;
using MutsumiLauncher.Views;

namespace MutsumiLauncher.Views.VersionSettings;

public partial class OverviewPage : UserControl, IInstancePage
{
    private string _version = string.Empty;
    private bool _busy;
    private readonly Controls.LatestOperation _refresh = new();

    public OverviewPage()
    {
        InitializeComponent();
        Unloaded += (_, _) => _refresh.Cancel();
        Loaded += (_, _) => { if (!string.IsNullOrWhiteSpace(_version)) _ = RefreshAsync(); };
    }

    /// <summary>实例被重命名（参数为新名称）。</summary>
    public event Action<string>? Renamed;

    /// <summary>实例被删除。</summary>
    public event Action? Deleted;

    public void SetInstance(string version)
    {
        _version = version;
        RefreshDangerButton();
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        var operation = _refresh.Begin();
        var version = _version;
        if (string.IsNullOrWhiteSpace(_version))
        {
            NameText.Text = "未选择实例";
            CaptionText.Text = "先在启动页选择一个版本。";
            return;
        }

        NameText.Text = _version;
        CaptionText.Text = "正在读取…";
        RenameBox.Text = _version;

        InstanceInfo info;
        try
        {
            // SizeBytes 是延迟扫盘属性，也必须在后台读取，不能 await 后又在 UI 线程递归目录。
            var result = await Task.Run(() =>
            {
                operation.Token.ThrowIfCancellationRequested();
                var snapshot = InstanceService.GetInfo(version);
                _ = snapshot.SizeBytes;
                return snapshot;
            }, operation.Token);
            if (!operation.IsCurrent) return;
            info = result;
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            AppLog.Error(ex, "instance info");
            if (operation.IsCurrent) CaptionText.Text = "读取失败：" + ex.Message;
            return;
        }

        NameText.Text = info.Name;
        CaptionText.Text = $"{info.Loader} · 基础版本 {info.GameVersion}";

        PathText.Text = info.Path;
        SizeText.Text = InstanceService.FormatSize(info.SizeBytes);
        ModText.Text = $"{info.ModCount} 个";

        var settings = InstanceSettings.Load(version);
        JavaText.Text = string.IsNullOrWhiteSpace(settings.JavaPath)
            ? "跟随全局"
            : Path.GetFileName(Path.GetDirectoryName(settings.JavaPath)) ?? settings.JavaPath;

        MemoryText.Text = settings.MemoryMb switch
        {
            > 0 => $"{settings.MemoryMb} MB",
            < 0 => "自动分配",
            _ => "跟随全局",
        };
    }

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || string.IsNullOrWhiteSpace(_version)) return;

        var newName = RenameBox.Text.Trim();
        if (newName.Length == 0)
        {
            Toast("实例名称不能为空。");
            return;
        }

        if (newName == _version)
        {
            Toast("名称没有变化。");
            return;
        }

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            if (newName.Contains(invalid))
            {
                Toast("名称里不能包含 \\ / : * ? \" < > | 这些字符。");
                return;
            }
        }

        _busy = true;
        try
        {
            await Task.Run(() => InstanceService.Rename(_version, newName));
            _version = newName;
            Renamed?.Invoke(newName);
            Toast($"已重命名为「{newName}」");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "rename instance");
            Toast("重命名失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>引用实例把「删除」换成「断开引用」，并把说明改掉。</summary>
    private void RefreshDangerButton()
    {
        if (DangerButton is null || DangerHint is null) return;

        var reference = ExternalSourceService.IsReference(_version);

        DangerButton.Content = reference ? "断开引用" : "删除实例";
        DangerHint.Text = reference
            ? "断开后只移除本启动器里的引用实例，外部 .minecraft 里的文件不受影响。"
            : "删除后实例目录会被整体移除，且不可恢复。";
    }

    private void DeleteVersion_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_version)) return;

        // 引用实例：只能断开引用，原目录不动
        if (ExternalSourceService.IsReference(_version))
        {
            var owner2 = Window.GetWindow(this);
            var ok = MessageDialog.Show(owner2, "断开引用",
                $"「{ExternalSourceService.DisplayName(_version)}」是引用实例。\n\n" +
                "断开后只会移除本启动器里的影子实例，外部 .minecraft 里的文件不会动。",
                "断开引用");

            if (!ok) return;

            if (!ExternalSourceService.Disconnect(_version, out var reason))
            {
                Toast("断开失败：" + (reason ?? "未知错误"));
                return;
            }

            Toast($"已断开「{ExternalSourceService.DisplayName(_version)}」的引用");
            Deleted?.Invoke();
            return;
        }

        var owner = Window.GetWindow(this);
        var confirmed = MessageDialog.Show(owner, "删除实例",
            $"确定要删除「{_version}」吗？\n\n整个实例目录（含 mods、存档、日志）都会被删除，无法恢复。",
            "删除");

        if (!confirmed) return;

        try
        {
            InstanceService.Delete(_version);
            Toast($"已删除「{_version}」");
            Deleted?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "delete instance");
            Toast("删除失败：" + ex.Message);
        }
    }

    private void OpenVersionFolder_Click(object sender, RoutedEventArgs e)
        => OpenFolder(InstanceService.DirFor(_version));

    private void OpenModsFolder_Click(object sender, RoutedEventArgs e)
        => OpenFolder(InstanceService.ModsDirFor(_version));

    private void OpenSavesFolder_Click(object sender, RoutedEventArgs e)
        => OpenFolder(Path.Combine(InstanceService.GameDirFor(_version), "saves"));

    private void OpenScreenshotsFolder_Click(object sender, RoutedEventArgs e)
        => OpenFolder(Path.Combine(InstanceService.GameDirFor(_version), "screenshots"));

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_version)) return;
        (Window.GetWindow(this) as MainWindow)?.OpenLogViewer(_version);
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
        => OpenFolder(Path.Combine(InstanceService.GameDirFor(_version), "logs"));

    private void OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(_version)) return;

        var error = InstanceService.OpenFolder(path);
        if (error is not null) Toast("打开文件夹失败：" + error);
    }

    private void Toast(string message)
        => (Window.GetWindow(this) as MainWindow)?.ShowToast(message);
}
