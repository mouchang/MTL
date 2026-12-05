using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MutsumiLauncher.Services;

// 私钥只写当前用户 DPAPI 密文；签名过程从不把私钥输出到日志。
var stage = "参数检查";
try
{
    if (args is ["diagnose"])
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        Console.WriteLine($"User: {identity.Name}");
        Console.WriteLine($"SID: {identity.User?.Value}");
        Console.WriteLine($"Elevated: {new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)}");
        Console.WriteLine($"LocalAppData: {Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)}");
        Console.WriteLine($"Temp: {Path.GetTempPath()}");
        Console.WriteLine($"Executable: {Environment.ProcessPath}");
        Console.WriteLine($"Restricted token: {TokenDiagnostics.IsTokenRestricted(identity.AccessToken.DangerousGetHandle())}");
        Console.WriteLine($"AppContainer: {TokenDiagnostics.ReadInt(identity.AccessToken.DangerousGetHandle(), 29)}");
        Console.WriteLine($"Elevation type: {TokenDiagnostics.ReadInt(identity.AccessToken.DangerousGetHandle(), 18)}");
    }
    else if (args is ["probe-write", var probeRoot])
    {
        stage = "创建独立测试目录";
        var directory = Path.Combine(Path.GetFullPath(probeRoot), "mtl-write-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            stage = "写入测试文件";
            var file = Path.Combine(directory, "probe.txt");
            File.WriteAllText(file, "MTL write probe");
            Console.WriteLine("普通目录和文件写入成功。");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
    else if (args is ["keygen", var privatePath, var publicPath])
    {
        if (File.Exists(privatePath) || File.Exists(publicPath))
            throw new InvalidOperationException("目标密钥文件已存在，拒绝覆盖。密钥轮换需要单独安排。");
        stage = "创建私钥目录";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(privatePath))!);
        stage = "创建公钥目录";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(publicPath))!);
        stage = "生成并保护私钥";
        using var key = RSA.Create(3072);
        var protectedKey = SecretProtection.Protect(key.ExportPkcs8PrivateKeyPem());
        stage = "写入加密私钥";
        using (var privateFile = new FileStream(privatePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(privateFile))
            writer.Write(protectedKey);
        stage = "写入公钥";
        using (var publicFile = new FileStream(publicPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(publicFile, new UTF8Encoding(false)))
            writer.Write(key.ExportSubjectPublicKeyInfoPem());
        Console.WriteLine("已生成 RSA-3072 密钥；私钥已使用当前 Windows 用户 DPAPI 加密。请妥善备份。");
    }
    else if (args is ["configure-github-key", var keyPath, var repo])
    {
        stage = "检查 GitHub CLI";
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory.Trim('"'), "gh.exe"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI", "gh.exe"));
        var gh = candidates.FirstOrDefault(File.Exists);
        if (gh is null)
        {
            Console.Error.WriteLine("未找到 GitHub CLI (gh.exe)。请先从 https://cli.github.com/ 安装，然后运行 gh auth login 登录，再重试。Chrome 登录不能代替 CLI 登录。");
            return 2;
        }
        var authInfo = new System.Diagnostics.ProcessStartInfo(gh) { UseShellExecute = false };
        authInfo.ArgumentList.Add("auth");
        authInfo.ArgumentList.Add("status");
        authInfo.ArgumentList.Add("--hostname");
        authInfo.ArgumentList.Add("github.com");
        using (var auth = System.Diagnostics.Process.Start(authInfo))
        {
            auth?.WaitForExit();
            if (auth is null || auth.ExitCode != 0)
            {
                Console.Error.WriteLine("GitHub CLI 尚未有效登录。请先运行 gh auth login，再重试；尚未读取私钥或上传 Secret。");
                return 2;
            }
        }
        stage = "读取并验证本地签名密钥";
        if (!System.Text.RegularExpressions.Regex.IsMatch(repo, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
            throw new InvalidOperationException("仓库名格式无效。");
        var pem = SecretProtection.Unprotect(File.ReadAllText(keyPath));
        using var key = RSA.Create();
        key.ImportFromPem(pem);
        // 上传前确认私钥与当前内置公钥匹配。
        var json = JsonSerializer.SerializeToUtf8Bytes(new SignedUpdateManifest(1, "0.0.0", "MutsumiLauncher-0.0.0-Setup.exe", 1, new string('0', 64)));
        UpdateTrust.VerifyManifest(json, key.SignData(json, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), "0.0.0");
        stage = "上传 GitHub Actions Secret";
        var info = new System.Diagnostics.ProcessStartInfo(gh) { UseShellExecute = false, RedirectStandardInput = true };
        foreach (var arg in new[] { "secret", "set", "MTL_UPDATE_SIGNING_KEY", "--repo", repo }) info.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(info) ?? throw new InvalidOperationException("无法启动 GitHub CLI。");
        process.StandardInput.Write(pem);
        process.StandardInput.Close();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException("GitHub Secret 配置失败。");
        Console.WriteLine("GitHub Actions Secret 已配置；未在终端输出私钥。");
    }
    else if (args.Length is 4 or 5 && args[0] == "sign")
    {
        var version = UpdateTrust.ValidateVersion(args[1]);
        var installer = Path.GetFullPath(args[2]);
        var output = Path.GetFullPath(args[3]);
        if (Path.GetFileName(installer) != $"MutsumiLauncher-{version}-Setup.exe")
            throw new InvalidDataException("安装器文件名与版本号不符。");
        var pem = args.Length == 5
            ? SecretProtection.Unprotect(File.ReadAllText(args[4]))
            : Environment.GetEnvironmentVariable("MTL_UPDATE_SIGNING_KEY");
        if (string.IsNullOrWhiteSpace(pem)) throw new InvalidOperationException("缺少发布私钥。");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        if (rsa.KeySize < 3072) throw new CryptographicException("发布密钥至少需要 RSA-3072。");
        using var file = File.OpenRead(installer);
        var manifest = new SignedUpdateManifest(1, version, Path.GetFileName(installer), file.Length,
            Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant());
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var signature = rsa.SignData(json, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        // 必须与本构建内置的公钥匹配，否则 CI 不能产出不可更新的版本。
        UpdateTrust.VerifyManifest(json, signature, version);
        Directory.CreateDirectory(output);
        File.WriteAllBytes(Path.Combine(output, UpdateTrust.ManifestName), json);
        File.WriteAllBytes(Path.Combine(output, UpdateTrust.SignatureName), signature);
        Console.WriteLine("更新清单已签名，并通过内置公钥验证。");
    }
    else
    {
        Console.Error.WriteLine("用法：keygen <DPAPI私钥路径> <公钥PEM路径> | sign <版本> <安装器> <输出目录> [DPAPI私钥路径] | configure-github-key <DPAPI私钥路径> <owner/repo> | diagnose | probe-write <测试根目录>");
        return 2;
    }
    return 0;
}
catch (Exception ex)
{
    // 不输出异常详情/参数，密码库解析错误可能含敏感输入。
    Console.Error.WriteLine($"安全工具失败：{stage}（{ex.GetType().Name}），请检查路径、版本、密钥和运行用户。");
    if (ex is UnauthorizedAccessException)
        Console.Error.WriteLine($"操作系统信息：{ex.Message} (HRESULT: 0x{ex.HResult:X8})");
    if (ex is System.ComponentModel.Win32Exception win32)
        Console.Error.WriteLine($"无法启动所需程序，Windows 错误码：{win32.NativeErrorCode}。请检查 GitHub CLI 安装、PATH 和程序运行权限。");
    return 1;
}

internal static class TokenDiagnostics
{
    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static extern bool IsTokenRestricted(IntPtr token);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass,
        out int information, int length, out int returned);

    internal static string ReadInt(IntPtr token, int informationClass)
        => GetTokenInformation(token, informationClass, out var value, 4, out _)
            ? value.ToString() : "unavailable";
}
