using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MutsumiLauncher.Services;

/// <summary>Windows 当前用户 DPAPI；失败时绝不降级写明文。不需要第三方包。</summary>
public static class SecretProtection
{
    public const string Prefix = "dpapi:v1:";

    public static string Protect(string value)
    {
        if (value.Length == 0) return value;
        return Prefix + Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(value), protect: true));
    }

    public static string Unprotect(string value)
    {
        if (!value.StartsWith(Prefix, StringComparison.Ordinal)) return value; // 兼容旧明文，加载后立即迁移
        return Encoding.UTF8.GetString(Transform(Convert.FromBase64String(value[Prefix.Length..]), protect: false));
    }

    private static byte[] Transform(byte[] bytes, bool protect)
    {
        var input = new Blob { Length = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        Blob output = default;
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            var ok = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new CryptographicException("Windows 无法保护或读取凭据。", new Win32Exception(Marshal.GetLastWin32Error()));
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            for (var i = 0; i < input.Length; i++) Marshal.WriteByte(input.Data, i, 0);
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero)
            {
                for (var i = 0; i < output.Length; i++) Marshal.WriteByte(output.Data, i, 0);
                LocalFree(output.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}

/// <summary>内存仍使用明文令牌，JSON 中只写 DPAPI 密文。</summary>
public sealed class ProtectedSecretConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var stored = reader.GetString() ?? string.Empty;
        try
        {
            var secret = SecretProtection.Unprotect(stored);
            LogRedactor.Register(secret);
            return secret;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // 换机器/Windows 用户时不能解密：只清空该凭据，不丢弃其它配置，重新登录即可。
            AppLog.Info("无法解密本地凭据，请重新登录或重新设置令牌。");
            return string.Empty;
        }
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        LogRedactor.Register(value);
        writer.WriteStringValue(SecretProtection.Protect(value));
    }
}
