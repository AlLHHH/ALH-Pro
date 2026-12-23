using System.Diagnostics;

namespace AlhPro.Core;

public static class MediaProbe
{
    // Drain both pipes while waiting, retaining only a small diagnostic prefix.
    private static async Task<string> ReadAsync(StreamReader reader, CancellationToken ct)
    {
        var text = new System.Text.StringBuilder();
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false) is int n && n > 0)
            text.Append(buffer, 0, Math.Min(n, 65536 - text.Length));
        return text.ToString();
    }

    public static async Task<(int Code, string Output, string Error)> RunAsync(
        ProcessStartInfo psi, int timeoutMs, CancellationToken ct, Func<ProcessStartInfo, Process?> start)
    {
        ct.ThrowIfCancellationRequested();
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardError = psi.RedirectStandardOutput = true;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeoutMs);
        using var process = start(psi) ?? throw new InvalidOperationException("无法启动媒体探测");
        try
        {
            var output = ReadAsync(process.StandardOutput, limit.Token);
            var error = ReadAsync(process.StandardError, limit.Token);
            await Task.WhenAll(output, error, process.WaitForExitAsync(limit.Token))
                .WaitAsync(limit.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { process.WaitForExit(1000); } catch { }
            ct.ThrowIfCancellationRequested();
            if (limit.IsCancellationRequested) throw new TimeoutException("媒体探测超时");
            throw;
        }
    }

    // 仅用于 settb=AVTB 后的 showinfo，读取整数微秒可避免 pts_time 舍入。
    public static long ReadShowInfoTime(string line, string key = " pts:")
    {
        int start = line.IndexOf(key, StringComparison.Ordinal);
        if (start < 0) return 0;
        var rest = line.AsSpan(start + key.Length).TrimStart();
        int end = rest.IndexOf(' ');
        return long.Parse(end < 0 ? rest : rest[..end], System.Globalization.CultureInfo.InvariantCulture);
    }

    public readonly record struct VideoGeometry(int Width, int Height, int PixelWidth, int PixelHeight)
    {
        public string SampleAspect(bool customSize)
            => customSize || PixelWidth == PixelHeight || PixelWidth <= 0 || PixelHeight <= 0
                ? "1" : FormattableString.Invariant($"{PixelWidth}/{PixelHeight}:max=65535");
    }

    public static (int w, int h) DisplaySize(string fields)
    {
        var g = Geometry(fields);
        return (g.Width, g.Height);
    }

    public static VideoGeometry Geometry(string fields)
    {
        int w = 0, h = 0, angle = 0, sarW = 1, sarH = 1;
        foreach (string line in fields.Split('\n'))
        {
            var pair = line.Trim().Split('=', 2);
            if (pair.Length != 2) continue;
            if (pair[0] == "sample_aspect_ratio")
            {
                var parts = pair[1].Split(':', 2);
                if (parts.Length == 2 && int.TryParse(parts[0], out var x) && x is > 0 and <= 65535
                    && int.TryParse(parts[1], out var y) && y is > 0 and <= 65535)
                    (sarW, sarH) = (x, y);
                continue;
            }
            if (!int.TryParse(pair[1], out var n)) continue;
            switch (pair[0])
            {
                case "width": w = n; break;
                case "height": h = n; break;
                case "TAG:rotate": case "rotation": angle = n; break;
            }
        }
        if (w <= 0 || h <= 0) return new(1920, 1080, 1, 1);
        // FFmpeg 解码时已自动旋转，像素本身的宽高也一起换位。
        return Math.Abs(angle % 180) == 90 ? new(h, w, sarH, sarW) : new(w, h, sarW, sarH);
    }
}
