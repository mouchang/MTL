using System.IO;
using System.Net.Http;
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

    public static async Task<IReadOnlyList<PatchNoteEntry>> GetIndexAsync(CancellationToken token = default)
    {
        if (_index is { } cached) return cached;

        await IndexGate.WaitAsync(token);
        try
        {
            if (_index is { } again) return again;
            var text = await Http.GetStringAsync(IndexUrl, token);
            var entries = ParseIndex(text);
            if (entries.Count == 0) throw new InvalidDataException("官方更新公告目录为空。");
            _index = entries;
            return entries;
        }
        finally
        {
            IndexGate.Release();
        }
    }

    public static async Task<string> GetBodyAsync(PatchNoteEntry entry, CancellationToken token = default)
    {
        if (Bodies.TryGetValue(entry.ContentPath, out var cached)) return cached;

        var url = Root + entry.ContentPath.TrimStart('/');
        var text = await Http.GetStringAsync(url, token);
        var body = ParseBody(text);
        Bodies[entry.ContentPath] = body;
        return body;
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
