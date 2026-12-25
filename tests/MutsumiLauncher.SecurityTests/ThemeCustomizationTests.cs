using MutsumiLauncher.Services;

internal static class ThemeCustomizationTests
{
    internal static void Run(Action<string, Action> check)
    {
        check("自定义主题包含新界面的 SurfaceSunken 颜色", () =>
        {
            if (!ThemeService.EditableKeys.Contains("SurfaceSunken")) throw new InvalidOperationException("自定义列表里没有 SurfaceSunken。");
            if (ThemeService.KeyLabel("SurfaceSunken") == "SurfaceSunken") throw new InvalidOperationException("SurfaceSunken 没有中文名。");
            if (ThemeService.CustomColorText("SurfaceSunken").Length != 9) throw new InvalidOperationException("SurfaceSunken 没有默认色值。");
        });
    }
}