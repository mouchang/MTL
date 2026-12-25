using System.IO;
using System.Windows;
using MutsumiLauncher.Services;

namespace MutsumiLauncher.Views;

/// <summary>导出整合包时的进度弹窗；导出在后台线程执行，进度回到 UI 线程显示。</summary>
public partial class ExportProgressDialog : Window
{
    private readonly Func<IProgress<ModpackExporter.ExportProgress>, Task<string>> _export;
    private bool _running = true;

    public string? ExportedPath { get; private set; }
    public Exception? Failure { get; private set; }

    public ExportProgressDialog(string targetPath,
        Func<IProgress<ModpackExporter.ExportProgress>, Task<string>> export)
    {
        InitializeComponent();
        _export = export;
        FileText.Text = Path.GetFileName(targetPath);
        FileText.ToolTip = targetPath;

        Loaded += RunAsync;
        Closing += (_, e) => { if (_running) e.Cancel = true; };
    }

    private async void RunAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            var progress = new Progress<ModpackExporter.ExportProgress>(UpdateProgress);
            var path = await Task.Run(() => _export(progress));
            ExportedPath = path;
            _running = false;

            TitleText.Text = "导出完成";
            FileText.Text = $"已导出：{Path.GetFileName(path)}（{InstanceService.FormatSize(new FileInfo(path).Length)}）";
            FileText.ToolTip = path;
            ProgressBar.Value = 100;
            PercentText.Text = "100%";
            ProgressText.Text = "导出完成";
            DoneButton.Visibility = Visibility.Visible;
            DoneButton.Focus();
        }
        catch (Exception ex)
        {
            Failure = ex;
            _running = false;

            TitleText.Text = "导出失败";
            ProgressText.Text = "导出没有完成";
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
            DoneButton.Content = "关闭";
            DoneButton.Visibility = Visibility.Visible;
            DoneButton.Focus();
        }
    }

    private void UpdateProgress(ModpackExporter.ExportProgress value)
    {
        if (!_running) return;

        ProgressBar.Value = value.Percent;
        PercentText.Text = value.Percent + "%";
        ProgressText.Text = value.Message;
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        Close();
    }
}