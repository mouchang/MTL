using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MutsumiLauncher.Services;

namespace MutsumiLauncher.Views;

public sealed class VersionRow : INotifyPropertyChanged
{
    private bool _isSelected;

    public required string Id { get; init; }

    /// <summary>界面显示用：引用实例标成「版本名（引用）」。</summary>
    public string Display => ExternalSourceService.DisplayName(Id);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class VersionPickerView : UserControl
{
    private bool _closing;

    public VersionPickerView()
    {
        InitializeComponent();
        Loaded += (_, _) => PlayOpen();
    }

    public event Action<string>? VersionChosen;

    public event Action? Closed;

    public void Configure(IReadOnlyList<string> versions, string? selected)
    {
        var active = string.IsNullOrWhiteSpace(selected) || !versions.Contains(selected)
            ? versions.FirstOrDefault()
            : selected;

        VersionList.ItemsSource = versions
            .Select(v => new VersionRow { Id = v, IsSelected = v == active })
            .ToList();

        EmptyHint.Visibility = versions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PlayOpen()
        => Controls.UiMotion.Show(Root, Slide, vertical: true);

    private void Close()
    {
        if (_closing) return;
        _closing = true;

        Controls.UiMotion.Hide(Root, Slide, () => Closed?.Invoke(), vertical: true);
    }

    private void Version_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VersionRow row }) return;

        var config = AppConfig.Current;
        config.SelectedVersion = row.Id;
        config.Save();

        VersionChosen?.Invoke(row.Id);
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Backdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // 只有点在卡片外（背景）才关闭
        if (e.OriginalSource is Grid) Close();
    }
}
