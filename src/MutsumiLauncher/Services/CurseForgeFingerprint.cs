using System.Buffers.Binary;
using System.IO;

namespace MutsumiLauncher.Services;

public static class CurseForgeFingerprint
{
    public static uint OfFile(string path)
    {
        try { return Compute(path, default); }
        catch (Exception ex) { AppLog.Error(ex, "fingerprint " + Path.GetFileName(path)); return 0; }
    }
    internal static uint Compute(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        var buffer = new byte[81920]; uint length = 0; int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            for (var i = 0; i < read; i++) if (!Whitespace(buffer[i])) length++;
        }
        stream.Position = 0;
        const uint m = 0x5bd1e995; var h = 1u ^ length; var block = new byte[4]; var filled = 0;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            for (var i = 0; i < read; i++)
            {
                var value = buffer[i]; if (Whitespace(value)) continue;
                block[filled++] = value; if (filled < 4) continue;
                var k = BinaryPrimitives.ReadUInt32LittleEndian(block); k *= m; k ^= k >> 24; k *= m;
                h *= m; h ^= k; filled = 0;
            }
        }
        if (filled > 0)
        {
            uint tail = 0; for (var i = 0; i < filled; i++) tail |= (uint)block[i] << (8 * i);
            h ^= tail; h *= m;
        }
        h ^= h >> 13; h *= m; h ^= h >> 15;
        token.ThrowIfCancellationRequested(); return h;
    }
    private static bool Whitespace(byte value) => value is 0x09 or 0x0A or 0x0D or 0x20;
}
