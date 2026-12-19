using System.IO;
using System.Text.Json;

namespace MutsumiLauncher.Services;

internal sealed record ResolvedLaunchProfile(VersionDetail Detail, IReadOnlyList<string> Ancestors);

/// <summary>有界、可取消的多级继承解析；逐层验证，先校验后启动任何写任务。</summary>
internal sealed class LaunchProfileResolver(Func<string, CancellationToken, Task<VersionDetail>> read, Action<VersionDetail>? validate = null)
{
    internal async Task<ResolvedLaunchProfile> ResolveAsync(string id, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chain = new List<VersionDetail>(); var ids = new List<string>();
        while (true)
        {
            token.ThrowIfCancellationRequested(); SafePaths.FileName(id);
            if (!seen.Add(id) || chain.Count >= 32) throw new InvalidDataException("版本继承循环或层数过多。");
            var detail = await read(id, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (detail is null || detail.Libraries is null || detail.Downloads is null || detail.Libraries.Any(library => library is null))
                throw new InvalidDataException("版本清单结构无效。");
            validate?.Invoke(detail);
            chain.Add(detail); ids.Add(id);
            if (string.IsNullOrWhiteSpace(detail.InheritsFrom)) break;
            id = detail.InheritsFrom;
        }
        var merged = chain[^1];
        for (var i = chain.Count - 2; i >= 0; i--) merged = Merge(merged, chain[i]);
        if (string.IsNullOrWhiteSpace(merged.MainClass)) throw new InvalidDataException("版本缺少启动主类。");
        return new(merged, ids.Skip(1).ToArray());
    }
    private static string Prefer(string child, string parent) => string.IsNullOrWhiteSpace(child) ? parent : child;
    private static VersionDetail Merge(VersionDetail parent, VersionDetail child)
    {
        var downloads = new Dictionary<string, Artifact>(parent.Downloads);
        foreach (var pair in child.Downloads) downloads[pair.Key] = pair.Value;
        return new()
        {
            Id = child.Id, Type = Prefer(child.Type, parent.Type), MainClass = Prefer(child.MainClass, parent.MainClass),
            Assets = Prefer(child.Assets, parent.Assets), AssetIndex = child.AssetIndex ?? parent.AssetIndex,
            Downloads = downloads, Libraries = parent.Libraries.Concat(child.Libraries).GroupBy(library => library.Name, StringComparer.OrdinalIgnoreCase).Select(group => group.Last()).ToList(),
            Arguments = MergeArguments(parent.Arguments, child.Arguments), MinecraftArguments = child.MinecraftArguments ?? parent.MinecraftArguments,
            JavaVersion = child.JavaVersion ?? parent.JavaVersion, InheritsFrom = child.InheritsFrom,
        };
    }
    private static JsonElement? MergeArguments(JsonElement? parent, JsonElement? child)
    {
        if (parent is null) return child;
        if (child is null) return parent;
        static JsonElement[] Values(JsonElement value, string name)
        {
            if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("启动参数必须是对象。");
            if (!value.TryGetProperty(name, out var array)) return [];
            if (array.ValueKind != JsonValueKind.Array) throw new InvalidDataException("启动参数组必须是数组。");
            return array.EnumerateArray().ToArray();
        }
        var groups = new Dictionary<string, JsonElement[]>();
        foreach (var name in new[] { "game", "jvm" })
        {
            var values = Values(parent.Value, name).Concat(Values(child.Value, name)).ToArray();
            // 不凭空制造 game:[]，否则仅JVM扩展会遮蔽父版本的旧式 minecraftArguments。
            if (parent.Value.TryGetProperty(name, out _) || child.Value.TryGetProperty(name, out _)) groups[name] = values;
        }
        return JsonSerializer.SerializeToElement(groups);
    }
}
