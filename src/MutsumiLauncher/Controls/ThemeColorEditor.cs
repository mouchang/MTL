using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MutsumiLauncher.Services;

namespace MutsumiLauncher.Controls;

/// <summary>主题颜色编辑器，负责分组、校验、预览与单项恢复；设置页只管理主题模式。</summary>
public sealed class ThemeColorEditor : StackPanel
{
    public void RefreshColors()
    {
        Children.Clear();
        string[] order = ["文字", "主色", "表面与背景", "描边与分隔", "状态色", "阴影"];
        var groups = ThemeService.EditableKeys.GroupBy(ThemeService.KeyGroup).ToDictionary(group => group.Key, group => group.ToList());
        foreach (var name in order.Concat(groups.Keys.Where(key => !order.Contains(key))))
        {
            if (!groups.TryGetValue(name, out var keys) || keys.Count == 0) continue;
            var heading = new TextBlock { Text = name, FontSize = 12, Margin = new(2, 10, 0, 6) };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "InkMute");
            Children.Add(heading);
            var wrap = new WrapPanel { Margin = new(0, 0, 0, 2) };
            foreach (var key in keys) wrap.Children.Add(BuildCard(key));
            Children.Add(wrap);
        }
    }

    internal static bool IsValidHex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var value = text.Trim();
        if (value.StartsWith('#')) value = value[1..];
        return value.Length is 6 or 8 && value.All(Uri.IsHexDigit);
    }

    private UIElement BuildCard(string key)
    {
        var swatch = new Border { Width = 18, Height = 18, CornerRadius = new(5),
            Background = new SolidColorBrush(ThemeService.ParseColor(ThemeService.CustomColorText(key))),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = ThemeService.KeyLabel(key), VerticalAlignment = VerticalAlignment.Center,
            Margin = new(8, 0, 8, 0), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
        var box = new TextBox { Text = ThemeService.CustomColorText(key), Width = 96, Height = 24, FontSize = 11,
            VerticalContentAlignment = VerticalAlignment.Center, Style = (Style)FindResource("MtlTextBox"), ToolTip = "输入 #AARRGGBB 或 #RRGGBB" };
        var reset = new Button { Content = "↺", Width = 24, Height = 24, Margin = new(6, 0, 0, 0), FontSize = 12,
            Style = (Style)FindResource("SecondaryButton"), ToolTip = "恢复这一项",
            Visibility = ThemeService.IsCustomized(key) ? Visibility.Visible : Visibility.Collapsed };
        var loading = false;
        box.TextChanged += (_, _) =>
        {
            if (loading || !IsValidHex(box.Text)) return;
            ThemeService.SetCustomColor(key, box.Text);
            swatch.Background = new SolidColorBrush(ThemeService.ParseColor(box.Text));
            reset.Visibility = Visibility.Visible;
        };
        reset.Click += (_, _) =>
        {
            ThemeService.SetCustomColor(key, null);
            loading = true;
            try { box.Text = ThemeService.CustomColorText(key); }
            finally { loading = false; }
            swatch.Background = new SolidColorBrush(ThemeService.ParseColor(box.Text));
            reset.Visibility = Visibility.Collapsed;
        };
        var row = new Grid();
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            row.ColumnDefinitions.Add(new() { Width = width });
        UIElement[] controls = [swatch, label, box, reset];
        for (var i = 0; i < controls.Length; i++) { Grid.SetColumn(controls[i], i); row.Children.Add(controls[i]); }
        var card = new Border { Width = 258, Padding = new(8, 5, 8, 5), Margin = new(0, 0, 8, 8), CornerRadius = new(10),
            BorderThickness = new(1), Child = row };
        card.SetResourceReference(Border.BackgroundProperty, "HoverWash");
        card.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
        return card;
    }
}
