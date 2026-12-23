using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AlhPro.Core;

/// <summary>
/// 零落盘 VFR「时间戳输入」的内存侧封装：把一帧 RGB24 画面与它的单调 PTS 装进 NUT 容器的
/// V_UNCOMPRESSED 帧里，直接写进随包 FFmpeg 的 stdin。全程不落盘，也不依赖 FFmpeg 私有库。
///
/// 为什么选 NUT 而不是其它候选（2026-12 实测结论）：
///   · Matroska 拒绝原生 RGB（`Raw RGB is not supported Natively in Matroska`，必须开
///     `-allow_raw_vfw`，且 V_UNCOMPRESSED 的 CodecPrivate 尺寸信息在不同版本上易踩坑）；
///   · NUT 自带 `V_UNCOMPRESSED` 的 RGB[24] 四字符码，逐帧包头可携带显式 PTS，
///     随包 FFmpeg 的 nut 解复用器对非 seekable 的 `pipe:0` 原生支持（PIPE 模式不需要同步点索引）；
///   · 实测 5 帧已知不等间隔 PTS（0/40000/100000/133333/200000µs）经管道复编码后
///     ffprobe 读回逐帧精确一致（前提是编码端同时钉住 `-enc_time_base 1/1000000`）。
///
/// 帧编码约定（与 FFmpeg libavformat/nutenc.c 一致）：
///   · 主头版本 4 + `NUT_PIPE` 标志：省略同步点索引、放宽非管道模式的距离/校验限制；
///   · 帧码固定用 1 号（FLAG_CODED），逐帧显式携带 KEY|CODED_PTS|SIZE_MSB；
///   · PTS 以「coded_pts = pts + 2^PtsShift」的逃逸形式写出，解复用端一定走精确还原分支，
///     不依赖 14 位环绕窗口的最近值推断；
///   · 时间基固定 1/1000000（微秒），PTS 单位即微秒。
/// </summary>
public static class TimedVideoWire
{
    /// <summary>时间基分子。</summary>
    public const int TimeBaseNum = 1;

    /// <summary>时间基分母：1 ≈ 1 微秒。PTS 的单位就是微秒。</summary>
    public const int TimeBaseDen = 1_000_000;

    /// <summary>流头里的 msb_pts_shift，必须 &lt; 16；14 让逃逸形式稳定可用。</summary>
    public const int PtsShift = 14;

    /// <summary>
    /// 流头声明的最大帧距（微秒）：24 小时。必须覆盖 VFR 的超长保持帧，
    /// 否则 NUT 解复用器会以 "frame size > 2max_distance and no checksum" 丢弃该帧。
    /// </summary>
    public const long MaxPtsDistance = 86_400L * TimeBaseDen;

    /// <summary>NUT 主头起始码。</summary>
    private const ulong MainStartCode = 0x4E4D7A561F5F04ADUL;

    /// <summary>NUT 流头起始码。</summary>
    private const ulong StreamStartCode = 0x4E5311405BF2F9DBUL;

    /// <summary>NUT 同步点起始码。</summary>
    private const ulong SyncPointStartCode = 0x4E4BE4ADEECA4569UL;

    /// <summary>NUT 流信息起始码。</summary>
    private const ulong InfoStartCode = 0x4E49AB68B596BA78UL;

    private const ushort FlagKey = 0x01;
    private const ushort FlagCodedPts = 0x08;
    private const ushort FlagSizeMsb = 0x20;
    private const ushort FlagCoded = 0x1000;
    private const ushort FlagInvalid = 0x2000;

    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>NUT 文件标识（24 字节字符串 + 1 字节 NUL），与 FFmpeg ID_STRING 一致。</summary>
    private static readonly byte[] IdString =
    {
        (byte)'n', (byte)'u', (byte)'t', (byte)'/', (byte)'m', (byte)'u', (byte)'l', (byte)'t',
        (byte)'i', (byte)'m', (byte)'e', (byte)'d', (byte)'i', (byte)'a', (byte)' ', (byte)'c',
        (byte)'o', (byte)'n', (byte)'t', (byte)'a', (byte)'i', (byte)'n', (byte)'e', (byte)'r', 0
    };

    /// <summary>
    /// 生成管道开头的固定字节：NUT 文件标识 + 主头 + 单条 RGB24 视频流头。
    /// 随包 FFmpeg 以 `-f nut -i pipe:0` 读取，必须先收到这三段。
    /// </summary>
    public static byte[] BuildPreamble(int width, int height)
    {
        return BuildPreamble(width, height, null);
    }

