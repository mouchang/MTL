using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MutsumiLauncher.Services;

if (args.Length == 2 && args[0].StartsWith("--fixture-game-", StringComparison.Ordinal))
    return await GameProcessTests.RunFixtureAsync(args[0], args[1]);
if (args.Length == 2 && args[0].StartsWith("--fixture-", StringComparison.Ordinal))
{
    await InstallationReliabilityTests.RunFixtureAsync(args[0], args[1]);
    return 0;
}

// 零 NuGet 的可执行回归测试。只访问独立临时目录，不读取真实配置/账号/游戏数据。
var root = Path.Combine(Environment.GetEnvironmentVariable("MTL_TEST_TEMP") ?? Path.GetTempPath(),
    "MTL-security-tests-" + Guid.NewGuid().ToString("N"));
var memoryOnly = args.Contains("--memory-only", StringComparer.Ordinal);
if (!memoryOnly) Directory.CreateDirectory(root);
var passed = 0;
var failed = 0;
var results = new List<string>();
void Check(string name, Action action)
{
    try { action(); passed++; results.Add("PASS " + name); Console.WriteLine(results[^1]); }
    catch (Exception ex) { failed++; results.Add($"FAIL {name}: {ex.GetType().Name}: {ex.Message}"); Console.Error.WriteLine(results[^1]); }
}
void Assert(bool condition) { if (!condition) throw new InvalidOperationException("断言失败"); }
void Reject(Action action)
{
    try { action(); }
    catch (Exception ex) when (ex is InvalidDataException or CryptographicException or FormatException or InvalidOperationException) { return; }
    throw new Exception("危险输入未被拒绝");
}
ZipArchive Archive(params string[] names)
{
    var memory = new MemoryStream();
    using (var writer = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        foreach (var name in names)
        {
            using var text = new StreamWriter(writer.CreateEntry(name).Open());
            text.Write("test");
        }
    memory.Position = 0;
    return new ZipArchive(memory, ZipArchiveMode.Read);
}

try
{
    if (!memoryOnly) ReliabilityTests.Run(root, Check);
    TaskAndUpdateTests.Run(root, Check, memoryOnly);
    SaveReliabilityTests.Run(root, Check, memoryOnly);
    BoundaryTests.Run(root, Check, memoryOnly);
    NetworkReliabilityTests.Run(root, Check, memoryOnly);
    InstallationReliabilityTests.Run(root, Check, memoryOnly);
    UiInfrastructureTests.Run(root, Check, memoryOnly);
    ModDiscoveryTests.Run(Check);
    ModOperationTests.Run(root, Check, memoryOnly);
    SettingsWorkflowTests.Run(root, Check, memoryOnly);
    ResourceWorkflowTests.Run(Check);
    ResourcePresentationTests.Run(Check);
    VersionWorkflowTests.Run(root, Check, memoryOnly);
    ModDirectoryTests.Run(root, Check, memoryOnly);
    ResourceCatalogTests.Run(root, Check, memoryOnly);
    ResourceSearchTests.Run(Check);
    DownloadPolicyTests.Run(root, Check, memoryOnly);
    CurseForgeClientTests.Run(root, Check, memoryOnly);
    PackImportTests.Run(root, Check, memoryOnly);
    ModpackExportTests.Run(root, Check, memoryOnly);
    GameProcessTests.Run(root, Check, memoryOnly);
    LaunchPreparationTests.Run(root, Check, memoryOnly);
    ExternalSourceTests.Run(root, Check, memoryOnly);
    PatchNotesTests.Run(Check);
    ThemeCustomizationTests.Run(Check);
    VersionOrderingTests.Run(Check);
    Check("合法中文相对路径", () => Assert(SafePaths.ResolveFile(root, "mods/中文.jar").StartsWith(root)));
    foreach (var path in new[] { "../escape", "mods/../../escape", @"mods\..\escape", "C:/escape", @"C:escape", @"\\server\share\file", "/absolute", "mods/file:stream", "mods/CON.jar", "mods/CON .jar", "mods/LPT1.txt", "mods/a.", "mods/a ", "mods//a", "mods/./a", "mods/COM¹.txt", ".", "..", "" })
        Check("拒绝路径 " + path, () => Reject(() => SafePaths.ResolveFile(root, path)));
    Check("拒绝 API 返回目录作为文件名", () => Reject(() => SafePaths.FileName("../evil.jar")));
    Check("拒绝路径前缀碰撞", () => Reject(() => SafePaths.ResolveFile(root, "../" + Path.GetFileName(root) + "-other/a")));
    if (!memoryOnly) Check("拒绝文件符号链接", () =>
    {
        var outside = Path.Combine(root, "outside");
        File.WriteAllText(outside, "unchanged");
        var link = Path.Combine(root, "link");
        File.CreateSymbolicLink(link, outside);
        try { Reject(() => SafePaths.ResolveFile(root, "link")); }
        finally { File.Delete(link); }
        var outsideDir = Path.Combine(root, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        var directoryLink = Path.Combine(root, "directory-link");
        Directory.CreateSymbolicLink(directoryLink, outsideDir);
        try { Reject(() => SafePaths.ResolveFile(root, "directory-link/child")); }
        finally { Directory.Delete(directoryLink); }
    });
    if (!memoryOnly) Check("合法 overrides 解压", () =>
    {
        using var archive = Archive("overrides/config/test.txt");
        SafeArchive.Validate(archive);
        SafeArchive.Extract(archive, "overrides/", root, CancellationToken.None);
        Assert(File.ReadAllText(Path.Combine(root, "config", "test.txt")) == "test");
        using var unsafeArchive = Archive("overrides/config/test.txt", "overrides/../../escape.txt");
        Reject(() => SafeArchive.Extract(unsafeArchive, "overrides/", root, CancellationToken.None));
        Assert(File.ReadAllText(Path.Combine(root, "config", "test.txt")) == "test");
    });
    foreach (var path in new[] { "overrides/../../escape", "minecraft/../escape", "overrides/C:/bad", "overrides/config/NUL" })
        Check("拒绝压缩条目 " + path, () => { using var archive = Archive(path); Reject(() => SafeArchive.Validate(archive)); });
    Check("拒绝大小写重复条目", () => { using var archive = Archive("overrides/a", "overrides/A"); Reject(() => SafeArchive.Validate(archive)); });
    Check("拒绝 ZIP 符号链接", () =>
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
            zip.CreateEntry("overrides/link").ExternalAttributes = unchecked((int)0xA1FF0000);
        memory.Position = 0;
        using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
        Reject(() => SafeArchive.Validate(archive));
    });
    Check("拒绝 ZIP 解压总量超限", () =>
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
            for (var i = 0; i < 8; i++) zip.CreateEntry("overrides/huge-" + i);
        var data = memory.ToArray();
        // 伪造中央目录声明的解压长度，不实际分配大文件；安全预检必须在读取正文前拒绝。
        for (var i = 0; i < data.Length - 46; i++)
            if (BitConverter.ToUInt32(data, i) == 0x02014b50)
                BitConverter.GetBytes(3U * 1024 * 1024 * 1024).CopyTo(data, i + 24);
        using var input = new MemoryStream(data);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        Reject(() => SafeArchive.Validate(archive));
    });
    if (!memoryOnly) Check("解压取消不写文件", () =>
    {
        using var archive = Archive("overrides/cancel.txt");
        try { SafeArchive.Extract(archive, "overrides/", root, new CancellationToken(true)); throw new Exception(); }
        catch (OperationCanceledException) { Assert(!File.Exists(Path.Combine(root, "cancel.txt"))); }
    });
    Check("Modrinth 路径预校验", () =>
    {
        using var json = JsonDocument.Parse("[{\"path\":\"../bad\",\"downloads\":[\"https://example.com/a\"]}]");
        Reject(() => ModpackImporter.ValidateModrinthFiles(json.RootElement));
    });
    Check("Modrinth HTTPS 地址校验", () =>
    {
        using var json = JsonDocument.Parse("[{\"path\":\"mods/a.jar\",\"fileSize\":4,\"hashes\":{\"sha1\":\"0000000000000000000000000000000000000000\"},\"downloads\":[\"http://example.com/a\"]}]");
        Reject(() => ModpackImporter.ValidateModrinthFiles(json.RootElement));
    });
    Check("合法 Modrinth 清单", () =>
    {
        using var json = JsonDocument.Parse("[{\"path\":\"mods/a.jar\",\"fileSize\":4,\"hashes\":{\"sha1\":\"0000000000000000000000000000000000000000\"},\"downloads\":[\"https://example.com/a\"]}]");
        ModpackImporter.ValidateModrinthFiles(json.RootElement);
    });
    Check("注册凭据及 URL 编码脱敏", () =>
    {
        LogRedactor.Register("fixture-secret+/123");
        var redacted = LogRedactor.Redact("fixture-secret+/123 " + Uri.EscapeDataString("fixture-secret+/123"));
        Assert(!redacted.Contains("fixture-secret"));
    });
    foreach (var text in new[] { "--accessToken abc-secret", "access_token=abc-secret&x=1", "\"RefreshToken\": \"abc-secret\"", "Authorization: Bearer abc-secret", "https://user:abc-secret@example.com", "password='abc-secret'" })
        Check("日志字段脱敏 " + text.Split(' ')[0], () => Assert(!LogRedactor.Redact(text).Contains("abc-secret")));
    Check("DPAPI 往返", () => Assert(SecretProtection.Unprotect(SecretProtection.Protect("fixture-only-secret")) == "fixture-only-secret"));
    Check("旧明文可读并加密迁移", () =>
    {
        var account = JsonSerializer.Deserialize<Account>("{\"AccessToken\":\"fixture-access-token\",\"RefreshToken\":\"fixture-refresh-token\"}")!;
        Assert(account.AccessToken == "fixture-access-token");
        var json = JsonSerializer.Serialize(account);
        Assert(!json.Contains("fixture-access-token") && !json.Contains("fixture-refresh-token") && json.Contains(SecretProtection.Prefix));
        Assert(JsonSerializer.Deserialize<Account>(json)!.RefreshToken == "fixture-refresh-token");
    });
    Check("坏密文不丢弃账号资料", () =>
    {
        var account = JsonSerializer.Deserialize<Account>("{\"Name\":\"fixture\",\"AccessToken\":\"dpapi:v1:invalid\"}")!;
        Assert(account.Name == "fixture" && account.AccessToken.Length == 0);
    });
    Check("Modrinth 令牌也加密", () =>
    {
        var config = new AppConfig { ModrinthToken = "fixture-modrinth-token" };
        var json = JsonSerializer.Serialize(config);
        Assert(!json.Contains("fixture-modrinth-token") && json.Contains(SecretProtection.Prefix));
        Assert(JsonSerializer.Deserialize<AppConfig>(json)!.ModrinthToken == "fixture-modrinth-token");
    });
    using var key = RSA.Create(3072);
    var installer = Encoding.UTF8.GetBytes("fixture installer, never executable");
    var manifest = new SignedUpdateManifest(1, "1.2.3", "MutsumiLauncher-1.2.3-Setup.exe", installer.Length, Convert.ToHexString(SHA256.HashData(installer)));
    var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
    var signature = key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    var publicKey = key.ExportSubjectPublicKeyInfoPem();
    Check("有效清单签名", () => Assert(UpdateTrust.VerifyManifest(bytes, signature, "1.2.3", publicKey) == manifest));
    Check("拒绝被篡改清单", () => Reject(() => UpdateTrust.VerifyManifest(JsonSerializer.SerializeToUtf8Bytes(manifest with { Size = 1 }), signature, "1.2.3", publicKey)));
    Check("拒绝被篡改签名", () => { var bad = signature.ToArray(); bad[0] ^= 1; Reject(() => UpdateTrust.VerifyManifest(bytes, bad, "1.2.3", publicKey)); });
    Check("拒绝超大签名清单", () => Reject(() => UpdateTrust.VerifyManifest(new byte[65537], signature, "1.2.3", publicKey)));
    Check("拒绝签名清单错误文件名", () =>
    {
        var bad = JsonSerializer.SerializeToUtf8Bytes(manifest with { FileName = "other.exe" });
        Reject(() => UpdateTrust.VerifyManifest(bad, key.SignData(bad, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), "1.2.3", publicKey));
    });
    Check("拒绝未知签名密钥", () => { using var other = RSA.Create(3072); Reject(() => UpdateTrust.VerifyManifest(bytes, signature, "1.2.3", other.ExportSubjectPublicKeyInfoPem())); });
    Check("拒绝跨版本签名重放", () => Reject(() => UpdateTrust.VerifyManifest(bytes, signature, "1.2.4", publicKey)));
    Check("拒绝版本号路径注入", () => Reject(() => UpdateTrust.ValidateVersion("../../bad")));
    Check("安装包 SHA256 校验", () => { using var stream = new MemoryStream(installer); UpdateTrust.VerifyInstaller(stream, manifest); });
    Check("拒绝同大小安装包篡改", () => { var changed = installer.ToArray(); changed[0] ^= 1; using var stream = new MemoryStream(changed); Reject(() => UpdateTrust.VerifyInstaller(stream, manifest)); });
    Check("拒绝截断安装包", () => { using var stream = new MemoryStream(installer[..^1]); Reject(() => UpdateTrust.VerifyInstaller(stream, manifest)); });
    Check("拒绝未经验证直接执行", () => Reject(() => UpdateService.InstallAndExit(Path.Combine(root, "never.exe"))));
}
finally
{
    if (!memoryOnly) Directory.Delete(root, recursive: true);
}
if (memoryOnly) Console.WriteLine("SKIPPED filesystem tests (--memory-only); run full suite on Windows before release.");
Console.WriteLine($"Security tests: {passed} passed, {failed} failed");
var report = Array.IndexOf(args, "--report");
if (report >= 0 && report + 1 < args.Length)
    File.WriteAllLines(args[report + 1], results.Append($"Security tests: {passed} passed, {failed} failed"));
return failed == 0 ? 0 : 1;