using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace MutsumiLauncher.Controls;

/// <summary>滚动条悬停/拖动反馈，不保留模板 Storyboard 时钟。</summary>
public static class ThumbInteraction
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(ThumbInteraction), new PropertyMetadata(false, Changed));
    public static readonly DependencyProperty HorizontalProperty = DependencyProperty.RegisterAttached(
        "Horizontal", typeof(bool), typeof(ThumbInteraction), new PropertyMetadata(false));
    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);
    public static bool GetHorizontal(DependencyObject obj) => (bool)obj.GetValue(HorizontalProperty);
    public static void SetHorizontal(DependencyObject obj, bool value) => obj.SetValue(HorizontalProperty, value);

    private static void Changed(DependencyObject obj, DependencyPropertyChangedEventArgs e)
    {
        if (obj is not Thumb thumb) return;
        if ((bool)e.NewValue)
        {
            thumb.MouseEnter += Update;
            thumb.MouseLeave += Update;
            thumb.DragStarted += Update;
            thumb.DragCompleted += Update;
            thumb.Unloaded += Reset;
        }
        else
        {
            thumb.MouseEnter -= Update;
            thumb.MouseLeave -= Update;
            thumb.DragStarted -= Update;
            thumb.DragCompleted -= Update;
            thumb.Unloaded -= Reset;
            Apply(thumb, false);
        }
    }

    private static void Update(object sender, RoutedEventArgs e) => Apply((Thumb)sender, true);
    private static void Reset(object sender, RoutedEventArgs e) => Apply((Thumb)sender, false);
    private static void Apply(Thumb thumb, bool animate)
    {
        if (thumb.Template?.FindName("ThumbBorder", thumb) is not FrameworkElement border) return;
        if (border.RenderTransform is not ScaleTransform scale) border.RenderTransform = scale = new ScaleTransform();
        else if (scale.IsFrozen) border.RenderTransform = scale = scale.Clone();
        var amount = !animate ? 1 : thumb.IsDragging ? 1.7 : thumb.IsMouseOver ? 1.35 : 1;
        UiMotion.To(scale, GetHorizontal(thumb) ? ScaleTransform.ScaleYProperty : ScaleTransform.ScaleXProperty,
            amount, animate && thumb.IsVisible);
    }
}
