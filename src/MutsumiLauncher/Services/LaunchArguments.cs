using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MutsumiLauncher.Services;

/// <summary>纯参数构建：不读取账号/全局路径，不启动进程；替换值不再次解释为占位符。</summary>
internal static class LaunchArguments
{
    internal static List<string> Build(VersionDetail detail, string id, string gameDir, string nativesDir, string classpath,
        string assetsDir, string playerName, string uuid, string accessToken, bool isMicrosoft, string xuid, int memoryMb, string librariesDir)
    {
        if (string.IsNullOrWhiteSpace(detail.MainClass)) throw new InvalidDataException("版本缺少启动主类。");
        if (string.IsNullOrWhiteSpace(uuid)) uuid = OfflineUuid(playerName);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_player_name"] = playerName, ["version_name"] = id, ["game_directory"] = gameDir,
            ["assets_root"] = assetsDir, ["game_assets"] = Path.Combine(assetsDir, "virtual", "legacy"),
            ["assets_index_name"] = detail.AssetIndex?.Id ?? detail.Assets, ["auth_uuid"] = uuid,
            ["auth_access_token"] = string.IsNullOrWhiteSpace(accessToken) ? "0" : accessToken,
            ["auth_session"] = "0", ["user_type"] = isMicrosoft ? "msa" : "legacy",
            ["version_type"] = string.IsNullOrEmpty(detail.Type) ? "release" : detail.Type,
            ["natives_directory"] = nativesDir, ["library_directory"] = librariesDir,
            ["classpath"] = classpath, ["classpath_separator"] = ";", ["launcher_name"] = "MutsumiLauncher",
            ["launcher_version"] = AppInfo.Version, ["clientid"] = "0", ["auth_xuid"] = string.IsNullOrWhiteSpace(xuid) ? "0" : xuid,
        };
        string Substitute(string value) => Regex.Replace(value, @"\$\{([^}]+)\}", match => values.TryGetValue(match.Groups[1].Value, out var replacement) ? replacement : match.Value);
        var result = new List<string> { $"-Djava.library.path={nativesDir}", "-Dfile.encoding=UTF-8" };
        if (memoryMb > 0) result.Add($"-Xmx{memoryMb}M");
        result.Add($"-Djava.io.tmpdir={Path.Combine(gameDir, "temp")}");
        var args = detail.Arguments;
        if (args is { } container && container.ValueKind != JsonValueKind.Object) throw new InvalidDataException("启动参数必须是对象。");
        var skipClasspath = false;
        foreach (var raw in ReadGroup(args, "jvm"))
        {
            if (skipClasspath) { skipClasspath = false; continue; }
            if (raw is "-cp" or "-classpath" or "--class-path") { skipClasspath = true; continue; }
            if (raw.StartsWith("--class-path=", StringComparison.Ordinal)) continue;
            result.Add(Substitute(raw));
        }
        if (skipClasspath) throw new InvalidDataException("JVM classpath 参数缺少值。");
        result.Add("-cp"); result.Add(classpath); result.Add(detail.MainClass);
        if (args is { } modern && modern.TryGetProperty("game", out _)) result.AddRange(ReadGroup(args, "game").Select(Substitute));
        else if (!string.IsNullOrWhiteSpace(detail.MinecraftArguments)) result.AddRange(TokenizeLegacy(detail.MinecraftArguments).Select(Substitute));
        return result;
    }
    private static IEnumerable<string> ReadGroup(JsonElement? container, string name)
    {
        if (container is not { } value || !value.TryGetProperty(name, out var array)) yield break;
        if (array.ValueKind != JsonValueKind.Array) throw new InvalidDataException("启动参数组必须是数组。");
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String) { yield return item.GetString()!; continue; }
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("启动参数条目类型无效。");
            if (!Allowed(item)) continue;
            if (!item.TryGetProperty("value", out var argument)) throw new InvalidDataException("启动参数缺少值。");
            if (argument.ValueKind == JsonValueKind.String) { yield return argument.GetString()!; continue; }
            if (argument.ValueKind != JsonValueKind.Array) throw new InvalidDataException("启动参数值类型无效。");
            foreach (var entry in argument.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String) throw new InvalidDataException("启动参数值必须是文本。");
                yield return entry.GetString()!;
            }
        }
    }
    private static bool Allowed(JsonElement item)
    {
        if (!item.TryGetProperty("rules", out var rules)) return true;
        if (rules.ValueKind != JsonValueKind.Array) throw new InvalidDataException("参数规则必须是数组。");
        var allowed = false;
        foreach (var rule in rules.EnumerateArray())
        {
            if (rule.ValueKind != JsonValueKind.Object) throw new InvalidDataException("参数规则必须是对象。");
            if (rule.TryGetProperty("features", out _)) continue; // 尚未声明 demo/分辨率等启动器特性。
            if (rule.TryGetProperty("os", out var os))
            {
                if (os.TryGetProperty("name", out var name) && name.GetString() != "windows") continue;
                if (os.TryGetProperty("arch", out var arch) && arch.GetString() is not ("x86_64" or "amd64")) continue;
            }
            allowed = !rule.TryGetProperty("action", out var action) || action.GetString() == "allow";
        }
        return allowed;
    }
    private static IEnumerable<string> TokenizeLegacy(string value)
    {
        var buffer = new StringBuilder(); var quoted = false; var hasValue = false;
        foreach (var ch in value)
        {
            if (ch == '"') { quoted = !quoted; hasValue = true; }
            else if (char.IsWhiteSpace(ch) && !quoted)
            { if (hasValue) { yield return buffer.ToString(); buffer.Clear(); hasValue = false; } }
            else { buffer.Append(ch); hasValue = true; }
        }
        if (quoted) throw new InvalidDataException("旧式启动参数引号未闭合。");
        if (hasValue) yield return buffer.ToString();
    }
    private static string OfflineUuid(string name)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30); hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
