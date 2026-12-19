using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace MutsumiLauncher.Services;

/// <summary>所有启动器日志共用；不读取配置，避免配置初始化/错误日志递归。</summary>
public static class LogRedactor
{
    private static readonly ConcurrentDictionary<string, byte> Secrets = new(StringComparer.Ordinal);
    private static readonly Regex NamedSecret = new(
        "(?i)([\"']?(?:access[_-]?token|refresh[_-]?token|auth[_-]?access[_-]?token|modrinthToken|identityToken|RpsTicket|client_secret|device_code|user_code|password|api[_-]?key|token)[\"']?\\s*(?:[:=]\\s*|\\s+))(?:\"[^\"]*\"|'[^']*'|[^\\s&,;\\]\"'}]+)",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));
    private static readonly Regex Authorization = new(
        @"(?i)(\b(?:Bearer|Basic)\s+)[A-Za-z0-9._~+/=-]+", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));
    private static readonly Regex Jwt = new(
        @"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));
    private static readonly Regex UrlCredentials = new(
        @"(https?://)[^\s/@:]+:[^\s/@]+@", RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));

    public static void Register(string? secret)
    {
        if (!string.IsNullOrWhiteSpace(secret) && secret.Length >= 4) Secrets.TryAdd(secret, 0);
    }

    public static string Redact(string text)
    {
        try
        {
            foreach (var secret in Secrets.Keys.OrderByDescending(s => s.Length))
            {
                text = text.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
                text = text.Replace(Uri.EscapeDataString(secret), "[REDACTED]", StringComparison.OrdinalIgnoreCase);
            }
            text = NamedSecret.Replace(text, "$1[REDACTED]");
            text = Authorization.Replace(text, "$1[REDACTED]");
            text = Jwt.Replace(text, "[REDACTED]");
            return UrlCredentials.Replace(text, "$1[REDACTED]@");
        }
        catch (RegexMatchTimeoutException)
        {
            return "[日志内容过长，已省略以避免泄露凭据]";
        }
    }
}
