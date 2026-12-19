using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MutsumiLauncher.Services;

/// <summary>外部 .minecraft 的一个引用源。</summary>
public sealed class ExternalRoot
{
    public string Path { get; set; } = string.Empty;

    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>影子实例的标记文件内容（放在 &lt;VersionsDir&gt;\ref-&lt;name&gt;\.mtl-ref.json）。</summary>
internal sealed class ReferenceMarker
{
    public string Root { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    /// <summary>为了解析 inheritsFrom，我们自己补进来的父版本 json / jar 链接（断开时清理）。</summary>
    public List<string> CreatedAncestors { get; set; } = [];
}

/// <summary>
/// 引用外部 .minecraft：不复制游戏文件，只在我们的 versions 里建一个「影子实例」，
/// mods / config / saves 等目录用 junction 指回原位置，日志和 options 落在我们这边。
///
/// 断开引用时只删影子实例（连同我们补的父版本 json），原目录一个字节都不动。
/// </summary>
public static class ExternalSourceService
{
    private const string MarkerName = ".mtl-ref.json";
    private const string LinkPrefix = "ref-";

    public static bool IsReference(string instanceName) =>
        instanceName.StartsWith(LinkPrefix, StringComparison.OrdinalIgnoreCase)
        && File.Exists(Path.Combine(GamePaths.VersionsDir, instanceName, MarkerName));

    /// <summary>引用实例显示成「版本名（引用）」。</summary>
    public static string DisplayName(string instanceName)
    {
        if (!IsReference(instanceName)) return instanceName;

        try
        {
            var marker = ReadMarker(Path.Combine(GamePaths.VersionsDir, instanceName));
            if (!string.IsNullOrWhiteSpace(marker?.Version)) return marker!.Version + "（引用）";
        }
        catch
        {
            // 读不到就退回目录名
        }

        return instanceName[LinkPrefix.Length..] + "（引用）";
    }

    /// <summary>探测目录像不像一个 .minecraft（有 versions 或 libraries）。</summary>
    public static bool LooksLikeMinecraft(string path)
    {
        try
        {
            return Directory.Exists(Path.Combine(path, "versions"))
                   || Directory.Exists(Path.Combine(path, "libraries"))
                   || Directory.Exists(Path.Combine(path, "assets"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>这个外部目录里可引用的版本（有 &lt;id&gt;.json 的目录）。</summary>
    public static IReadOnlyList<string> ListVersions(string root)
    {
        try
        {
            var versions = Path.Combine(root, "versions");
            if (!Directory.Exists(versions)) return [];

            return Directory.EnumerateDirectories(versions)
                .Where(dir => File.Exists(Path.Combine(dir, Path.GetFileName(dir) + ".json")))
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!)
                .OrderByDescending(name => name, NaturalOrder.Instance)
                .ToList();
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "list external versions");
            return [];
        }
    }

    /// <summary>登记一个引用源（写进配置）。</summary>
    public static void AddRoot(string path)
    {
        var config = AppConfig.Current;
        var full = System.IO.Path.GetFullPath(path).TrimEnd('\\', '/');

        if (config.ExternalRoots.Any(root =>
                string.Equals(System.IO.Path.GetFullPath(root.Path).TrimEnd('\\', '/'), full,
                    StringComparison.OrdinalIgnoreCase)))
            return;

        config.ExternalRoots.Add(new ExternalRoot { Path = full });
        config.Save();
    }

    /// <summary>
    /// 为外部版本创建影子实例。返回实例名（ref-xxx）；失败返回 null 并给出原因。
    /// </summary>
    public static string? CreateShadow(string root, string version, out string? error)
    {
        try
        {
            SafePaths.FileName(version);
            root = Path.GetFullPath(root);
            var dir = SafePaths.ResolveFile(GamePaths.VersionsDir, LinkPrefix + Sanitize(version));
            using var sourceLease = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, root);
            using var targetLease = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, dir);
            using var operation = DataOperationGate.EnterOperation();
            return CreateShadowCore(root, version, GamePaths.VersionsDir, Link, out error);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "create reference instance");
            error = ex.Message;
            return null;
        }
    }

