using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace MutsumiLauncher.Services;

/// <summary>有限的内置底图缓存。模糊只在小位图生成时计算一次，不参与页面逐帧渲染。</summary>
internal static class BackdropService
{
    private static readonly Dictionary<(bool Dark, bool Blurred), BitmapSource> Cache = [];

    internal static BitmapSource Get(bool dark, bool blurred = false)
    {
        if (Cache.TryGetValue((dark, blurred), out var cached)) return cached;
        if (!blurred)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 1280;
            image.UriSource = new Uri("pack://application:,,,/MutsumiLauncher;component/Assets/" +
                (dark ? "background-dark.jpg" : "background.jpg"));
            image.EndInit();
            image.Freeze();
            return Cache[(dark, false)] = image;
        }
        const int width = 480;
        var source = Get(dark);
        var height = Math.Max(1, (int)Math.Round(width * source.Height / source.Width));
        var visual = new DrawingVisual { Effect = new BlurEffect { Radius = 16, RenderingBias = RenderingBias.Performance } };
        using (var context = visual.RenderOpen())
            context.DrawImage(source, new Rect(-16, -16, width + 32, height + 32));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return Cache[(dark, true)] = bitmap;
    }
}
