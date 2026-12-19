using System.Diagnostics;
using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>
/// 严格验证 URI 后使用 ShellExecute；不把外部内容交给命令解释器。
/// </summary>
public static class UrlLauncher
{
    public static string? Open(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "链接为空";

        try
        {
            Process.Start(CreateStartInfo(url))?.Dispose();
            AppLog.Info($"open url via ShellExecute: {url}");
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "open url via ShellExecute");
            return ex.Message;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Any(c => char.IsControl(c) || c is '"' or '<' or '>')
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != "minecraft")
            || string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("不是有效的网页或 Minecraft 链接。");
        return new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true };
    }
}
