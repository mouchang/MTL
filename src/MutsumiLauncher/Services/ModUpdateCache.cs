using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MutsumiLauncher.Services;

/// <summary>
/// 检查更新结果的持久化缓存。
///
/// 之前没存：每次刷新列表（刷新按钮、切页、重开实例）都会把 Update 丢掉，
/// 于是「可更新」徽标消失、还得重新检查一遍。参考 PCL-CE：它把每个文件的
/// ProjectVersion / UpdateFile 一起写进 JSON 缓存的，
/// 这里按同样的思路做，但只存「可更新」这一条结果。
/// </summary>
public static class ModUpdateCache
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>缓存的更新信息。</summary>
    public sealed record Entry(
        string VersionId,
        string Name,
        string VersionNumber,
        DateTimeOffset DatePublished,
        string? DownloadUrl,
        string FileName,
        long Size,
        string? Sha1,
        string VersionType = "release",
        IReadOnlyList<string>? AlternateUrls = null)
    {
        internal static Entry? Capture(ModrinthVersion version, IEnumerable<string> alternateUrls)
        {
            var file = version.Files.FirstOrDefault(file => file.Primary) ?? version.Files.FirstOrDefault();
            if (file is null || string.IsNullOrWhiteSpace(file.Url)) return null;
            // 没有哈希时不能信任备用源；旧版缓存不含新增字段，仍按 release / 无备用源读取。
            var urls = string.IsNullOrWhiteSpace(file.Hashes?.Sha1) ? [] : alternateUrls
                .Where(url => !string.IsNullOrWhiteSpace(url)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return new(version.Id, version.Name, version.VersionNumber, version.DatePublished,
                file.Url, file.Filename, file.Size, file.Hashes?.Sha1, version.VersionType, urls);
        }

        internal ModrinthVersion Restore() => new()
        {
            Id = VersionId, Name = Name, VersionNumber = VersionNumber, VersionType = VersionType,
            DatePublished = DatePublished,
            Files = [new() { Url = DownloadUrl ?? string.Empty, Filename = FileName, Primary = true,
                Size = Size, Hashes = new() { Sha1 = Sha1 } }],
        };
    }

    private static string FileFor(string version) => Path.Combine(
        AppPaths.CacheDir, "updates", SafeName(version) + ".json");

    /// <summary>读取某个实例的缓存；文件损坏或不存在都返回空表。</summary>
    public static Dictionary<string, Entry> Load(string version)
    {
        lock (Sync) return LoadCore(version);
    }

    private static Dictionary<string, Entry> LoadCore(string version)
    {
        var result = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var path = FileFor(version);
            if (!File.Exists(path)) return result;

            var text = File.ReadAllText(path);
            var map = JsonSerializer.Deserialize<Dictionary<string, Entry>>(text, JsonOptions);

            if (map is null) return result;

            foreach (var (key, entry) in map) result[key] = entry;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "load update cache");
        }

        return result;
    }

    public static void Save(string version, Dictionary<string, Entry> entries)
    {
        lock (Sync) SaveCore(version, entries);
    }

    private static void SaveCore(string version, Dictionary<string, Entry> entries)
    {
        try
        {
            var path = FileFor(version);
            AtomicFile.WriteText(path, JsonSerializer.Serialize(entries, JsonOptions));
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "save update cache");
        }
    }

    internal static void Remove(string version, string fileName)
    {
        if (string.IsNullOrWhiteSpace(version)) return;
        lock (Sync)
        {
            var cached = LoadCore(version);
            if (cached.Remove(KeyOf(fileName))) SaveCore(version, cached);
        }
    }

    /// <summary>
    /// 缓存键用文件名。不能用「文件名 + 大小」——列表改成异步补大小时，
    /// 渲染那一刻还拿不到 size，键对不上就还原不了。
    /// 同一个 mods 目录里文件名本来就唯一。
    /// </summary>
    public static string KeyOf(string fileName) => fileName.ToLowerInvariant();

    private static string SafeName(string text)
    {
        foreach (var ch in Path.GetInvalidFileNameChars())
            text = text.Replace(ch, '_');

        return text;
    }
}