    internal static string? CreateShadowCore(string root, string version, string versionsDir,
        Func<string, string, bool> createLink, out string? error)
    {
        error = null;
        string? ownedInstanceDirectory = null;
        var ownedAncestors = new List<string>();
        try
        {
            SafePaths.FileName(version);
            root = Path.GetFullPath(root);
            var source = SafePaths.ResolveFile(root, "versions/" + version);
            var sourceJson = System.IO.Path.Combine(source, version + ".json");

            if (!File.Exists(sourceJson))
            {
                error = "这个版本没有版本 JSON，无法引用。";
                return null;
            }

            var instance = LinkPrefix + Sanitize(version);
            SafePaths.FileName(instance);
            var dir = SafePaths.ResolveFile(versionsDir, instance);

            if (Directory.Exists(dir))
            {
                error = "同名引用实例已存在。";
                return null;
            }

            // 先读取并验证完整继承链。循环、缺失父版本或坏 JSON 在写入任何影子文件前失败。
            var json = File.ReadAllText(sourceJson);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("外部版本 JSON 必须是对象。");
            var parentChain = new List<(string Id, string Json, string? Jar)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { version };
            var parent = ReadParent(document.RootElement);
            while (!string.IsNullOrWhiteSpace(parent))
            {
                SafePaths.FileName(parent);
                if (!seen.Add(parent) || parentChain.Count >= 32)
                    throw new InvalidDataException("外部版本继承循环或层数过多。");
                var parentSource = SafePaths.ResolveFile(root, "versions/" + parent);
                var parentJson = SafePaths.ResolveFile(parentSource, parent + ".json");
                if (!File.Exists(parentJson))
                    throw new FileNotFoundException($"缺少父版本 {parent}，无法引用。", parentJson);
                var parentText = File.ReadAllText(parentJson);
                using var parentDocument = JsonDocument.Parse(parentText);
                if (parentDocument.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"父版本 {parent} JSON 必须是对象。");
                var parentJarPath = SafePaths.ResolveFile(parentSource, parent + ".jar");
                parentChain.Add((parent, parentText, File.Exists(parentJarPath) ? parentJarPath : null));
                parent = ReadParent(parentDocument.RootElement);
            }

            Directory.CreateDirectory(dir);
            ownedInstanceDirectory = dir;
            AtomicFile.WriteText(SafePaths.ResolveFile(dir, instance + ".json"), json);

            // 补父版本只认本次实际创建的目录，回滚时不会碰已有本地实例。
            var ancestors = new List<string>();
            foreach (var ancestor in parentChain)
            {
                var localDir = ManifestPaths.VersionDirectory(versionsDir, ancestor.Id);
                if (!Directory.Exists(localDir))
                {
                    Directory.CreateDirectory(localDir);
                    ownedAncestors.Add(localDir);
                    AtomicFile.WriteText(SafePaths.ResolveFile(localDir, ancestor.Id + ".json"), ancestor.Json);
                    if (ancestor.Jar is not null && !createLink(SafePaths.ResolveFile(localDir, ancestor.Id + ".jar"), ancestor.Jar))
                        throw new IOException("无法链接父版本客户端文件：" + ancestor.Id);
                    ancestors.Add(ancestor.Id);
                }
            }

            // 3. 先写标记（EnsureLinks 要靠它找来源），再建 mods / config / saves 的联接
            var marker = new ReferenceMarker
            {
                Root = root,
                Version = version,
                CreatedAncestors = ancestors,
            };

            AtomicFile.WriteText(SafePaths.ResolveFile(dir, MarkerName),
                JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));

            if (!EnsureLinksCore(instance, versionsDir, root, version, createLink))
                throw new IOException("创建外部实例目录链接失败。");

            AppLog.Info($"reference instance created: {instance} -> {source}");
            return instance;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "create reference instance");
            error = ex.Message;
            if (ownedInstanceDirectory is not null)
                try { DeleteSafely(ownedInstanceDirectory); } catch (Exception cleanup) { AppLog.Error(cleanup, "rollback reference instance"); }
            foreach (var ancestor in ownedAncestors.AsEnumerable().Reverse())
                try { DeleteSafely(ancestor); } catch (Exception cleanup) { AppLog.Error(cleanup, "rollback reference ancestor"); }
            return null;
        }
    }

    private static string? ReadParent(JsonElement document)
    {
        if (!document.TryGetProperty("inheritsFrom", out var inherits)) return null;
        if (inherits.ValueKind == JsonValueKind.Null) return null;
        if (inherits.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("inheritsFrom 必须是文本。");
        return inherits.GetString();
    }

    internal static bool IsAncestorUsed(string versionsDir, string ancestor)
    {
        foreach (var other in Directory.EnumerateDirectories(versionsDir))
        {
            var otherName = System.IO.Path.GetFileName(other);
            var profile = System.IO.Path.Combine(other, otherName + ".json");
            if (!File.Exists(profile)) continue;

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(profile));
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && string.Equals(ReadParent(document.RootElement), ancestor, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or InvalidDataException or InvalidOperationException)
            {
                AppLog.Error(ex, "inspect version inheritance " + profile);
            }
        }

        return false;
    }

    /// <summary>断开所有引用实例（卸载前调用）。返回处理了几个。</summary>
    public static int DisconnectAll()
    {
        var count = 0;

        foreach (var instance in GameLauncher.InstalledVersions())
        {
            if (!IsReference(instance)) continue;

            try
            {
                if (Disconnect(instance, out _)) count++;
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "disconnect all " + instance);
            }
        }

        return count;
    }

    /// <summary>断开引用：删影子实例（只删链接和我们补的父版本 json），原目录不动。</summary>
    public static bool Disconnect(string instance, out string? error)
    {
        error = null;

        try
        {
            var dir = System.IO.Path.Combine(GamePaths.VersionsDir, instance);
            using var operation = DataOperationGate.EnterOperation();
            using var instanceLease = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, dir);
            if (!Directory.Exists(dir))
            {
                error = "找不到这个引用实例。";
                return false;
            }

            var marker = ReadMarker(dir);
            if (marker is null)
            {
                error = "引用标记无效，已保留实例目录以避免误删数据。";
                return false;
            }

            // 先把 junction 拆掉：递归删除有可能跟着联接进到外部目录，把玩家的东西删了
            foreach (var name in new[] { "mods", "config", "saves", "resourcepacks", "shaderpacks" })
            {
                var link = System.IO.Path.Combine(dir, name);
                if (IsJunction(link) && !Unlink(link))
                    throw new IOException("无法安全断开外部目录链接：" + name);
            }

            var versionJar = System.IO.Path.Combine(dir, instance + ".jar");
            if (File.Exists(versionJar)) File.Delete(versionJar);

            DeleteSafely(dir);

            // 清理我们补进来的父版本（json 是我们复制的；jar 是链接）
            foreach (var ancestor in marker?.CreatedAncestors ?? [])
            {
                var ancestorDir = ManifestPaths.VersionDirectory(GamePaths.VersionsDir, ancestor);
                if (!Directory.Exists(ancestorDir)) continue;

                // 还有别的实例依赖它就不删
                var used = IsAncestorUsed(GamePaths.VersionsDir, ancestor);

                if (used) continue;

                try
                {
                    using var ancestorLease = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Exclusive, ancestorDir);
                    // 只清理影子创建时拥有的 profile / client 引用；游戏或用户后来放入的其它文件必须留下。
                    var ancestorJson = SafePaths.ResolveFile(ancestorDir, ancestor + ".json");
                    if (File.Exists(ancestorJson)) File.Delete(ancestorJson);
                    var jar = System.IO.Path.Combine(ancestorDir, ancestor + ".jar");
                    // 该目录由本服务本次创建；删除硬链接本身不会删除外部源文件。
                    if (File.Exists(jar)) File.Delete(jar);
                    // 不递归：后来新增的文件会让目录保持原样。
                    Directory.Delete(ancestorDir, recursive: false);
                }
                catch (Exception ex)
                {
                    AppLog.Error(ex, "clean ancestor " + ancestor);
                }
            }

            AppLog.Info($"reference instance removed: {instance}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "disconnect reference");
            error = ex.Message;
            return false;
        }
    }

    /// <summary>引用实例的来源（root + 外部版本名）；不是引用实例返回 null。</summary>
    public sealed record ReferenceInfo(string Root, string Version);

    public static ReferenceInfo? GetReference(string instance)
    {
        try
        {
            var dir = System.IO.Path.Combine(GamePaths.VersionsDir, instance);
            var marker = ReadMarker(dir);

            return marker is null || string.IsNullOrWhiteSpace(marker.Root)
                ? null
                : new ReferenceInfo(marker.Root, marker.Version);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>库文件：先找本地 libraries，再找引用源的 libraries。返回第一个存在的完整路径。</summary>
    public static string? ResolveLibrary(string instance, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        SafePaths.ValidateRelative(relativePath);

        var local = System.IO.Path.Combine(GamePaths.LibrariesDir, relativePath);
        if (File.Exists(local)) return local;

        var reference = GetReference(instance);
        if (reference is null) return null;

        var external = System.IO.Path.Combine(reference.Root, "libraries", relativePath);
        return File.Exists(external) ? external : null;
    }

    /// <summary>引用实例用外部 .minecraft 的 assets（有 indexes 才算数）。</summary>
    public static string? AssetsDirFor(string instance)
    {
        var reference = GetReference(instance);
        if (reference is null) return null;

        try
        {
            var assets = System.IO.Path.Combine(reference.Root, "assets");
            return Directory.Exists(System.IO.Path.Combine(assets, "indexes")) ? assets : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>客户端 jar：本地实例目录 → 外部版本目录 → 继承链（本地 / 外部）。</summary>
    public static string? ResolveClientJar(string instance, string instanceDir, string? inheritsFrom)
    {
        SafePaths.FileName(instance);
        if (!string.IsNullOrWhiteSpace(inheritsFrom)) SafePaths.FileName(inheritsFrom);
        var reference = GetReference(instance);

        var candidates = new List<string>
        {
            System.IO.Path.Combine(instanceDir, instance + ".jar"),
        };

        if (reference is not null)
        {
            SafePaths.FileName(reference.Version);
            candidates.Add(System.IO.Path.Combine(reference.Root, "versions", reference.Version,
                reference.Version + ".jar"));
        }

        if (!string.IsNullOrWhiteSpace(inheritsFrom))
        {
            candidates.Add(System.IO.Path.Combine(GamePaths.VersionsDir, inheritsFrom, inheritsFrom + ".jar"));

            if (reference is not null)
            {
                candidates.Add(System.IO.Path.Combine(reference.Root, "versions", inheritsFrom,
                    inheritsFrom + ".jar"));
            }
        }

        // 实例目录里任意一个 jar 也能用（有些启动器会把 jar 改名）
        if (Directory.Exists(instanceDir))
        {
            candidates.AddRange(Directory.EnumerateFiles(instanceDir, "*.jar")
                .OrderByDescending(path => System.IO.Path.GetFileName(path) == instance + ".jar"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// 补齐 / 修复引用实例的目录联接：mods、config、saves、resourcepacks、shaderpacks。
    /// 版本目录里没有的，退回外部 .minecraft 的全局目录（很多启动器不按版本隔离）。
    /// 每次启动前都会跑一遍，之前建残了也能修好。
    /// </summary>
    public static void EnsureLinks(string instance)
    {
        try
        {
            var reference = GetReference(instance);
            if (reference is null) return;
            using var operation = DataOperationGate.EnterOperation();
            var dir = SafePaths.ResolveFile(GamePaths.VersionsDir, SafePaths.FileName(instance));
            using var lease = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use,
                dir, reference.Root, Path.Combine(reference.Root, "versions", reference.Version));
            EnsureLinksCore(instance, GamePaths.VersionsDir, reference.Root, reference.Version, Link);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "ensure reference links");
        }
    }

    private static bool EnsureLinksCore(string instance, string versionsDir, string root, string version,
        Func<string, string, bool> createLink)
    {
        var complete = true;
        var dir = SafePaths.ResolveFile(versionsDir, SafePaths.FileName(instance));
        var versionDir = SafePaths.ResolveFile(root, "versions/" + SafePaths.FileName(version));

        foreach (var name in new[] { "mods", "config", "saves", "resourcepacks", "shaderpacks" })
        {
            var link = SafePaths.ResolveFile(dir, name);
            var target = PickLinkTarget(versionDir, root, name);

            if (target is null) continue;

            if (Directory.Exists(link))
            {
                if (!IsJunction(link)) continue;
                var current = CurrentLinkTarget(link);
                if (current is not null && string.Equals(Path.GetFullPath(current), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) continue;
                if (current is not null && HasContent(current) && !HasContent(target)) continue;
                if (!Unlink(link) || Directory.Exists(link)) { complete = false; continue; }
            }
            if (!Directory.Exists(link) && !createLink(link, target)) complete = false;
            else if (!Directory.Exists(link)) complete = false;
        }

        foreach (var file in new[] { "options.txt", "servers.dat" })
        {
            var local = SafePaths.ResolveFile(dir, file);
            if (File.Exists(local)) continue;
            var external = SafePaths.ResolveFile(versionDir, file);
            if (!File.Exists(external)) external = SafePaths.ResolveFile(root, file);
            if (!File.Exists(external)) continue;
            try { File.Copy(external, local, overwrite: false); }
            catch (IOException) when (File.Exists(local)) { }
            catch (Exception ex) { AppLog.Error(ex, "copy " + file); complete = false; }
        }
        return complete;
    }

    /// <summary>
    /// 选联接目标：优先「有内容的目录」——参考 PCL-CE，这类启动器即使不按版本隔离，
    /// 也会给每个版本建一个空的 mods/ 目录，直接链过去就是空壳。
    /// </summary>
    private static string? PickLinkTarget(string versionDir, string root, string name)
    {
        var withContent = new[]
            {
                System.IO.Path.Combine(versionDir, name),
                System.IO.Path.Combine(root, name),
            }
            .FirstOrDefault(HasContent);

        if (withContent is not null) return withContent;

        var existing = new[]
            {
                System.IO.Path.Combine(versionDir, name),
                System.IO.Path.Combine(root, name),
            }
            .FirstOrDefault(Directory.Exists);

        return existing;
    }

    /// <summary>
    /// 安全删除目录：碰到联接（reparse point）只删链接本身，绝不递归进目标目录。
    /// .NET 的 Directory.Delete(recursive) 在某些场景会跟着联接把外部内容删掉，这里手动走。
    /// </summary>
    private static void DeleteSafely(string dir)
    {
        if (!Directory.Exists(dir))
        {
            if (File.Exists(dir)) File.Delete(dir);
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (Directory.Exists(entry)) Directory.Delete(entry);
                else File.Delete(entry);
            }
            else if (Directory.Exists(entry)) DeleteSafely(entry);
            else File.Delete(entry);
        }
        Directory.Delete(dir);
    }

    private static bool HasContent(string dir)
    {
        try
        {
            return Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any();
        }
        catch
        {
            return false;
        }
    }

    private static bool IsJunction(string path)
    {
        try
        {
            return new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return false;
        }
    }

    private static string? CurrentLinkTarget(string path)
    {
        try
        {
            return new DirectoryInfo(path).LinkTarget;
        }
        catch
        {
            return null;
        }
    }

    private static ReferenceMarker? ReadMarker(string dir)
    {
        try
        {
            var path = System.IO.Path.Combine(dir, MarkerName);
            var marker = File.Exists(path) ? JsonSerializer.Deserialize<ReferenceMarker>(File.ReadAllText(path)) : null;
            if (marker is not null)
            {
                SafePaths.FileName(marker.Version);
                foreach (var ancestor in marker.CreatedAncestors ?? []) SafePaths.FileName(ancestor);
            }
            return marker;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>建目录联接（junction），不需要管理员权限，删链接不会影响目标。</summary>
    private static bool Link(string link, string target)
    {
        try
        {
            var directoryTarget = Directory.Exists(target);
            var fileTarget = File.Exists(target);
            if (!directoryTarget && !fileTarget) return false;
            if (Directory.Exists(link)) return directoryTarget && IsJunction(link) && string.Equals(Path.GetFullPath(CurrentLinkTarget(link) ?? ""), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase);
            if (File.Exists(link)) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(link))!);

            var info = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            info.ArgumentList.Add("/c");
            info.ArgumentList.Add("mklink");
            info.ArgumentList.Add(directoryTarget ? "/J" : "/H");
            info.ArgumentList.Add(link);
            info.ArgumentList.Add(target);

            using var process = Process.Start(info);
            if (process is null || !process.WaitForExit(5000))
            {
                try { process?.Kill(true); } catch { }
                return false;
            }

            if (!Directory.Exists(link))
            {
                if (directoryTarget)
                {
                    try { Directory.CreateSymbolicLink(link, target); }
                    catch (Exception ex) { AppLog.Error(ex, "create link fallback " + link); }
                }
                else if (!File.Exists(link))
                {
                    try { File.CreateSymbolicLink(link, target); }
                    catch (Exception ex) { AppLog.Error(ex, "create file link fallback " + link); }
                }
            }

            if (directoryTarget && Directory.Exists(link) || fileTarget && File.Exists(link)) { AppLog.Info($"reference link: {link} -> {target}"); return true; }
            AppLog.Error(new IOException("link failed"), $"reference link {link} -> {target}"); return false;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "create junction " + link);
            return false;
        }
    }

    private static bool Unlink(string link)
    {
        try
        {
            if (!Directory.Exists(link) && !File.Exists(link)) return true;
            if (!IsJunction(link)) return false;
            var info = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            info.ArgumentList.Add("/c");
            info.ArgumentList.Add("rmdir");
            info.ArgumentList.Add(link);

            using var process = Process.Start(info);
            if (process is null || !process.WaitForExit(5000))
            {
                try { process?.Kill(true); } catch { }
                return false;
            }
            return !Directory.Exists(link) && !File.Exists(link);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "remove junction " + link);
            return false;
        }
    }

    private static string Sanitize(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        return new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }

    private sealed class NaturalOrder : IComparer<string>
    {
        public static readonly NaturalOrder Instance = new();

        public int Compare(string? x, string? y)
        {
            if (x is null || y is null) return string.Compare(x, y, StringComparison.Ordinal);

            var a = x.Split('.', '-', '_');
            var b = y.Split('.', '-', '_');

            for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                var left = int.TryParse(a[i], out var na);
                var right = int.TryParse(b[i], out var nb);

                var compare = left && right
                    ? na.CompareTo(nb)
                    : string.Compare(a[i], b[i], StringComparison.OrdinalIgnoreCase);

                if (compare != 0) return -compare;
            }

            return -string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
        }
    }
}
