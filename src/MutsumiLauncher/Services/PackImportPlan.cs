using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace MutsumiLauncher.Services;

internal sealed record PackDownload(string Path, string[] Urls, string Sha1, long Size);
internal sealed record PackProjectFile(int ProjectId, int FileId);
internal sealed record PackImportPlan(string Name, string Minecraft, string? Fabric, string? Forge, string? NeoForge,
    IReadOnlyList<PackDownload> Downloads, IReadOnlyList<PackProjectFile> Projects, IReadOnlyList<string> Overrides)
{
    /// <summary>整个清单在创建实例或请求网络前解析为固定计划；不持有已释放文档中的 JsonElement。</summary>
    internal static async Task<PackImportPlan> ReadAsync(ZipArchive archive, string filePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SafeArchive.Validate(archive);
        var entry = archive.GetEntry("modrinth.index.json") ?? archive.GetEntry("mmc-pack.json") ?? archive.GetEntry("manifest.json")
            ?? throw new InvalidDataException("无法识别整合包格式（支持 Modrinth、CurseForge 与 MMC）。");
        ValidateManifestSize(entry);
        using var stream = entry.Open();
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("整合包清单必须是对象。");
        var name = Text(root, "name") ?? Path.GetFileNameWithoutExtension(filePath);
        string? minecraft = null, fabric = null, forge = null, neoForge = null;
        IReadOnlyList<PackDownload> downloads = [];
        IReadOnlyList<PackProjectFile> projects = [];
        IReadOnlyList<string> overrides = ["overrides/", "client-overrides/"];
        if (entry.FullName == "modrinth.index.json")
        {
            var dependencies = Property(root, "dependencies");
            minecraft = Text(dependencies, "minecraft"); fabric = Text(dependencies, "fabric-loader");
            forge = Text(dependencies, "forge"); neoForge = Text(dependencies, "neoforge");
            if (Text(dependencies, "quilt-loader") is not null) throw new InvalidDataException("暂不支持 Quilt 整合包加载器。");
            downloads = ReadDownloads(Property(root, "files"));
        }
        else if (entry.FullName == "mmc-pack.json")
        {
            var components = Property(root, "components"); RequireArray(components);
            foreach (var component in components.EnumerateArray())
            {
                var version = Text(component, "version");
                switch (Text(component, "uid")?.ToLowerInvariant())
                {
                    case "net.minecraft": minecraft = Version(version); break;
                    case "net.fabricmc.fabric-loader": fabric = Version(version); break;
                    case "net.minecraftforge": forge = Version(version); break;
                    case "net.neoforged": case "net.neoforged.neoforge": neoForge = Version(version); break;
                    case "org.quiltmc.quilt-loader": throw new InvalidDataException("暂不支持 Quilt 整合包加载器。");
                }
            }
            var cfg = archive.GetEntry("instance.cfg");
            if (cfg is not null)
            {
                ValidateManifestSize(cfg); using var reader = new StreamReader(cfg.Open());
                while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                    if (line.StartsWith("name=", StringComparison.OrdinalIgnoreCase)) { name = line[5..].Trim(); break; }
            }
            overrides = archive.Entries.Select(item => item.FullName.Split('/')[0])
                .Where(prefix => prefix.Equals("minecraft", StringComparison.OrdinalIgnoreCase) || prefix.Equals(".minecraft", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(prefix => prefix + "/").ToArray();
            if (overrides.Count > 1) throw new InvalidDataException("MMC 包含两个游戏目录，不能确定导入来源。");
        }
        else
        {
            if (Text(root, "manifestType")?.Equals("minecraftModpack", StringComparison.OrdinalIgnoreCase) != true)
                throw new InvalidDataException("不是有效的 CurseForge 整合包清单。");
            var game = Property(root, "minecraft"); minecraft = Text(game, "version");
            var loaders = Property(game, "modLoaders");
            if (loaders.ValueKind != JsonValueKind.Undefined)
            {
                RequireArray(loaders);
                var loader = loaders.EnumerateArray().OrderByDescending(item => Property(item, "primary").ValueKind == JsonValueKind.True).FirstOrDefault();
                if (loader.ValueKind != JsonValueKind.Undefined)
                {
                    var id = Text(loader, "id") ?? throw new InvalidDataException("整合包加载器缺少 ID。");
                    var dash = id.IndexOf('-');
                    if (dash <= 0) throw new InvalidDataException("整合包加载器版本无效。");
                    var version = Version(id[(dash + 1)..]);
                    switch (id[..dash].ToLowerInvariant())
                    {
                        case "fabric": fabric = version; break;
                        case "forge": forge = version; break;
                        case "neoforge": neoForge = version; break;
                        default: throw new InvalidDataException("不支持的整合包加载器：" + id[..dash]);
                    }
                }
            }
            var files = Property(root, "files"); RequireArray(files);
            var list = new List<PackProjectFile>();
            foreach (var item in files.EnumerateArray())
            {
                if (Property(item, "required").ValueKind == JsonValueKind.False) continue;
                var project = Property(item, "projectID"); var file = Property(item, "fileID");
                if (project.ValueKind != JsonValueKind.Number || !project.TryGetInt32(out var projectId) || projectId <= 0
                    || file.ValueKind != JsonValueKind.Number || !file.TryGetInt32(out var fileId) || fileId <= 0)
                    throw new InvalidDataException("CurseForge 必需文件缺少有效项目或文件 ID。");
                list.Add(new(projectId, fileId));
            }
            projects = list.Distinct().ToArray();
            var folder = Text(root, "overrides") ?? "overrides";
            SafePaths.ValidateRelative(folder);
            overrides = [folder.Replace('\\', '/').TrimEnd('/') + "/", "client-overrides/"];
        }
        minecraft = Version(minecraft);
        foreach (var version in new[] { fabric, forge, neoForge }) if (version is not null) Version(version);
        if (new[] { fabric, forge, neoForge }.Count(value => value is not null) > 1)
            throw new InvalidDataException("整合包声明了多个互斥加载器。");
        token.ThrowIfCancellationRequested();
        return new(name, minecraft, fabric, forge, neoForge, downloads, projects, overrides.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    internal static IReadOnlyList<PackDownload> ReadDownloads(JsonElement files)
    {
        RequireArray(files); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long total = 0;
        var result = new List<PackDownload>();
        foreach (var item in files.EnumerateArray())
        {
            var path = Text(item, "path") ?? throw new InvalidDataException("整合包文件缺少路径。");
            SafePaths.ValidateRelative(path); path = path.Replace('\\', '/');
            if (!seen.Add(path)) throw new InvalidDataException("整合包清单包含重复路径。");
            var size = Property(item, "fileSize");
            if (size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var length) || length < 0 || length > SafeArchive.MaxEntryBytes || length > SafeArchive.MaxTotalBytes - total)
                throw new InvalidDataException("整合包下载大小超出安全限制或缺失。");
            total += length;
            var hash = Text(Property(item, "hashes"), "sha1");
            if (hash is not { Length: 40 } || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("整合包文件缺少有效 SHA-1 校验值。");
            var urls = Property(item, "downloads"); RequireArray(urls);
            if (urls.GetArrayLength() == 0) throw new InvalidDataException("整合包文件缺少下载地址。");
            var sources = new List<string>();
            foreach (var url in urls.EnumerateArray())
            {
                if (url.ValueKind != JsonValueKind.String || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri)
                    || uri.Scheme != "https" || uri.UserInfo.Length != 0) throw new InvalidDataException("整合包下载地址必须使用无凭据的 HTTPS。");
                sources.Add(url.GetString()!);
            }
            if (!string.Equals(Text(Property(item, "env"), "client"), "unsupported", StringComparison.OrdinalIgnoreCase))
                result.Add(new(path, sources.Distinct(StringComparer.Ordinal).ToArray(), hash, length));
        }
        foreach (var path in seen)
        {
            var parent = path;
            while (parent.LastIndexOf('/') is var slash && slash >= 0)
            { parent = parent[..slash]; if (seen.Contains(parent)) throw new InvalidDataException("整合包文件与父目录冲突。"); }
        }
        return result;
    }
    private static void RequireArray(JsonElement value)
    { if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > SafeArchive.MaxEntries) throw new InvalidDataException("整合包清单数组无效或过大。"); }
    private static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    private static string? Text(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    private static string Version(string? value) => !string.IsNullOrWhiteSpace(value) ? SafePaths.FileName(value) : throw new InvalidDataException("整合包缺少有效游戏或加载器版本。");
    private static void ValidateManifestSize(ZipArchiveEntry entry)
    { if (entry.Length > 8 * 1024 * 1024) throw new InvalidDataException("整合包清单过大。"); }
}
