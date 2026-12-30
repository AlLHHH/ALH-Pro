namespace AlhPro.Core;

/// <summary>【2026-10-09 · t65】帧文件读写的**瞬时占用重试**判据(纯逻辑,可单测)。
///
/// 【为什么有这份东西 —— 来自用户诊断包 `ALHPro_Diag_20261009_1830`】
/// 那台机器(RTX 5060 Ti / 7800X3D)跑一条 90 秒素材、超分 2x + 补帧到 120fps 的任务:
/// 拆帧/去重/补帧/超分全部跑完(超分 10808 帧实测 170 ms/帧),整整 **90 分 31 秒**,
/// 却在"合帧前的帧数对齐"那一步以一行
///   `The process cannot access the file 'D:\ALHProTemp\...\upscaled\frame_010809.jpg'
///    because it is being used by another process.`
/// 收尾 —— 任务是 `成功 0,失败 1,输出 0 个文件`,90 分钟的产物一个字节都没落地。
///
/// 【为什么会"被另一个进程占用"】这一层是 Windows 文件共享语义,不是本软件的 问题:
/// 帧目录里的 JPG 在整个流水线里被反复读写 —— 超分批次(多批并发/引擎子进程)落盘刚收尾、
/// ffmpeg 合帧/校验在读同一帧、杀软与索引器(Windows Defender / Everything / 云同步)会短暂
/// 打开刚写出的图片扫描。这些占用**都是毫秒~秒级的瞬时状态**,退避几十毫秒再试一次就过去了。
/// 旧代码对其中几处(`File.Copy` / `File.Move`)**没有**任何重试,一次瞬时占用直接冒泡到
/// `ProcessVideoAsync` 外层 ⇒ 整条任务按失败收尾(正是上面那 90 分钟)。
///
/// 【口径纪律】判据、文案、**重试骨架**都在这里,视频侧与引擎侧共用同一层(循环只有一份);
/// 宿主只负责给出"动作名"与日志出口(`Run` 的 `log` 回调 —— Core 引用不到 UI 层的 `AppLogger`)。
/// "哪些 HResult 才算瞬时占用"必须有单测钉住(见 `FileIoRetryTests`):判宽了会把真正的
/// 「磁盘满 / 文件不存在 / 路径非法」也一起重试(白等),判窄了就等于没修(继续丢任务)。
/// </summary>
public static class IO_RETRY
{
    /// <summary>瞬时占用时**最多重试几次**(不含首次尝试)。12 次 × 退避合计约 8 秒 ——
    /// 足够覆盖杀软扫描/索引器句柄/引擎进程收尾这几类毫秒~秒级占用,又不会让用户觉得长时间无响应
    /// (相对 1830 那次 90 分 31 秒的全废,多等 8 秒可以忽略)。</summary>
    public const int MaxRetries = 12;

    /// <summary>首次重试前的等待(毫秒)。之后按 1.6 倍递增(50→80→128→…),上限 <see cref="MaxDelayMs"/>。</summary>
    public const int BaseDelayMs = 50;

    /// <summary>单次重试等待上限(毫秒)。</summary>
    public const int MaxDelayMs = 1000;

    // Windows 文件共享冲突的两个 HResult(与语言无关的数值,比异常文案可靠 ——
    // 中文/英文系统上 Message 完全不同,但 HResult 恒为这两个值):
    //   0x80070020 = ERROR_SHARING_VIOLATION(另一个进程正打开着这个文件)
    //   0x80070021 = ERROR_LOCK_VIOLATION(另一个进程锁住了这个区域)
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    // 【实测记录·2026-10-09】0x80070005(ERROR_ACCESS_DENIED)**故意不收**:
    // `File.Move(src, dst, true)` 覆盖一个正被别的进程独占打开的 dst 时,Windows 报的正是 0x80070005
    // —— 但同样的 0x80070005 也是"只读文件/ACL 拒绝/目录不允许写"的提示错误。判宽了,批量循环里每个
    // 文件都要白等一轮退避(12 次 ≈ 7.2 秒),而那是**永久**失败、退避一万次也没用。
    // 目的端被占用(输出文件被播放器打开)本来就有专门的兜底文案与行为(见 VideoService 合帧段的
    // `catch (IOException) when (File.Exists(outputVideo))`),那条路保持逐字不变。

