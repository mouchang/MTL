using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MutsumiLauncher.Services;

/// <summary>本次导入独占的暂存实例；只有提交成功才进入版本列表。</summary>
internal sealed class PackImportTransaction : IDisposable
{
    internal const string Prefix = ".mtl-import-";
    private readonly string _versions;
    private readonly string _settings;
    private readonly List<string> _temporaryDirectories = [];
    private bool _committed;
    private string? _profile;
    private string _name = "整合包";

    public string Id { get; } = Prefix + Guid.NewGuid().ToString("N");
    public string DirectoryPath { get; }

    public PackImportTransaction(string versions, string settings)
    {
        _versions = versions;
        _settings = settings;
        DirectoryPath = SafePaths.ResolveFile(versions, Id);
        Directory.CreateDirectory(DirectoryPath);
        _temporaryDirectories.Add(DirectoryPath);
    }

    public string ReserveTemporaryVersion()
    {
        var id = Prefix + "loader-" + Guid.NewGuid().ToString("N");
        var path = SafePaths.ResolveFile(_versions, id);
        Directory.CreateDirectory(path);
        _temporaryDirectories.Add(path);
        return id;
    }

    public void CaptureProfile(string name)
    {
        _name = SafePaths.FileName(name);
        if (_name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) _name = "整合包";
        _profile = File.ReadAllText(Path.Combine(DirectoryPath, Id + ".json"));
    }

    public string Commit(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_profile is null || _committed) throw new InvalidOperationException("整合包暂存状态无效。");
        var profile = JsonNode.Parse(_profile) as JsonObject ?? throw new InvalidDataException("实例 JSON 无效。");
        Directory.CreateDirectory(_settings);
        // 独立设置先保留名称；已有实例/设置均不覆盖，提交期间冲突则安全失败。
        var name = _name;
        for (var i = 2; Directory.Exists(SafePaths.ResolveFile(_versions, name))
             || File.Exists(SafePaths.ResolveFile(_versions, name))
             || File.Exists(SafePaths.ResolveFile(_settings, name + ".json")); i++)
            name = _name + "-" + i;
        var target = SafePaths.ResolveFile(_versions, name);
        using var instance = InstanceOperationGate.Enter(InstanceOperationGate.Kind.Use, target);
        var settings = SafePaths.ResolveFile(_settings, name + ".json");
        var ownsSettings = false;
        try
        {
            profile["id"] = name;
            AtomicFile.WriteText(Path.Combine(DirectoryPath, name + ".json"), profile.ToJsonString());
            if (name != Id) File.Delete(Path.Combine(DirectoryPath, Id + ".json"));
            var jar = Path.Combine(DirectoryPath, Id + ".jar");
            if (File.Exists(jar)) File.Move(jar, Path.Combine(DirectoryPath, name + ".jar"));
            using (var file = new FileStream(settings, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsSettings = true;
                JsonSerializer.Serialize(file, new InstanceSettings { VersionIsolation = true });
                file.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(DirectoryPath, target);
            _committed = true;
            return name;
        }
        catch
        {
            if (ownsSettings) File.Delete(settings);
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var path in _temporaryDirectories)
        {
            if (_committed && path == DirectoryPath) continue;
            try
            {
                SafePaths.ResolveFile(path, ".mtl-probe");
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) { AppLog.Error(ex, "cleanup staged pack instance"); }
        }
    }
}
