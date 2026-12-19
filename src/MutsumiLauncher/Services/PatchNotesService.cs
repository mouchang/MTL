using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace MutsumiLauncher.Services;

/// <summary>一条 Minecraft: Java Edition 官方更新公告（Mojang 启动器内容接口 v2）。</summary>
public sealed record PatchNoteEntry(string Id, string Title, string Version, string Type, string Date,
    string ShortText, string ContentPath)
{
    public bool IsRelease => string.Equals(Type, "release", StringComparison.OrdinalIgnoreCase);

    public override string ToString() => $"{Version} · {(IsRelease ? "正式版" : "快照")}";
}

/// <summary>
/// 官方更新公告数据：<c>https://launchercontent.mojang.com/v2/javaPatchNotes.json</c> 给目录，
/// <c>v2/javaPatchNotes/&lt;id&gt;.json</c> 给该版本的 HTML 正文。列表 433 条（含快照），正文按需加载。
/// </summary>
public static class PatchNotesService
{
    private const string Root = "https://launchercontent.mojang.com/v2/";
    private const string IndexUrl = Root + "javaPatchNotes.json";

    private static readonly HttpClient Http = HttpUtil.Create(TimeSpan.FromSeconds(30));
    private static readonly SemaphoreSlim IndexGate = new(1, 1);
    private static readonly Dictionary<string, string> Bodies = new(StringComparer.Ordinal);
    private static IReadOnlyList<PatchNoteEntry>? _index;

    // 公告目录 / 正文 / Wiki 摘录都落到 data/cache/patch-notes，下次启动先用本地缓存显示。
    private static string CacheDir => Path.Combine(AppPaths.CacheDir, "patch-notes");
    private static string IndexCacheFile => Path.Combine(CacheDir, "index.json");

    private static string BodyCacheFile(PatchNoteEntry entry)
        => Path.Combine(CacheDir, "bodies", Uri.EscapeDataString(entry.Id) + ".html");

    private static string WikiCacheFile(PatchNoteEntry entry)
        => Path.Combine(CacheDir, "wiki", Uri.EscapeDataString(entry.Id) + ".txt");

    /// <summary>读取上次缓存的公告目录；没有缓存时返回 null。</summary>
    public static IReadOnlyList<PatchNoteEntry>? TryGetCachedIndex()
    {
        if (_index is { } memory) return memory;

        var text = ReadCache(IndexCacheFile);
        if (string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            var entries = ParseIndex(text);
            if (entries.Count == 0) return null;
            _index = entries;
            return entries;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "parse cached patch notes index");
            return null;
        }
    }

    /// <summary>从官方拉最新的公告目录，成功后写回本地缓存。</summary>
    public static async Task<IReadOnlyList<PatchNoteEntry>> FetchIndexAsync(CancellationToken token = default)
    {
        await IndexGate.WaitAsync(token);
        try
        {
            var text = await Http.GetStringAsync(IndexUrl, token);
            var entries = ParseIndex(text);
            if (entries.Count == 0) throw new InvalidDataException("官方更新公告目录为空。");
            _index = entries;
            WriteCache(IndexCacheFile, text);
            return entries;
        }
        finally
        {
            IndexGate.Release();
        }
    }

    public static async Task<IReadOnlyList<PatchNoteEntry>> GetIndexAsync(CancellationToken token = default)
        => TryGetCachedIndex() ?? await FetchIndexAsync(token);

    public static async Task<string> GetBodyAsync(PatchNoteEntry entry, CancellationToken token = default)
    {
        if (Bodies.TryGetValue(entry.ContentPath, out var cached)) return cached;

        var disk = ReadCache(BodyCacheFile(entry));
        if (disk is not null)
        {
            Bodies[entry.ContentPath] = disk;
            return disk;
        }

        var url = Root + entry.ContentPath.TrimStart('/');
        var text = await Http.GetStringAsync(url, token);
        var body = ParseBody(text);
        Bodies[entry.ContentPath] = body;
        WriteCache(BodyCacheFile(entry), body);
        return body;
    }

    private static string? ReadCache(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "read patch notes cache");
            return null;
        }
    }

    private static void WriteCache(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "write patch notes cache");
        }
    }

    private const string WikiApi = "https://zh.minecraft.wiki/api.php";
    private static readonly HttpClient WikiHttp = HttpUtil.Create(TimeSpan.FromSeconds(20));
    private static readonly Dictionary<string, string?> WikiCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 中文 Minecraft Wiki 该版本的翻译（MediaWiki TextExtracts 纯文本）；页面不存在时返回 null。
    /// 注意：zh.minecraft.wiki 的 Cloudflare 会打回浏览器式 UA（403）；带产品名的 HttpUtil.DefaultUserAgent 可正常访问。
    /// </summary>
    public static async Task<string?> GetWikiExtractAsync(PatchNoteEntry entry, CancellationToken token = default)
    {
        if (WikiCache.TryGetValue(entry.Version, out var cached)) return cached;

        var title = "Java版" + entry.Version;
        var url = WikiApi
                  + "?action=query&prop=extracts&explaintext=1&redirects=1&format=json&formatversion=2&titles="
                  + Uri.EscapeDataString(title);

        var disk = ReadCache(WikiCacheFile(entry));
        if (!string.IsNullOrWhiteSpace(disk))
        {
            WikiCache[entry.Version] = disk;
            return disk;
        }

        var text = await WikiHttp.GetStringAsync(url, token);
        using var doc = JsonDocument.Parse(text);

        string? extract = null;
        if (doc.RootElement.TryGetProperty("query", out var query)
            && query.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array)
        {
            foreach (var page in pages.EnumerateArray())
            {
                if (page.TryGetProperty("missing", out var missing) && missing.ValueKind == JsonValueKind.True) continue;
                if (page.TryGetProperty("extract", out var value) && value.ValueKind == JsonValueKind.String)
                    extract = value.GetString();
            }
        }

        WikiCache[entry.Version] = extract;
        if (!string.IsNullOrWhiteSpace(extract)) WriteCache(WikiCacheFile(entry), extract);
        return extract;
    }

    internal static IReadOnlyList<PatchNoteEntry> ParseIndex(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("官方更新公告目录格式无效。");

        var list = new List<PatchNoteEntry>();

        foreach (var item in entries.EnumerateArray())
        {
            var id = Text(item, "id");
            var version = Text(item, "version");
            var path = Text(item, "contentPath");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(path))
                continue;

            list.Add(new PatchNoteEntry(id, Text(item, "title"), version, Text(item, "type"),
                Text(item, "date"), Text(item, "shortText"), path));
        }

        return list;
    }

    internal static string ParseBody(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty;
    }

    private static string Text(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}