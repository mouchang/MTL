using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>外部版本清单的写入边界；在开始下载/写入前完整预检。</summary>
internal static class ManifestPaths
{
    internal static string VersionDirectory(string versions, string id)
        => SafePaths.ResolveFile(versions, SafePaths.FileName(id));

    internal static string DownloadFile(string root, string name)
    {
        var target = SafePaths.ResolveFile(root, SafePaths.FileName(name));
        SafePaths.ResolveFile(root, name + ".part");
        return target;
    }

    internal static string AssetObject(string assets, string hash)
    {
        if (hash is null || hash.Length != 40 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("资源 SHA-1 必须为 40 位十六进制字符串。");
        var relative = $"objects/{hash[..2]}/{hash}";
        SafePaths.ResolveFile(assets, relative + ".part");
        return SafePaths.ResolveFile(assets, relative);
    }

    internal static void ValidateVersion(VersionDetail detail, string libraries, string assets)
    {
        SafePaths.FileName(detail.Id);
        if (!string.IsNullOrWhiteSpace(detail.InheritsFrom)) SafePaths.FileName(detail.InheritsFrom);
        if (detail.AssetIndex is { } index) SafePaths.ResolveFile(assets, "indexes/" + SafePaths.FileName(index.Id) + ".json");
        foreach (var library in detail.Libraries)
        {
            if (library.Downloads?.Artifact?.Path is { } path) ValidateLibrary(path);
            foreach (var artifact in library.Downloads?.Classifiers?.Values.AsEnumerable() ?? [])
                if (artifact.Path is { } classifier) ValidateLibrary(classifier);
            var maven = GameLauncher.MavenPathFromName(library.Name);
            if (maven is not null) ValidateLibrary(maven);
        }
        void ValidateLibrary(string relative)
        {
            SafePaths.ResolveFile(libraries, relative);
            SafePaths.ResolveFile(libraries, relative + ".part");
        }
    }
}
