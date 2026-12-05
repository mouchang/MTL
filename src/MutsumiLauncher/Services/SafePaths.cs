using System.IO;

namespace MutsumiLauncher.Services;

/// <summary>处理不可信清单路径；不允许 Windows 路径别名或穿过目录联接。</summary>
public static class SafePaths
{
    public static string ResolveFile(string root, string relative)
    {
        ValidateRelative(relative);
        var fullRoot = Path.GetFullPath(root);
        var target = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', '\\')));
        var prefix = Path.TrimEndingDirectorySeparator(fullRoot) + Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("文件路径超出目标目录。");

        // 检查包括 root 在内的全部已有祖先，拒绝指向外部的 junction、符号链接和文件链接。
        for (string? current = target; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("不允许通过目录联接或符号链接写入文件。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }

        return target;
    }

    public static string FileName(string value)
    {
        ValidateRelative(value);
        if (value.Contains('/') || value.Contains('\\'))
            throw new InvalidDataException("需要文件名，不能包含目录。");
        return value;
    }

    public static void ValidateRelative(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            throw new InvalidDataException("必须提供相对文件路径。");

        foreach (var part in relative.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')
                || part.Any(c => c < 32 || "<>:\"|?*".Contains(c)))
                throw new InvalidDataException("文件路径包含不安全的名称。");

            var stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CLOCK$" or "CONIN$" or "CONOUT$"
                || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT"))
                    && "123456789¹²³".Contains(stem[3])))
                throw new InvalidDataException("文件路径包含 Windows 保留名称。");
        }
    }
}
