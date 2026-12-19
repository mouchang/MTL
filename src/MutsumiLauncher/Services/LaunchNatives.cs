using System.IO;
using System.IO.Compression;

namespace MutsumiLauncher.Services;

/// <summary>先预检全部native包，再按条目原子替换；错误不吞掉，不直接截断旧DLL或硬链接目标。</summary>
internal static class LaunchNatives
{
    internal static void Extract(IReadOnlyList<string> jars, string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        foreach (var jar in jars) { using var archive = ZipFile.OpenRead(jar); SafeArchive.Validate(archive); }
        foreach (var jar in jars)
        {
            token.ThrowIfCancellationRequested(); using var archive = ZipFile.OpenRead(jar);
            foreach (var entry in archive.Entries)
            {
                if (!entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                token.ThrowIfCancellationRequested();
                var name = SafePaths.FileName(entry.Name); var target = SafePaths.ResolveFile(directory, name);
                Directory.CreateDirectory(directory); var temp = SafePaths.ResolveFile(directory, ".mtl-native-" + Guid.NewGuid().ToString("N"));
                try
                {
                    using (var source = entry.Open())
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        var buffer = new byte[81920]; long length = 0; int read;
                        while ((read = source.Read(buffer)) > 0)
                        {
                            token.ThrowIfCancellationRequested(); length += read;
                            if (length > entry.Length || length > SafeArchive.MaxEntryBytes) throw new InvalidDataException("native 内容超出声明大小。");
                            output.Write(buffer, 0, read);
                        }
                        if (length != entry.Length) throw new InvalidDataException("native 内容不完整。");
                    }
                    token.ThrowIfCancellationRequested(); SafePaths.ResolveFile(directory, name); File.Move(temp, target, overwrite: true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }
    }
}
