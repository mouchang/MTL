using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MutsumiLauncher.Services;

/// <summary>单个实例（版本）的启动设置。null 表示跟随全局设置。</summary>
public sealed class InstanceSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    [JsonPropertyName("javaPath")]
    public string? JavaPath { get; set; }

    [JsonPropertyName("memoryMb")]
    public int MemoryMb { get; set; }

    [JsonPropertyName("versionIsolation")]
    public bool? VersionIsolation { get; set; }

    public static string Dir => Path.Combine(GamePaths.Root, "instances");

    public static string FileFor(string version)
        => SafePaths.ResolveFile(Dir, SafePaths.FileName(version) + ".json");

    public string EffectiveJavaPath
        => JavaPath ?? AppConfig.Current.JavaPath;

    /// <summary>
    /// 实际下发给 JVM 的内存：&gt; 0 自定义，&lt; 0 自动（不指定 -Xmx，由 JVM 决定），0 跟随全局。
    /// </summary>
    public int EffectiveMemoryMb
        => MemoryMb switch
        {
            > 0 => MemoryMb,
            < 0 => 0,
            _ => AppConfig.Current.EffectiveMemoryMb,
        };

    public bool EffectiveIsolation
        => VersionIsolation ?? AppConfig.Current.VersionIsolation;

    public static InstanceSettings Load(string version)
    {
        return ConfigurationStore.Load<InstanceSettings>(FileFor(version), _ => { }, AppConfig.ConfirmRecovery);
    }

    public void Save(string version)
    {
        try
        {
            ConfigurationStore.Write(FileFor(version), JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "save instance settings");
            throw new ConfigurationPersistenceException("实例设置未保存：" + ex.Message, ex);
        }
    }

    public static void Delete(string version)
    {
        try
        {
            var path = FileFor(version);
            if (File.Exists(path)) File.Delete(path);

            // 没改过设置的实例（导入的 / 刚下载的）没有 instances 目录，
            // File.Delete(不存在的路径) 会抛 DirectoryNotFoundException，所以先判断再删。
            var recovery = ConfigurationStore.RecoveryPath(path);
            if (File.Exists(recovery)) File.Delete(recovery);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "delete instance settings");
            throw new ConfigurationPersistenceException("实例设置删除未完成：" + ex.Message, ex);
        }
    }

    public static void Rename(string oldName, string newName)
    {
        try
        {
            var from = FileFor(oldName);
            var to = FileFor(newName);
            if (File.Exists(to) || File.Exists(ConfigurationStore.RecoveryPath(to)))
                throw new IOException("目标实例已有设置，未覆盖。");
            var moved = false;
            try
            {
                if (File.Exists(from)) { File.Move(from, to); moved = true; }
                if (File.Exists(ConfigurationStore.RecoveryPath(from)))
                    File.Move(ConfigurationStore.RecoveryPath(from), ConfigurationStore.RecoveryPath(to));
            }
            catch
            {
                if (moved) File.Move(to, from);
                throw;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "rename instance settings");
            throw new ConfigurationPersistenceException("实例设置改名未完成：" + ex.Message, ex);
        }
    }

}
