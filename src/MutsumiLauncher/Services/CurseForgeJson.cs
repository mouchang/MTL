using System.Text.Json;

namespace MutsumiLauncher.Services;

/// <summary>纯响应映射。可选字段类型错误按缺省值处理，不能让单个坏字段破坏整批有效项目。</summary>
internal static class CurseForgeJson
{
    internal static JsonElement Property(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value) ? value : default;
    internal static string Text(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? "" : "";
    internal static int Int(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : 0;
    internal static long Long(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : 0;
    internal static IEnumerable<JsonElement> Array(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];
    private static string? NonEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static string? Logo(JsonElement item) => NonEmpty(Text(Property(item, "logo"), "thumbnailUrl"))
        ?? NonEmpty(Text(Property(item, "logo"), "url")) ?? NonEmpty(Text(item, "iconUrl"));
    private static DateTimeOffset Date(JsonElement item, string name) => DateTimeOffset.TryParse(Text(item, name), out var date) ? date : DateTimeOffset.MinValue;
    internal static CurseForgeModDetail? Detail(JsonElement item) => Int(item, "id") is > 0 and var id
        ? new(id, Text(item, "name"), Text(item, "summary"), Logo(item), string.Join("、", Array(item, "authors").Select(author => Text(author, "name")).Where(name => name.Length > 0)),
            Long(item, "downloadCount"), Date(item, "dateModified"), Text(Property(item, "links"), "websiteUrl")) : null;
    internal static CurseForgeMod? Mod(JsonElement item) => Detail(item) is { } detail
        ? new(detail.Id, detail.Name, Text(item, "slug"), detail.Summary, detail.IconUrl, detail.Author, detail.Downloads, detail.Updated) : null;
    internal static string? CdnUrl(int id, string name) => id > 0 && !string.IsNullOrWhiteSpace(name)
        ? $"https://mediafilez.forgecdn.net/files/{id / 1000}/{id % 1000}/{Uri.EscapeDataString(name)}" : null;
    private static bool Loader(string name) => name.Equals("Fabric", StringComparison.OrdinalIgnoreCase) || name.Equals("Forge", StringComparison.OrdinalIgnoreCase)
        || name.Equals("NeoForge", StringComparison.OrdinalIgnoreCase) || name.Equals("Quilt", StringComparison.OrdinalIgnoreCase);
    internal static CurseForgeFile? File(JsonElement item, string? overrideUrl = null)
    {
        var id = Int(item, "id"); if (id <= 0) return null;
        var name = Text(item, "fileName");
        var url = NonEmpty(overrideUrl ?? "") ?? NonEmpty(Text(item, "downloadUrl")) ?? CdnUrl(id, name);
        if (url is null) return null;
        var versions = Array(item, "gameVersions").Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).Where(value => value.Length > 0).ToArray();
        var hash = Array(item, "hashes").Where(value => Int(value, "algo") == 1).Select(value => Text(value, "value"))
            .FirstOrDefault(value => value.Length == 40 && value.All(Uri.IsHexDigit));
        return new(id, name, Text(item, "displayName"), url, hash, Math.Max(0, Long(item, "fileLength")),
            Int(item, "releaseType") switch { 1 => "release", 2 => "beta", _ => "alpha" }, Date(item, "fileDate"),
            versions.Where(value => !Loader(value) && !value.Equals("Client", StringComparison.OrdinalIgnoreCase) && !value.Equals("Server", StringComparison.OrdinalIgnoreCase)).Distinct().ToArray(),
            versions.Where(Loader).Select(value => value.ToLowerInvariant()).Distinct().ToArray(),
            Array(item, "dependencies").Where(value => Int(value, "modId") > 0).Select(value => new CurseForgeDependency(Int(value, "modId"), Int(value, "relationType"))).ToArray());
    }
    internal static CurseForgeFingerprintMatch? Match(JsonElement item)
    {
        var file = Property(item, "file"); var mod = Int(item, "id"); var id = Int(file, "id");
        var value = Property(file, "fileFingerprint");
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetUInt32(out var fingerprint) || mod <= 0 || id <= 0) return null;
        return new(mod, id, Text(file, "fileName"), Text(file, "displayName"), fingerprint);
    }
}
