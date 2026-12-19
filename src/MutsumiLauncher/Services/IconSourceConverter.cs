using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace MutsumiLauncher.Services;

/// <summary>
/// 把图标路径转成按显示尺寸解码的图片。
///
/// 直接绑路径的话，WPF 会把原图（常是 512×512 甚至更大）整张解出来再缩到 40×40，
/// 列表里几十个图标就白吃几十 MB 内存、解码也慢。这里按 96px 解码，最多缓存 256 张。
/// </summary>
public sealed class IconSourceConverter : IValueConverter
{
    private const int DecodeWidth = 96;
    private const int Capacity = 256;
    private static readonly Dictionary<string, BitmapImage> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> Order = new();
    private static readonly object Sync = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path)) return null;

        lock (Sync)
        {
            if (Cache.TryGetValue(path, out var cached)) return cached;
            var image = new BitmapImage();

            try
            {
                image.BeginInit();
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.DecodePixelWidth = DecodeWidth;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                image.EndInit();
                image.Freeze();
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "icon decode " + Path.GetFileName(path));
                return null;
            }

            while (Cache.Count >= Capacity && Order.TryDequeue(out var oldest)) Cache.Remove(oldest);
            Cache[path] = image;
            Order.Enqueue(path);
            return image;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
