using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace MutsumiLauncher.Services;

internal sealed class ConfigurationPersistenceException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>有效配置原子写入及加密隔离损坏文件；不静默用默认值覆盖损坏配置。</summary>
internal static class ConfigurationStore
{
    internal static string RecoveryPath(string path) => path + ".recovery.json";

    internal static T Load<T>(string path, Action<T> validate, Func<string, bool>? confirmRecovery = null) where T : new()
    {
        T Read(string file)
        {
            var value = JsonSerializer.Deserialize<T>(File.ReadAllText(file))
                        ?? throw new JsonException("配置不能为 null。");
            validate(value);
            return value;
        }
        try { return Read(path); }
        catch (Exception ex) when ((ex is FileNotFoundException or DirectoryNotFoundException)
                                   && !File.Exists(RecoveryPath(path))) { return new T(); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            var recovery = RecoveryPath(path);
            T recovered;
            try { recovered = Read(recovery); }
            catch (Exception recoveryError) when (recoveryError is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                throw new ConfigurationPersistenceException($"配置无法读取，已保留原文件，未使用默认配置覆盖。\n{path}\n没有可用的恢复快照，请修复配置或从自己的备份恢复。", ex);
            }
            if (confirmRecovery?.Invoke($"配置损坏：{path}\n可从经过验证的快照恢复：{recovery}\n恢复可能回到上次保存的状态。是否恢复？") != true)
                throw new ConfigurationPersistenceException($"已停止加载配置，原文件未修改：{path}", ex);

            try
            {
                // 在备份/写入前先序列化：DPAPI 不可用时原文件仍保持原样。
                var json = JsonSerializer.Serialize(recovered, new JsonSerializerOptions { WriteIndented = true });

                // 原文件可能包含旧版明文凭据，隔离副本整体用当前用户 DPAPI 加密。
                if (File.Exists(path))
                {
                    var quarantine = path + ".corrupt-" + Guid.NewGuid().ToString("N") + ".dpapi";
                    AtomicFile.WriteText(quarantine, SecretProtection.Protect(File.ReadAllText(path)));
                }
                AtomicFile.WriteText(path, json);
                return recovered;
            }
            catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException or CryptographicException)
            {
                throw new ConfigurationPersistenceException($"无法写入恢复配置，原文件和恢复快照未更改。\n{path}\n{writeError.Message}", writeError);
            }
        }
    }

    internal static void Write(string path, string json)
    {
        // 快照来自新序列化结果（令牌已加密），从不复制旧版明文配置作为备份。
        AtomicFile.WriteText(path, json);
        Snapshot(path, json);
    }

    internal static void Snapshot(string path, string json)
    {
        try { AtomicFile.WriteText(RecoveryPath(path), json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 主文件已提交，不能把这次保存误报为未提交。旧恢复快照仍可用。
            AppLog.Error(ex, "configuration recovery snapshot (主配置已保存)");
        }
    }
}
