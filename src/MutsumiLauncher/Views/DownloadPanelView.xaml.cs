using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MutsumiLauncher.Services;

namespace MutsumiLauncher.Views;

public partial class DownloadPanelView : UserControl
{
    private Controls.UiRefreshQueue? _refresh;
    public DownloadPanelView()
    {
        InitializeComponent();
        TaskList.ItemsSource = DownloadCenter.Tasks;
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };

        timer.Tick += OnTick;
        Loaded += (_, _) => timer.Start();
        Unloaded += (_, _) => timer.Stop();

        Loaded += (_, _) =>
        {
            _refresh = new Controls.UiRefreshQueue(Dispatcher, UpdateSummary);
            DownloadCenter.Changed += OnChanged;
            DownloadCenter.Tasks.CollectionChanged += OnCollectionChanged;
            PlayOpen();
            UpdateSummary();
        };
        Unloaded += (_, _) =>
        {
            DownloadCenter.Changed -= OnChanged;
            DownloadCenter.Tasks.CollectionChanged -= OnCollectionChanged;
            _refresh?.Dispose();
            _refresh = null;
        };
    }

    public event Action? Closed;

    private void PlayOpen()
        => Controls.UiMotion.Show(Card, Slide);

    private void OnChanged() => _refresh?.Request();

    /// <summary>没有新事件时也要刷新：速度超过 3 秒没更新就会失效。</summary>
    private void OnTick(object? sender, EventArgs e)
    {
        DownloadCenter.SampleGlobalSpeed();
        UpdateSummary();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => _refresh?.Request();

    private void UpdateSummary()
    {
        var active = DownloadCenter.Tasks.Where(task => !task.IsDone).ToList();

        var percent = active.Count == 0 ? 0 : active.Average(task => task.Percent);

        // 只统计 3 秒内真的收到过字节的任务：整合包是一个文件接一个文件下，
        // 换文件时旧的 6.7 MB/s 会一直挂在面板上，看着像卡住了。
        // 行内速度文字同样清掉，否则单个任务会一直挂着旧数字
        foreach (var task in active.Where(task => !task.SpeedFresh && task.SpeedText.Length > 0))
            task.SpeedText = string.Empty;

        // 表头优先用全局采样速度（3 秒窗口，稳定）；没有采样时退回任务求和
        var speed = DownloadCenter.GlobalSpeedMb > 0.001
            ? DownloadCenter.GlobalSpeedMb
            : active.Where(task => task.SpeedFresh).Sum(task => task.SpeedMb);

        TotalPercentText.Text = $"{percent:0}%";
        SpeedText.Text = speed <= 0.001
            ? "—"
            : speed >= 1 ? $"{speed:0.0} MB/s" : $"{speed * 1024:0} KB/s";
        RemainingText.Text = active.Count.ToString();
    }

    private void CancelTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTask task }) DownloadCenter.Cancel(task);
    }

    private async void RetryTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTask task }) await DownloadCenter.RetryAsync(task);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Backdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender)) Close();
    }

    private void Close()
    {
        DownloadCenter.Changed -= OnChanged;
        DownloadCenter.Tasks.CollectionChanged -= OnCollectionChanged;
        Closed?.Invoke();
    }
}
