using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MutsumiLauncher.Services;

public sealed record SignedUpdateManifest(int SchemaVersion, string Version, string FileName, long Size, string Sha256);

/// <summary>信任根只来自程序集内置公钥，不能由配置、代理或下载的清单覆盖。</summary>
public static class UpdateTrust
{
    public const string ManifestName = "update-manifest.json";
    public const string SignatureName = "update-manifest.sig";

    public static string ValidateVersion(string version)
    {
        if (version.Length > 100 || !Regex.IsMatch(version,
                @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z",
                RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
            throw new InvalidDataException("更新版本号格式无效。");
        return version;
    }

    public static SignedUpdateManifest VerifyManifest(byte[] json, byte[] signature, string version)
    {
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("MutsumiLauncher.UpdatePublicKey.pem")
            ?? throw new InvalidOperationException("此构建未配置更新签名公钥，已禁止自动安装。");
        using var reader = new StreamReader(stream);
        return VerifyManifest(json, signature, version, reader.ReadToEnd());
    }

    internal static SignedUpdateManifest VerifyManifest(byte[] json, byte[] signature, string version, string publicKey)
    {
        ValidateVersion(version);
        if (json.Length > 64 * 1024 || signature.Length > 1024)
            throw new InvalidDataException("更新签名清单过大。");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKey);
        if (rsa.KeySize < 3072 || !rsa.VerifyData(json, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new CryptographicException("更新清单签名无效，已阻止安装。请勿运行该安装包。");

        var manifest = JsonSerializer.Deserialize<SignedUpdateManifest>(json)
                       ?? throw new InvalidDataException("更新清单为空。");
        if (manifest.SchemaVersion != 1 || manifest.Version != version
            || manifest.FileName != $"MutsumiLauncher-{version}-Setup.exe"
            || manifest.Size is <= 0 or > 2L * 1024 * 1024 * 1024
            || manifest.Sha256 is null || !Regex.IsMatch(manifest.Sha256, @"\A[0-9a-fA-F]{64}\z"))
            throw new InvalidDataException("更新清单与目标版本不符，已阻止安装。");
        return manifest;
    }

    public static void VerifyInstaller(Stream stream, SignedUpdateManifest manifest)
    {
        if (stream.Length != manifest.Size)
            throw new InvalidDataException("更新安装包大小不符，已阻止安装。");
        stream.Position = 0;
        var hash = SHA256.HashData(stream);
        if (!CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(manifest.Sha256)))
            throw new CryptographicException("更新安装包 SHA-256 校验失败，已阻止安装。");
    }
}
