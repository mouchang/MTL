namespace MutsumiLauncher.Services;

/// <summary>安装器与启动共用元数据优先的 Java 要求和选择规则。</summary>
public static class JavaSelector
{
    public static async Task<JavaRuntime?> PickAsync(string gameVersion,
        CancellationToken cancellationToken = default, VersionDetail? detail = null,
        IProgress<InstallProgress>? progress = null, string? preferredPath = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var required = RequiredMajor(gameVersion, detail?.JavaVersion?.MajorVersion);
        if (!string.IsNullOrWhiteSpace(preferredPath))
        {
            var preferred = await JavaDetector.ProbeAsync(preferredPath, "配置", cancellationToken, execute: true);
            if (preferred is null || preferred.Major < required)
                throw new InvalidOperationException($"配置的 Java 无法运行或低于所需 Java {required}，请更换或选择自动。");
            return preferred;
        }
        var runtimes = await JavaDetector.DetectAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var candidate in runtimes.Where(r => r.Major >= required).OrderBy(r => r.Major))
        {
            var verified = await JavaDetector.ProbeAsync(candidate.ExecutablePath, candidate.Source, cancellationToken, execute: true);
            if (verified?.Major >= required) return verified;
        }
        return await JavaRuntimeService.EnsureAsync(required, progress, cancellationToken);
    }

    internal static JavaRuntime? Select(IEnumerable<JavaRuntime> runtimes, int required)
        => runtimes.Where(r => r.Major >= required).OrderBy(r => r.Major).FirstOrDefault();

    public static int RequiredMajor(string gameVersion, int? declared = null)
    {
        if (declared is > 0) return declared.Value;
        var text = gameVersion?.Trim() ?? "";
        var parts = text.Split('.');
        if (parts.Length >= 2 && parts[0] == "1" && int.TryParse(parts[1], out var minor))
        {
            if (minor >= 21) return 21;
            if (minor == 20)
            {
                if (parts.Length >= 3 && int.TryParse(parts[2], out var patch) && patch >= 5) return 21;
                return 17;
            }
            if (minor >= 18) return 17;
            if (minor == 17) return 16;
            return 8;
        }
        // 快照/自定义名称没有可可靠推断的语义，优先由调用方提供元数据/真实基础版本。
        return 21;
    }
}
