using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MutsumiLauncher.Controls;

/// <summary>让顶栏按钮共用一块选中高亮；按键和鼠标走同一条选中事件。</summary>
public static class PrimaryNavigationMotion
{
    /// <summary>顶部导航选中态的滑动时长（比侧栏普通切换稍长，给「弹簧」留出回稳的时间）。</summary>
    public const int SelectionMilliseconds = 360;

    public static readonly DependencyProperty IndicatorProperty = DependencyProperty.RegisterAttached(
        "Indicator", typeof(Border), typeof(PrimaryNavigationMotion), new PropertyMetadata(null, Changed));
    public static Border? GetIndicator(DependencyObject obj) => (Border?)obj.GetValue(IndicatorProperty);
    public static void SetIndicator(DependencyObject obj, Border? value) => obj.SetValue(IndicatorProperty, value);

    private static void Changed(DependencyObject obj, DependencyPropertyChangedEventArgs e)
    {
        if (obj is not Panel tabs) return;
        if (e.OldValue is Border)
        {
            tabs.RemoveHandler(RadioButton.CheckedEvent, new RoutedEventHandler(Selected));
            tabs.Loaded -= Loaded;
            tabs.SizeChanged -= SizeChanged;
        }
        if (e.NewValue is Border)
        {
            tabs.AddHandler(RadioButton.CheckedEvent, new RoutedEventHandler(Selected));
            tabs.Loaded += Loaded;
            tabs.SizeChanged += SizeChanged;
            if (tabs.IsLoaded) Sync(tabs);
        }
    }

    private static void Loaded(object sender, RoutedEventArgs e) => Sync((Panel)sender);
    private static void SizeChanged(object sender, SizeChangedEventArgs e) => Sync((Panel)sender);

    private static void Sync(Panel tabs)
    {
        var selected = tabs.Children.OfType<RadioButton>().FirstOrDefault(button => button.IsChecked == true);
        if (selected is not null) Move(tabs, selected, animate: false);
    }

    private static void Selected(object sender, RoutedEventArgs e)
    {
        var tabs = (Panel)sender;
        if (e.OriginalSource is not RadioButton button || !tabs.Children.Contains(button)) return;

        Move(tabs, button, tabs.IsLoaded);

        // 选中的文字不是瞬间换色：轻轻「显影」一下，避免颜色跳变的突兀感
        if (!tabs.IsLoaded) return;
        button.BeginAnimation(UIElement.OpacityProperty, null);
        button.Opacity = .55;
        UiMotion.Fade(button, 1, true, 180);
    }

    private static void Move(Panel tabs, RadioButton button, bool animate)
    {
        if (GetIndicator(tabs) is not { } indicator
            || VisualTreeHelper.GetParent(indicator) is not FrameworkElement host
            || !host.IsAncestorOf(button)) return;

        // 滑得越远，墨条拉得越长一点，滑到位再收回来（拉伸 6%~22%）
        double distance = 0;
        if (indicator.RenderTransform is TransformGroup { Children: [_, TranslateTransform translate] })
        {
            var targetX = button.TransformToAncestor(host).Transform(new Point(0, 0)).X;
            distance = Math.Abs(targetX - translate.X);
        }

        var stretch = distance <= 4 ? 0 : Math.Min(0.22, 0.06 + distance / 900);

        SlidingHighlight.Move(indicator, button, host, animate, lightweight: true,
            milliseconds: SelectionMilliseconds,
            easing: new QuinticEase { EasingMode = EasingMode.EaseOut },
            stretch: stretch);
    }
}