    /// <summary>
    /// 同上，并可附带一条 INFO 流信息（当前只写 `r_frame_rate`）。
    /// FFmpeg 用这个名义帧率决定「最后一个视频包」的猜测量时长（= 1/帧率），
    /// 因此 VFR 末帧要精确收尾时，用它把猜测值钉成已知的 1/帧率。
    /// </summary>
    public static byte[] BuildPreamble(int width, int height, string? nominalFrameRateArg)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"无效的 rawvideo 尺寸: {width}x{height}");
        }
        byte[] main = BuildPacket(MainStartCode, BuildMainHeader());
        byte[] stream = BuildPacket(StreamStartCode, BuildStreamHeader(width, height));
        byte[]? info = string.IsNullOrWhiteSpace(nominalFrameRateArg) ? null : BuildPacket(InfoStartCode, BuildStreamInfo(nominalFrameRateArg!));
        int length = IdString.Length + main.Length + stream.Length + (info?.Length ?? 0);
        byte[] result = new byte[length];
        int offset = 0;
        Buffer.BlockCopy(IdString, 0, result, offset, IdString.Length);
        offset += IdString.Length;
        Buffer.BlockCopy(main, 0, result, offset, main.Length);
        offset += main.Length;
        Buffer.BlockCopy(stream, 0, result, offset, stream.Length);
        offset += stream.Length;
        if (info != null)
        {
            Buffer.BlockCopy(info, 0, result, offset, info.Length);
        }
        return result;
    }

    /// <summary>
    /// 生成首帧前的同步点。解复用器要求视频帧之前至少有一个同步点（PIPE 模式也保留首个），
    /// 其时间戳就是第一帧 PTS，用来初始化解复用端的 last_pts。
    /// </summary>
    public static byte[] BuildSyncPoint(long ptsMicroseconds)
    {
        ValidatePts(ptsMicroseconds);
        var payload = new List<byte>(16);
        AddVarInt(payload, ptsMicroseconds);
        AddVarInt(payload, 0L);
        return BuildPacket(SyncPointStartCode, payload.ToArray());
    }

    /// <summary>
    /// 生成一帧的 NUT 帧头（不含画面字节）。调用方紧接着写入 <paramref name="payloadBytes"/> 个 RGB24 字节。
    /// </summary>
    public static byte[] BuildFrameHeader(long ptsMicroseconds, int payloadBytes)
    {
        ValidatePts(ptsMicroseconds);
        if (payloadBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(payloadBytes), $"帧长度为 {payloadBytes} 字节，必须为正");
        }
        var header = new List<byte>(16);
        // 1 号帧码：FLAG_CODED，逐帧再带真实标志位。
        header.Add(1);
        AddVarInt(header, (FlagCoded ^ (FlagKey | FlagCodedPts | FlagSizeMsb)) & ~FlagCoded);
        // 逃逸形式：解复用端见 coded_pts >= 2^PtsShift 时按 coded_pts - 2^PtsShift 精确还原。
        AddVarInt(header, ptsMicroseconds + (1L << PtsShift));
        AddVarInt(header, payloadBytes);
        return header.ToArray();
    }

    /// <summary>PTS 合法性：必须非负（NUT 帧头用无符号变长整数），由调用方保证单调。</summary>
    public static void ValidatePts(long ptsMicroseconds)
    {
        if (ptsMicroseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ptsMicroseconds), $"PTS 不能为负: {ptsMicroseconds}µs");
        }
        if (ptsMicroseconds > long.MaxValue - (1L << PtsShift))
        {
            throw new ArgumentOutOfRangeException(nameof(ptsMicroseconds), $"PTS 超出可编码范围: {ptsMicroseconds}µs");
        }
    }

    /// <summary>
    /// 规划 VFR 末帧的收尾哨兵 PTS（微秒）。返回 null 表示**不需要哨兵**：
    /// FFmpeg 会用 <paramref name="nominalFrameDurationMicroseconds"/> 给最后一张生产帧推断时长，
    /// 当它与 <paramref name="tailHoldMicroseconds"/> 完全相等时，末帧自身就是精确的结束边界。
    /// <para>
    /// 需要哨兵时：哨兵放在「末帧 PTS + 保持时长 - 名义单帧时长」，哨兵自身再被 FFmpeg 推断
    /// 一个名义单帧时长，视频轨结束时间 = 末帧 PTS + 保持时长。若保持时长短于名义单帧时长，
    /// 没有合法的更短推算值，只能退回最小 1µs 间隔（调用方应让名义帧率与末帧保持一致）。
    /// </para>
    /// </summary>
    public static long? PlanTailSentinelPts(
        long lastFramePtsMicroseconds,
        long tailHoldMicroseconds,
        long nominalFrameDurationMicroseconds)
    {
        ValidatePts(lastFramePtsMicroseconds);
        if (tailHoldMicroseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tailHoldMicroseconds),
                $"末帧保持时长不能为负: {tailHoldMicroseconds}µs");
        }
        if (tailHoldMicroseconds == 0)
        {
            return null;
        }
        if (nominalFrameDurationMicroseconds > 0 && tailHoldMicroseconds == nominalFrameDurationMicroseconds)
        {
            // 最后一张生产帧的推断时长已经等于真实保持时长，再写哨兵只会多出 1µs。
            return null;
        }
        long offset = nominalFrameDurationMicroseconds <= 0
            ? tailHoldMicroseconds
            : (tailHoldMicroseconds > nominalFrameDurationMicroseconds
                ? tailHoldMicroseconds - nominalFrameDurationMicroseconds
                : 1L);
        long sentinelPts = checked(lastFramePtsMicroseconds + offset);
        ValidatePts(sentinelPts);
        if (sentinelPts <= lastFramePtsMicroseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(tailHoldMicroseconds),
                $"末帧哨兵 PTS 必须晚于末帧: {sentinelPts}µs <= {lastFramePtsMicroseconds}µs");
        }
        return sentinelPts;
    }

    /// <summary>
    /// FFmpeg 的 CRC-32（多项式 0x04C11DB7，非反射表 + 反射更新，NUT 包头校验用）。
    /// </summary>
    public static uint Crc32(byte[] data, int offset, int count, uint seed = 0)
    {
        if (data == null)
        {
            throw new ArgumentNullException(nameof(data));
        }
        if (offset < 0 || count < 0 || offset > data.Length - count)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        uint crc = seed;
        int end = offset + count;
        for (int i = offset; i < end; i++)
        {
            crc = CrcTable[(byte)(crc ^ data[i])] ^ (crc >> 8);
        }
        return crc;
    }

    private static byte[] BuildMainHeader()
    {
        var w = new List<byte>(192);
        AddVarInt(w, 4L);                       // version：4 才支持 main header 的 flags 字段
        AddVarInt(w, 1L);                       // minor_version
        AddVarInt(w, 1L);                       // stream_count
        AddVarInt(w, 1024L * 32 - 1);           // max_distance（管道模式不依赖）
        AddVarInt(w, 1L);                       // time_base_count
        AddVarInt(w, TimeBaseNum);
        AddVarInt(w, TimeBaseDen);
        // 帧码表：只使用 1 号帧码；0 / 'N' / 255 必须无效。
        AddVarInt(w, FlagInvalid); AddVarInt(w, 0L);                                        // [0]，默认 count = mul - size = 1
        AddVarInt(w, FlagCoded); AddVarInt(w, 6L);
        AddSigned(w, 0L); AddVarInt(w, 1L); AddVarInt(w, 0L); AddVarInt(w, 0L); AddVarInt(w, 0L); AddVarInt(w, 77L);   // [1,77]
        AddVarInt(w, FlagCoded); AddVarInt(w, 6L);
        AddSigned(w, 0L); AddVarInt(w, 1L); AddVarInt(w, 0L); AddVarInt(w, 0L); AddVarInt(w, 0L); AddVarInt(w, 176L);  // ['N'+1,254]
        AddVarInt(w, FlagInvalid); AddVarInt(w, 0L);                                        // [255]
        AddVarInt(w, 0L);                       // elision header count - 1
        AddVarInt(w, 2L);                       // flags = NUT_PIPE
        return w.ToArray();
    }

    private static byte[] BuildStreamHeader(int width, int height)
    {
        var w = new List<byte>(40);
        AddVarInt(w, 0L);                       // stream_id
        AddVarInt(w, 0L);                       // class：video
        AddVarInt(w, 4L);                       // fourcc 长度
        w.Add((byte)'R'); w.Add((byte)'G'); w.Add((byte)'B'); w.Add(24); // MKTAG('R','G','B',24) = rawvideo/rgb24
        AddVarInt(w, 0L);                       // time_base_id
        AddVarInt(w, PtsShift);                 // msb_pts_shift
        // 关键：NUT 解复用器即使在 PIPE 模式也会拒绝无校验和且帧距超过 max_pts_distance 的帧
        // （nutdec: |last_pts - pts| > max_pts_distance -> "frame size > 2max_distance and no checksum" 丢帧）。
        // VFR 的一次长停顿（末帧长时间保持、动画一拍 N）很容易超过 1 秒，这里声明 24 小时，
        // 正常素材不会再被误判丢帧。
        AddVarInt(w, MaxPtsDistance);
        AddVarInt(w, 0L);                       // decode delay
        w.Add(0);                               // stream flags
        AddVarInt(w, 0L);                       // extradata size
        AddVarInt(w, width);
        AddVarInt(w, height);
        AddVarInt(w, 0L);                       // sar num：未知
        AddVarInt(w, 0L);                       // sar den：未知
        AddVarInt(w, 0L);                       // csp type：未知
        return w.ToArray();
    }

    /// <summary>
    /// INFO 包：声明名义帧率。FFmpeg 用它推断最后一个视频包的时长（1/帧率），
    /// 也是 VFR 输出里唯一能控制「末帧猜测时长」的官方字段。
    /// </summary>
    private static byte[] BuildStreamInfo(string nominalFrameRateArg)
    {
        (int num, int den) = ParseFrameRate(nominalFrameRateArg);
        var w = new List<byte>(40);
        AddVarInt(w, 1L);                       // stream_id_plus1
        AddSigned(w, 0L);                       // chapter_id
        AddVarInt(w, 0L);                       // timestamp_start
        AddVarInt(w, 0L);                       // length
        AddVarInt(w, 1L);                       // metadata count
        byte[] name = Encoding.ASCII.GetBytes("r_frame_rate");
        AddVarInt(w, name.Length);
        w.AddRange(name);
        AddSigned(w, -1L);                      // 值类型：UTF-8 字符串
        byte[] value = Encoding.ASCII.GetBytes(num.ToString(CultureInfo.InvariantCulture) + "/" + den.ToString(CultureInfo.InvariantCulture));
        AddVarInt(w, value.Length);
        w.AddRange(value);
        return w.ToArray();
    }

    /// <summary>
    /// 名义帧率 "num/den" 对应的单帧时长（微秒），即 FFmpeg 对最后一个视频包的猜测时长。
    /// 供末帧哨兵帧精确定位使用。
    /// </summary>
    public static long GuessFrameDurationMicros(string nominalFrameRateArg)
    {
        (int num, int den) = ParseFrameRate(nominalFrameRateArg);
        return (long)Math.Round(1_000_000.0 * den / num);
    }

    private static (int Num, int Den) ParseFrameRate(string nominalFrameRateArg)
    {
        string[] parts = (nominalFrameRateArg ?? string.Empty).Split('/');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int den)
            || num <= 0 || den <= 0 || num >= 1000L * den)
        {
            throw new ArgumentOutOfRangeException(nameof(nominalFrameRateArg),
                $"名义帧率必须是 \"num/den\" 且 num < 1000*den: {nominalFrameRateArg}");
        }
        return (num, den);
    }

    private static byte[] BuildPacket(ulong startCode, byte[] payload)    {
        var w = new List<byte>(payload.Length + 20);
        for (int shift = 56; shift >= 0; shift -= 8)
        {
            w.Add((byte)(startCode >> shift));
        }
        AddVarInt(w, payload.Length + 4L);
        w.AddRange(payload);
        uint crc = Crc32(payload, 0, payload.Length);
        w.Add((byte)(crc & 0xFF));
        w.Add((byte)((crc >> 8) & 0xFF));
        w.Add((byte)((crc >> 16) & 0xFF));
        w.Add((byte)((crc >> 24) & 0xFF));
        return w.ToArray();
    }

    private static void AddVarInt(List<byte> w, long value)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), $"NUT 变长整数不能为负: {value}");
        }
        ulong v = (ulong)value;
        int bytes = 1;
        for (ulong t = v; (t >>= 7) != 0UL; bytes++)
        {
        }
        for (int i = bytes - 1; i > 0; i--)
        {
            w.Add((byte)(0x80 | (int)((v >> (7 * i)) & 0x7F)));
        }
        w.Add((byte)(v & 0x7F));
    }

    private static void AddSigned(List<byte> w, long value)
    {
        AddVarInt(w, 2L * (value < 0 ? -value : value) - (value > 0 ? 1L : 0L));
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i << 24;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 0x80000000u) != 0u ? (c << 1) ^ 0x04C11DB7u : c << 1;
            }
            table[i] = BinaryPrimitives.ReverseEndianness(c);
        }
        return table;
    }
}
