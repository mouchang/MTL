using System.IO;
using System.Net;
using System.Net.Http;

namespace MutsumiLauncher.Services;

/// <summary>二进制响应协议边界。不读取正文，不修改文件或源状态。</summary>
internal static class DownloadResponseRules
{
    private static bool Encoded(HttpResponseMessage response) => response.Content.Headers.ContentEncoding
        .Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase));

    internal static long? HeadSize(HttpResponseMessage response) => response.StatusCode == HttpStatusCode.OK && !Encoded(response)
        ? response.Content.Headers.ContentLength : null;

    internal static long? ProbeSize(HttpResponseMessage response)
    {
        var range = response.Content.Headers.ContentRange;
        return response.StatusCode == HttpStatusCode.PartialContent && !Encoded(response)
            && range is { Unit: "bytes", From: 0, To: 0, Length: > 0 }
            && (response.Content.Headers.ContentLength is null or 1) ? range.Length : null;
    }

    internal static long? Full(HttpResponseMessage response, long? expectedSize)
    {
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("完整下载必须返回 HTTP 200。");
        if (Encoded(response)) throw new InvalidDataException("下载响应不允许内容压缩编码。");
        var declared = response.Content.Headers.ContentLength;
        if (expectedSize is >= 0 && declared is >= 0 && declared != expectedSize)
            throw new InvalidDataException($"内容长度不符：{declared}/{expectedSize}");
        return declared ?? expectedSize;
    }

    internal static void Piece(HttpResponseMessage response, long start, long end, long total)
    {
        if (response.StatusCode == HttpStatusCode.OK) throw new RangeNotSupportedException("服务器忽略 Range，返回 200");
        response.EnsureSuccessStatusCode();
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || range is null || range.Unit != "bytes"
            || range.From != start || range.To != end || range.Length != total
            || response.Content.Headers.ContentLength is { } length && length != end - start + 1 || Encoded(response))
            throw new RangeNotSupportedException("服务器返回错误的 Content-Range 或编码。");
    }

    internal static void Report(IProgress<DownloadProgress>? progress, DownloadProgress value)
    {
        // 观察者异常不是网络/文件失败，尤其不能把已经原子提交的文件重试为失败。
        try { progress?.Report(value); }
        catch (Exception ex) { AppLog.Error(ex, "download progress observer"); }
    }
}
