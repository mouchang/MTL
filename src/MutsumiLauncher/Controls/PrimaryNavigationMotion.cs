using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MutsumiLauncher.Controls;

/// <summary>顶栏专属动效：各项原地显影，短下划线舒展；不使用侧栏的滑动高亮。</summary>
public static class PrimaryNavigationMotion
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(PrimaryNavigationMotion), new PropertyMetadata(false, Changed));
    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);
    private static void Changed(DependencyObject obj, DependencyPropertyChangedEventArgs e)
    {
        if (obj is not RadioButton button) return;
        if ((bool)e.NewValue)
        {
            button.Checked += Selected;
            button.Unchecked += Selected;
            button.Loaded += Loaded;
        }
        else
        {
            button.Checked -= Selected;
            button.Unchecked -= Selected;
            button.Loaded -= Loaded;
        }
    }
    private static void Loaded(object sender, RoutedEventArgs e) => Update((RadioButton)sender, false);
    private static void Selected(object sender, RoutedEventArgs e) => Update((RadioButton)sender, true);
    private static void Update(RadioButton button, bool animate)
    {
        button.ApplyTemplate();
        var selected = button.IsChecked == true;
        if (button.Template.FindName("SelectionSurface", button) is FrameworkElement surface)
            UiMotion.Fade(surface, selected ? 1 : 0, animate);
        if (button.Template.FindName("SelectionLine", button) is FrameworkElement line
            && line.RenderTransform is ScaleTransform scale)
        {
            if (scale.IsFrozen) line.RenderTransform = scale = scale.Clone();
            UiMotion.To(scale, ScaleTransform.ScaleXProperty, selected ? 1 : .35, animate);
        }
    }
}
