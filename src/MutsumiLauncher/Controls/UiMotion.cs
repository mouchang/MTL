using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MutsumiLauncher.Controls;

/// <summary>统一的短动效。只替换当前属性的时钟，结束后提交值并释放时钟。</summary>
public static class UiMotion
{
    public const int SelectionMilliseconds = 220;
    public const int PageMilliseconds = 160;
    private static readonly ConditionalWeakTable<Animatable, Dictionary<DependencyProperty, long>> Versions = new();
    internal static bool LightweightEnabled => SystemParameters.ClientAreaAnimation;
    public static bool Enabled => LightweightEnabled
        && RenderOptions.ProcessRenderMode != System.Windows.Interop.RenderMode.SoftwareOnly
        && (RenderCapability.Tier >> 16) > 0;

    public static void To(Animatable target, DependencyProperty property, double value,
        bool animate = true, int milliseconds = SelectionMilliseconds, Action? completed = null, bool lightweight = false,
        EasingFunctionBase? easing = null)
    {
        var versions = Versions.GetOrCreateValue(target);
        var version = versions.GetValueOrDefault(property) + 1;
        versions[property] = version;
        var from = (double)target.GetValue(property);
        target.BeginAnimation(property, null);
        target.SetValue(property, value);
        if (!animate || !(lightweight ? LightweightEnabled : Enabled) || Math.Abs(from - value) < 0.001)
        {
            completed?.Invoke();
            return;
        }
        var animation = new DoubleAnimation(from, value, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = easing ?? new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        animation.Completed += (_, _) =>
        {
            if (versions.GetValueOrDefault(property) != version) return;
            target.BeginAnimation(property, null);
            target.SetValue(property, value);
            completed?.Invoke();
        };
        target.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// 带轻微「拉伸」的过渡：先朝目标拉长一点（幅度由调用方给），再回落到位。
    /// 用在选中墨条上，滑动时有连贯的运动感。
    /// </summary>
    public static void ToStretch(Animatable target, DependencyProperty property, double value, double stretch,
        int milliseconds, bool lightweight = false)
    {
        var versions = Versions.GetOrCreateValue(target);
        var version = versions.GetValueOrDefault(property) + 1;
        versions[property] = version;
        var from = (double)target.GetValue(property);
        target.BeginAnimation(property, null);
        target.SetValue(property, value);

        if (Math.Abs(from - value) < 0.001 || stretch <= 0.001
            || !(lightweight ? LightweightEnabled : Enabled)) return;

        var animation = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(milliseconds),
        };
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(from, KeyTime.FromPercent(0)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(value * (1 + stretch), KeyTime.FromPercent(0.5),
            new QuinticEase { EasingMode = EasingMode.EaseOut }));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(value, KeyTime.FromPercent(1),
            new CubicEase { EasingMode = EasingMode.EaseInOut }));
        animation.Completed += (_, _) =>
        {
            if (versions.GetValueOrDefault(property) != version) return;
            target.BeginAnimation(property, null);
            target.SetValue(property, value);
        };
        target.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    // UIElement 不是 Animatable；页面淡入与变换共享相同的取消/时钟回收语义。
    private static readonly ConditionalWeakTable<UIElement, FadeState> Fades = new();
    private sealed class FadeState { public long Version; }
    public static void Fade(UIElement element, double value, bool animate = true, int milliseconds = PageMilliseconds,
        Action? completed = null)
    {
        var state = Fades.GetOrCreateValue(element);
        var version = ++state.Version;
        var from = element.Opacity;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.SetValue(UIElement.OpacityProperty, value);
        if (!animate || !Enabled || !element.IsVisible || PresentationSource.FromVisual(element) is null
            || Math.Abs(from - value) < .001) { completed?.Invoke(); return; }
        var animation = new DoubleAnimation(from, value, TimeSpan.FromMilliseconds(milliseconds))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        animation.Completed += (_, _) =>
        {
            if (state.Version != version) return;
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.SetValue(UIElement.OpacityProperty, value);
            completed?.Invoke();
        };
        element.BeginAnimation(UIElement.OpacityProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    public static void Enter(FrameworkElement element, bool animate = true, double slideDistance = 6)
    {
        animate &= element.IsVisible && PresentationSource.FromVisual(element) is not null;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = animate && Enabled ? .65 : 1;
        Fade(element, 1, animate);
        if (element.RenderTransform is not TranslateTransform slide)
            element.RenderTransform = slide = new TranslateTransform();
        else if (slide.IsFrozen)
            element.RenderTransform = slide = slide.Clone();
        slide.BeginAnimation(TranslateTransform.XProperty, null);
        slide.X = 0;
        slide.BeginAnimation(TranslateTransform.YProperty, null);
        slide.Y = animate && Enabled ? slideDistance : 0;
        To(slide, TranslateTransform.YProperty, 0, animate, PageMilliseconds);
    }

    /// <summary>按导航方向横向进入：新页面从一侧轻滑入位。</summary>
    public static void EnterHorizontal(FrameworkElement element, bool animate = true, double fromX = 0)
    {
        animate &= element.IsVisible && PresentationSource.FromVisual(element) is not null;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = animate && Enabled ? .8 : 1;
        Fade(element, 1, animate, 240);

        if (element.RenderTransform is not TranslateTransform slide)
            element.RenderTransform = slide = new TranslateTransform();
        else if (slide.IsFrozen)
            element.RenderTransform = slide = slide.Clone();

        slide.BeginAnimation(TranslateTransform.XProperty, null);
        slide.BeginAnimation(TranslateTransform.YProperty, null);
        slide.X = animate && Enabled ? fromX : 0;
        slide.Y = 0;
        To(slide, TranslateTransform.XProperty, 0, animate, 240,
            easing: new QuinticEase { EasingMode = EasingMode.EaseOut });
    }

    public static void Show(FrameworkElement element, TranslateTransform slide, bool vertical = false)
    {
        element.Visibility = Visibility.Visible;
        var animate = element.IsVisible && PresentationSource.FromVisual(element) is not null;
        var property = vertical ? TranslateTransform.YProperty : TranslateTransform.XProperty;
        slide.BeginAnimation(property, null);
        slide.SetValue(property, Enabled ? 24d : 0d);
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = Enabled ? .65 : 1;
        To(slide, property, 0, animate, milliseconds: PageMilliseconds);
        Fade(element, 1);
    }

    public static void Hide(FrameworkElement element, TranslateTransform slide, Action completed,
        bool vertical = false, bool animate = true)
    {
        animate &= element.IsVisible && PresentationSource.FromVisual(element) is not null;
        To(slide, vertical ? TranslateTransform.YProperty : TranslateTransform.XProperty, 24, animate, PageMilliseconds);
        Fade(element, 0, animate, completed: completed);
    }
}