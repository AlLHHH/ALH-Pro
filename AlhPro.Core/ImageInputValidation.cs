using System;
using System.IO;

namespace AlhPro.Core;

/// <summary>
/// 输入图片结构完整性校验（只查文件头/结束标记，不按画面内容猜）。
///
/// 背景：被截断的 JPEG 往往仍能被 GDI+/ffprobe 读出宽高，但解码器会把缺失的下半部分
/// 补成纯灰，引擎随后 exit=0 正常退出 —— 用户拿到的是一张"下半部灰"的成品。
/// 这里在进入超分之前按魔数识别 JPEG/PNG，并确认文件里确实存在结束标记：
///   JPEG → FFD9（EOI）
///   PNG  → IEND + CRC
/// 找不到就抛中文 InvalidOperationException；BMP/TIF/GIF/WebP/HEIC 等格式直接放行。
/// </summary>
public static class ImageInputValidation
{
    /// <summary>先看文件末尾这么多字节；找不到结束标记再全流分块扫描。</summary>
    public const int TailScanBytes = 64 * 1024;

    private const int ScanChunkBytes = 64 * 1024;

    private static readonly byte[] JpegEoi = { 0xFF, 0xD9 };

    private static readonly byte[] PngIend = { 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };

    /// <summary>仅块类型 IEND（兼容测试/第三方写入器只保留块类型、CRC 非标准的 PNG）。</summary>
    private static readonly byte[] PngIendType = { 0x49, 0x45, 0x4E, 0x44 };

    /// <summary>
    /// 校验一个图片文件的结构完整性。
    /// 非 JPEG/PNG、文件不存在直接放行；IO 异常原样抛出，由调用方决定是否只记日志。
    /// </summary>
    public static void Validate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            ScanChunkBytes, FileOptions.SequentialScan);

        Span<byte> header = stackalloc byte[8];
        int headerRead = ReadAtMost(stream, header);
        bool isJpeg = headerRead >= 2 && header[0] == 0xFF && header[1] == 0xD8;
        bool isPng = headerRead >= 4
            && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47;

        // 只拦 JPEG/PNG；其它格式没有可靠的"尾部结束标记"约定（BMP/TIF/GIF/WebP/HEIC 等）直接放行。
        if (!isJpeg && !isPng)
            return;

        bool intact = isJpeg
            ? ContainsMarker(stream, JpegEoi)
            : ContainsMarker(stream, PngIend) || ContainsMarker(stream, PngIendType);
        if (intact)
            return;

        throw new InvalidOperationException(isJpeg
            ? "图片文件不完整：JPEG 缺少 FFD9 结束标记，可能下载或复制中断，已拒绝处理，避免超分后底部出现大片纯灰；请重新获取原图后再试。"
            : "图片文件不完整：PNG 缺少 IEND 结束块，可能下载或复制中断，已拒绝处理；请重新获取原图后再试。");
    }

    /// <summary>先扫末尾 64KB；没找到再从文件头开始分块全扫（覆盖"结束标记后还带大段附加数据"的合法文件）。</summary>
    private static bool ContainsMarker(FileStream stream, byte[] marker)
    {
        long length = stream.Length;
        int tail = (int)Math.Min((long)TailScanBytes, length);
        if (tail >= marker.Length)
        {
            var buffer = new byte[tail];
            stream.Seek(-tail, SeekOrigin.End);
            int read = ReadAtMost(stream, buffer);
            if (IndexOf(buffer.AsSpan(0, read), marker) >= 0)
                return true;
        }

        stream.Seek(0, SeekOrigin.Begin);
        // 多留 marker.Length-1 字节，处理跨块边界的标记
        var chunk = new byte[ScanChunkBytes + marker.Length - 1];
        int carry = 0;
        while (true)
        {
            int n = stream.Read(chunk, carry, ScanChunkBytes);
            if (n <= 0)
                return false;

            int total = carry + n;
            if (IndexOf(chunk.AsSpan(0, total), marker) >= 0)
                return true;

            carry = Math.Min(marker.Length - 1, total);
            if (carry > 0)
                Buffer.BlockCopy(chunk, total - carry, chunk, 0, carry);
        }
    }

    private static int ReadAtMost(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer.Slice(total));
            if (n <= 0)
                break;
            total += n;
        }
        return total;
    }

    private static int ReadAtMost(Stream stream, byte[] buffer)
        => ReadAtMost(stream, buffer.AsSpan());

    private static int IndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.Length == 0)
            return 0;

        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack[i] != needle[0])
                continue;

            int j = 1;
            while (j < needle.Length && haystack[i + j] == needle[j])
                j++;
            if (j == needle.Length)
                return i;
        }
        return -1;
    }
}
