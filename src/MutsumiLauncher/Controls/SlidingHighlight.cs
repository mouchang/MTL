using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Runtime.CompilerServices;

namespace MutsumiLauncher.Controls;

/// <summary>
/// 一块跟随选中项的「滑动高亮」。
///
/// 位置和尺寸都从目标控件实际布局里量（TransformToAncestor + ActualWidth/Height），
/// 所以顶栏那种不等宽的页签、下载页那种 52/38 混排的侧栏都能用同一个实现。
/// </summary>
public static class SlidingHighlight
{
    private sealed class Request { public long Version; }
    private static readonly ConditionalWeakTable<Border, Request> Requests = new();
    /// <summary>把高亮块移到目标控件的位置，并让它和目标同高同宽。</summary>
    public static void Move(Border indicator, FrameworkElement target, FrameworkElement container,
        bool animate, double heightInset = 0, bool allowRetry = true, bool lightweight = false,
        int milliseconds = 0, EasingFunctionBase? easing = null, double stretch = 0)
    {
        var request = Requests.GetOrCreateValue(indicator);
        var version = ++request.Version;
        if (!target.IsArrangeValid || target.ActualWidth <= 0)
        {
            // 布局还没完成：等一轮再放（只重试一次，避免无效目标导致死循环）
            if (!allowRetry) return;

            container.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (request.Version == version && target.ActualWidth > 0)
                    Move(indicator, target, container, animate, heightInset, allowRetry: false, lightweight: lightweight,
                        milliseconds: milliseconds, easing: easing, stretch: stretch);
            }), System.Windows.Threading.DispatcherPriority.Loaded);

            return;
        }

        if (VisualTreeHelper.GetParent(target) is not Visual parent || !container.IsAncestorOf(target)) return;
        // 使用布局位置，避免把按钮点击时的微缩放算进选中块的位置。
        var offset = (Point)VisualTreeHelper.GetOffset(target);
        if (parent != container) offset = parent.TransformToAncestor(container).Transform(offset);

        var width = target.ActualWidth;
        var height = Math.Max(8, target.ActualHeight - heightInset);
        var (scale, translate) = GetTransforms(indicator);
        var transition = animate && (lightweight ? UiMotion.LightweightEnabled : UiMotion.Enabled)
            && indicator.IsVisible && indicator.Opacity > .01
            && indicator.Width > 0 && indicator.Height > 0;
        // 以当前显示尺寸为起点，重新设置目标布局尺寸后用缩放补偿，再过渡到 1。
        // 快速切换也能接续上一次的中间帧，不会先跳到上一项的最终宽高。
        var startScaleX = transition ? indicator.Width * scale.ScaleX / width : 1;
        var startScaleY = transition ? indicator.Height * scale.ScaleY / height : 1;
        indicator.Width = width;
        indicator.Height = height;
        UiMotion.To(scale, ScaleTransform.ScaleXProperty, startScaleX, animate: false);
        UiMotion.To(scale, ScaleTransform.ScaleYProperty, startScaleY, animate: false);
        var duration = milliseconds > 0 ? milliseconds : UiMotion.SelectionMilliseconds;
        if (transition && stretch > 0.001)
            UiMotion.ToStretch(scale, ScaleTransform.ScaleXProperty, 1, stretch, duration, lightweight: lightweight);
        else
            UiMotion.To(scale, ScaleTransform.ScaleXProperty, 1, transition, duration, lightweight: lightweight, easing: easing);
        UiMotion.To(scale, ScaleTransform.ScaleYProperty, 1, transition, duration, lightweight: lightweight, easing: easing);
        UiMotion.To(translate, TranslateTransform.XProperty, offset.X, transition, duration, lightweight: lightweight, easing: easing);
        UiMotion.To(translate, TranslateTransform.YProperty, offset.Y + heightInset / 2, transition, duration, lightweight: lightweight, easing: easing);

        if (indicator.Opacity < 0.99) indicator.Opacity = 1;

        // 首次摆放时控件可能还没完成布局，量到的宽度偏小：等这一轮布局结束再校一次
        if (allowRetry && !animate)
        {
            container.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (request.Version == version && target.ActualWidth > 0)
                    Move(indicator, target, container, false, heightInset, allowRetry: false);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private static (ScaleTransform Scale, TranslateTransform Translate) GetTransforms(Border indicator)
    {
        if (indicator.RenderTransform is TransformGroup group && !group.IsFrozen
            && group.Children is [ScaleTransform scale, TranslateTransform translate]
            && !scale.IsFrozen && !translate.IsFrozen)
            return (scale, translate);

        var size = new ScaleTransform();
        var position = (indicator.RenderTransform as TranslateTransform)?.CloneCurrentValue() ?? new TranslateTransform();
        indicator.RenderTransform = new TransformGroup { Children = { size, position } };
        return (size, position);
    }
}