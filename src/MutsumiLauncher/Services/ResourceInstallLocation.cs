using System.IO;

namespace MutsumiLauncher.Services;

internal sealed record ResourceInstallContext(string ProjectType, string? TargetInstance, string? SelectedInstance,
    string GameRoot, string PackDownloads);

/// <summary>解析保存对话框的初始目录，不创建目录、不读取控件；实例设置由可注入解析器提供。</summary>
internal sealed class ResourceInstallLocation
{
    private readonly Func<string, string> _gameDirectory;
    private readonly Func<string, bool> _exists;
    internal ResourceInstallLocation(Func<string, string>? gameDirectory = null, Func<string, bool>? exists = null)
    {
        _gameDirectory = gameDirectory ?? InstanceService.GameDirFor;
        _exists = exists ?? Directory.Exists;
    }

    internal string Resolve(ResourceInstallContext context)
    {
        if (context.ProjectType == "modpack") return context.PackDownloads;
        // 明确指定的实例不可因目录尚未创建而静默落到另一实例。
        if (!string.IsNullOrWhiteSpace(context.TargetInstance))
            return Path.Combine(_gameDirectory(context.TargetInstance), FolderFor(context.ProjectType));
        if (!string.IsNullOrWhiteSpace(context.SelectedInstance))
        {
            var selected = _gameDirectory(context.SelectedInstance);
            if (_exists(selected)) return Path.Combine(selected, FolderFor(context.ProjectType));
        }
        return Path.Combine(context.GameRoot, FolderFor(context.ProjectType));
    }

    internal static string FolderFor(string projectType) => projectType switch
    {
        "resourcepack" => "resourcepacks",
        "shader" => "shaderpacks",
        "datapack" => "datapacks",
        _ => "mods",
    };
}