    /// <summary>这个异常是不是"文件被另一个进程/线程瞬时占用",值得退避重试。
    /// 【只认这两类】<see cref="System.IO.IOException"/>(含 <see cref="System.IO.FileNotFoundException"/> 等派生)
    /// 与 <see cref="System.UnauthorizedAccessException"/>(只读属性/ACL 也会走这个 HResult)。</summary>
    public static bool IsTransientShareViolation(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is not IOException && e is not UnauthorizedAccessException) continue;
            if (e.HResult == SharingViolation || e.HResult == LockViolation) return true;
        }
        return false;
    }

    /// <summary>第 <paramref name="attempt"/> 次失败后该等多久(毫秒,1 起算)。
    /// 50 → 80 → 128 → 205 → 328 → 525 → 840 → 1000 → 1000 …(指数退避 + 封顶)。</summary>
    public static int DelayMsFor(int attempt)
    {
        if (attempt < 1) attempt = 1;
        double d = BaseDelayMs;
        for (int i = 1; i < attempt; i++)
        {
            d *= 1.6;
            if (d >= MaxDelayMs) return MaxDelayMs;
        }
        return (int)Math.Round(d);
    }

    /// <summary>重试耗尽后的第一条面向日志的说明。**必须把动作与路径写进去**:
    /// 1830 那次的日志只有 .NET 的英文原话与一个帧号,连"是哪一步在读这一帧"都看不出来
    /// (副本 + 一长串参数列表里没有一次 `File.Copy` 的调用点)。</summary>
    public static string DescribeGiveUp(string action, string path, Exception ex)
        => $"⚠ 文件被占用,重试 {MaxRetries} 次后仍失败:{action} {Path.GetFileName(path)}({path})"
           + $" —— {ex.Message.Split('\n')[0]}";

    /// <summary>重试成功(发生过等待)时的说明,便于统计"这条机器上到底有多少次瞬时占用"。</summary>
    public static string DescribeRecovered(string action, string path, int retries)
        => $"ℹ {action} {Path.GetFileName(path)} 遇到瞬时占用,退避重试 {retries} 次后成功";

    /// <summary>**首次**撞上瞬时占用时的说明(准备第 <paramref name="attempt"/> 次尝试)。
    /// 1830 那次的日志里既没有动作也没有路径,只有 .NET 的英文原话 —— 事后只能靠猜。
    /// 这里把动作、路径、HResult(数值,跨语言可比)一起落进日志,便于以后统计
    /// "这台机器上到底发生了多少次瞬时占用、卡在哪一步"。</summary>
    public static string DescribeTransient(string action, string path, int attempt, Exception ex)
        => $"ℹ {action} {Path.GetFileName(path)} 被别的进程占着(第 {attempt} 次尝试失败,HResult=0x{ex.HResult:X8}),"
           + $"退避 {DelayMsFor(attempt)}ms 后重试(最多 {MaxRetries} 次):{path}";

    /// <summary>重试骨架:只在 <see cref="IsTransientShareViolation"/> 为真时退避重试,
    /// 其余异常(磁盘满 / 文件不存在 / 路径非法 / 权限)第 1 次就照旧抛出,不多等一毫秒。
    /// 重试耗尽仍失败时抛的 <see cref="IOException"/> 把"哪一步 + 哪个文件"写进消息。
    /// <paramref name="log"/> 是宿主的日志出口(可为空);<paramref name="op"/> 必须可重复执行
    /// (复制/改名/删除这类幂等动作)。</summary>
    public static void Run(string action, string path, Action op, Action<string>? log = null)
        => Run(action, path, op, log, CancellationToken.None);

    /// <summary>取消会中断退避，且不会再启动下一次文件操作。已成功的原子替换仍按成功返回。</summary>
    public static void Run(string action, string path, Action op, Action<string>? log, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                op();
                if (attempt > 1) log?.Invoke(DescribeRecovered(action, path, attempt - 1));
                return;
            }
            catch (Exception ex) when (IsTransientShareViolation(ex))
            {
                if (attempt > MaxRetries)
                    throw new IOException(DescribeGiveUp(action, path, ex), ex);
                // 首次撞上就落一行(带动作/路径/HResult):以后再看诊断包能直接数出"这台机器上有多少次瞬时占用"。
                if (attempt == 1) log?.Invoke(DescribeTransient(action, path, attempt, ex));
                if (ct.CanBeCanceled) ct.WaitHandle.WaitOne(DelayMsFor(attempt));
                else Thread.Sleep(DelayMsFor(attempt));
            }
        }
    }
}

/// <summary>单帧预读与单帧回写。仅流水线主循环调度，取走任务后再等待，避免清理时重复报告同一异常。</summary>
public sealed class FrameIoTasks
{
    private Task? _read, _write;

    public void StartRead(Action read, CancellationToken ct)
    {
        if (_read != null) throw new InvalidOperationException("前一帧尚未读取完毕");
        _read = Task.Run(read, ct);
    }

    public void StartWrite(Action write, CancellationToken ct)
    {
        if (_write != null) throw new InvalidOperationException("前一帧尚未写入完毕");
        _write = Task.Run(write, ct);
    }

    public Task FinishWriteAsync()
    {
        Task task = _write ?? Task.CompletedTask;
        _write = null;
        return task;
    }

    private Task FinishReadAsync()
    {
        Task task = _read ?? Task.CompletedTask;
        _read = null;
        return task;
    }

    /// <summary>每帧都检查回写结果，包括画面未变、无需再写的帧。暂停回调可能先于进程暂停标志生效。</summary>
    public async Task BeforeFrameAsync(Func<Task>? pause, CancellationToken ct)
    {
        if (_write is { IsCompleted: true }) await FinishWriteAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await FinishReadAsync().ConfigureAwait(false);
        // 预读可能因文件占用而等待。取回它之后，再检查这段时间里发生的写错误和暂停请求。
        if (_write is { IsCompleted: true }) await FinishWriteAsync().ConfigureAwait(false);
        Task resume = pause?.Invoke() ?? Task.CompletedTask;
        if (!resume.IsCompletedSuccessfully) await FinishWriteAsync().ConfigureAwait(false);
        await resume.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>主循环异常退出时等待读写释放缓冲区，记录并发错误，保留主异常。</summary>
    public async Task DrainAfterErrorAsync(Action<string, Exception> log)
    {
        try { await FinishWriteAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log("后台写帧失败", ex); }
        try { await FinishReadAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log("后台读帧失败", ex); }
    }
}
