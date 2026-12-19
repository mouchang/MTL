using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace MutsumiLauncher.Controls;

/// <summary>普通按钮共用的轻压反馈，保留原有 RenderTransform，不改变布局或业务点击事件。</summary>
public static class ButtonInteraction
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(ButtonInteraction), new PropertyMetadata(false, Changed));
    private static readonly DependencyProperty ScaleProperty = DependencyProperty.RegisterAttached(
        "Scale", typeof(ScaleTransform), typeof(ButtonInteraction));
    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);
    private static void Changed(DependencyObject obj, DependencyPropertyChangedEventArgs e)
    {
        if (obj is not ButtonBase button) return;
        if ((bool)e.NewValue)
        {
            button.PreviewMouseLeftButtonDown += Press;
            button.PreviewMouseLeftButtonUp += Release;
            button.PreviewKeyDown += KeyPressed;
            button.PreviewKeyUp += KeyReleased;
            button.LostKeyboardFocus += Release;
            button.MouseLeave += Release;
            button.LostMouseCapture += Release;
            button.IsEnabledChanged += Disabled;
            button.Unloaded += Release;
        }
        else
        {
            button.PreviewMouseLeftButtonDown -= Press;
            button.PreviewMouseLeftButtonUp -= Release;
            button.PreviewKeyDown -= KeyPressed;
            button.PreviewKeyUp -= KeyReleased;
            button.LostKeyboardFocus -= Release;
            button.MouseLeave -= Release;
            button.LostMouseCapture -= Release;
            button.IsEnabledChanged -= Disabled;
            button.Unloaded -= Release;
            Animate(button, 1, false);
        }
    }
    private static void Press(object sender, MouseButtonEventArgs e) => Animate((ButtonBase)sender, .985);
    private static void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter && !e.IsRepeat) Animate((ButtonBase)sender, .985);
    }
    private static void KeyReleased(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter) Animate((ButtonBase)sender, 1);
    }
    private static void Release(object sender, RoutedEventArgs e) => Animate((ButtonBase)sender, 1);
    private static void Disabled(object sender, DependencyPropertyChangedEventArgs e) => Animate((ButtonBase)sender, 1, false);
    private static void Animate(ButtonBase button, double value, bool animate = true)
    {
        if (!UiMotion.Enabled || !button.IsEnabled) { value = 1; animate = false; }
        if (button.GetValue(ScaleProperty) is not ScaleTransform scale)
        {
            if (value == 1) return;
            scale = new ScaleTransform();
            var group = new TransformGroup();
            group.Children.Add(button.RenderTransform);
            group.Children.Add(scale);
            button.RenderTransform = group;
            button.RenderTransformOrigin = new Point(.5, .5);
            button.SetValue(ScaleProperty, scale);
        }
        UiMotion.To(scale, ScaleTransform.ScaleXProperty, value, animate && button.IsVisible, 100);
        UiMotion.To(scale, ScaleTransform.ScaleYProperty, value, animate && button.IsVisible, 100);
    }
}
