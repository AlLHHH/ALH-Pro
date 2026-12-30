using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ALHPro;

internal sealed class MemoryVideoOutputException(string message) : IOException(message);

/// <summary>一端读 RGB/灰度，另一端写 RGB。管道本身提供背压，绝不缓存整片或整份 stderr。</summary>
internal sealed class MemoryVideoPipe : IAsyncDisposable
{
    private readonly Process _process;
    private readonly CancellationToken _ct;
    private readonly CancellationTokenRegistration _reg;
    private readonly Task _stderr;
    private readonly Task _stdout;
    private readonly Timer _timer;
    private volatile bool _timeout;
    private string _lastError = "";
    private volatile string? _outputError;
    private const int StallMs = 90_000;
    public int EncodedFrames { get; private set; }

    public MemoryVideoPipe(string exe, string args, CancellationToken ct, bool encoder = false,
        Action<string>? metadata = null)
    {
        ct.ThrowIfCancellationRequested();
        _ct = ct;
        _process = App.ActiveProcesses.Start(new ProcessStartInfo(exe, "-nostdin -hide_banner -nostats -xerror " + args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = encoder,
            RedirectStandardOutput = true, RedirectStandardError = true
        }) ?? throw new IOException("无法启动视频管道");
        _reg = ct.Register(Stop);
        _timer = new Timer(CheckStall, null, Timeout.Infinite, Timeout.Infinite);
        _stderr = DrainAsync(_process.StandardError, metadata);
        _stdout = encoder ? DrainAsync(_process.StandardOutput, line =>
        {
            if (line.StartsWith("frame=", StringComparison.Ordinal) && int.TryParse(line.AsSpan(6), out int n))
                EncodedFrames = n;
        }) : Task.CompletedTask;
    }

    private async Task DrainAsync(StreamReader stream, Action<string>? consume)
    {
        try
        {
            while (await stream.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (stream == _process.StandardError && line.Length > 0)
                {
                    _lastError = line.Length > 512 ? line[..512] : line;
                    if (_process.StartInfo.RedirectStandardInput && _outputError == null)
                    {
                        if (AlhPro.Core.MemoryVideoLimits.IsStorageFailure(line))
                            _outputError = "输出盘空间或单文件大小受限，请检查剩余空间或更换输出盘。";
                        else if (line.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
                            _outputError = "无法读写视频文件，请检查访问权限和输出目录。";
                    }
                }
                consume?.Invoke(line);
            }
        }
        catch { Stop(); throw; }
    }

    private void CheckStall(object? _)
    {
        if (Volatile.Read(ref VideoService.IsPaused))
        {
            try { _timer.Change(StallMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
            return;
        }
        _timeout = true;
        Stop();
    }

    private void Stop()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch { /* 进程已退出 */ }
    }

    public async Task<bool> ReadFrameAsync(byte[] frame)
    {
        _ct.ThrowIfCancellationRequested();
        try
        {
            _timer.Change(StallMs, Timeout.Infinite);
            int n = await _process.StandardOutput.BaseStream.ReadAtLeastAsync(frame, frame.Length, false, _ct).ConfigureAwait(false);
            _ct.ThrowIfCancellationRequested();
            if (n != 0 && n != frame.Length) throw new EndOfStreamException($"帧数据不完整 {n}/{frame.Length}");
            return n != 0;
        }
        finally { _timer.Change(Timeout.Infinite, Timeout.Infinite); }
    }

    public async ValueTask WriteAsync(byte[] data)
    {
        _ct.ThrowIfCancellationRequested();
        try
        {
            _timer.Change(StallMs, Timeout.Infinite);
            await _process.StandardInput.BaseStream.WriteAsync(data.AsMemory(), _ct).ConfigureAwait(false);
        }
        catch (IOException error)
        {
            // FFmpeg 可能先关闭 stdin 再输出诊断。确认写盘错误后，禁止重走更占空间的拆帧流程。
            _ct.ThrowIfCancellationRequested();
            try
            {
                await Task.WhenAll(_stderr, _process.WaitForExitAsync(_ct))
                    .WaitAsync(TimeSpan.FromSeconds(2), _ct).ConfigureAwait(false);
            }
            catch (Exception) when (!_ct.IsCancellationRequested) { }
            _ct.ThrowIfCancellationRequested();
            if (_outputError != null) throw new MemoryVideoOutputException(_outputError);
            if (_timeout) throw new TimeoutException("视频编码管道长时间没有写入进展", error);
            // If the encoder closed stdin its stderr and exit code are the only
            // actionable diagnostics retained when the pipeline falls back.
            string status = _process.HasExited ? $"退出码 {_process.ExitCode}" : "尚未退出";
            throw new IOException($"编码管道中断（{status}，已编码 {EncodedFrames} 帧）{_lastError} {error.Message}", error);
        }
        finally { _timer.Change(Timeout.Infinite, Timeout.Infinite); }
    }

    public async Task FinishAsync()
    {
        _ct.ThrowIfCancellationRequested();
        _timer.Change(StallMs, Timeout.Infinite);
        if (_process.StartInfo.RedirectStandardInput) _process.StandardInput.Close();
        var finished = Task.WhenAll(_stderr, _stdout, _process.WaitForExitAsync(_ct));
        while (true)
        {
            try
            {
                await finished.WaitAsync(TimeSpan.FromMilliseconds(StallMs + 5000), _ct).ConfigureAwait(false);
                break;
            }
            catch (TimeoutException) when (!_timeout && !finished.IsCompleted) { /* 暂停不计入无进展时长 */ }
        }
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        _ct.ThrowIfCancellationRequested();
        if (_outputError != null) throw new MemoryVideoOutputException(_outputError);
        if (_timeout) throw new TimeoutException("视频管道长时间没有读写进展");
        if (_process.ExitCode != 0) throw new IOException($"视频管道异常退出 {_process.ExitCode} {_lastError}");
    }

    public async ValueTask DisposeAsync()
    {
        await _timer.DisposeAsync().ConfigureAwait(false);
        await _reg.DisposeAsync().ConfigureAwait(false);
        Stop();
        try
        {
            await Task.WhenAll(_process.WaitForExitAsync(), _stderr, _stdout)
                .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch { /* 主路径已报告失败或取消 */ }
        finally { _process.Dispose(); }
    }
}
