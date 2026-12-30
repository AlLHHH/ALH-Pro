using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AlhPro.Core;

/// <summary>提交自有临时输出到最终目录的结果分类(行为测试按此报告失败时实际文件状态)。</summary>
public enum OutputCommitOutcome
{
    /// <summary>本次提交完成,目标文件确由本次原子发布生成。</summary>
    Committed,
    InvalidPaths,
    SourceMissing,
    DestinationAlreadyExists,
    Canceled,
    MoveFailed,
    CopyFailed,
    PublishFailed,
    VerifyFailed,
}

/// <summary>提交结束后的实际文件状态(SourceExists/DestinationExists/StageExists 为清理动作之后重新读取)。</summary>
public readonly record struct OutputCommitResult(
    bool Success,
    OutputCommitOutcome Outcome,
    bool SourceExists,
    bool DestinationExists,
    bool StageExists,
    string? Error)
{
    public string DescribeState()
        => $"结果={Outcome}, 成功={(Success ? "是" : "否")}, 临时文件存在={(SourceExists ? "是" : "否")}, " +
           $"目标文件存在={(DestinationExists ? "是" : "否")}, 暂存文件存在={(StageExists ? "是" : "否")}" +
           (string.IsNullOrEmpty(Error) ? "" : ", 原因=" + Error);
}

/// <summary>OutputCommitRules.CommitOwnedTempFile 的可替换文件操作(行为测试用故障注入:跨卷、中断、锁定、并发抢占)。</summary>
public sealed class OutputCommitOps
{
    public Func<string, bool> Exists { get; init; } = static path => File.Exists(path);
    public Func<string, long> GetLength { get; init; } = static path => new FileInfo(path).Length;
    /// <summary>true=同卷原子改名;false=先复制到目标目录内独占暂存文件再原子改名(跨卷中断不会写脏最终目标)。</summary>
    public Func<string, string, bool> SameVolume { get; init; } = OutputCommitRules.IsSameVolume;
    /// <summary>必须是无覆盖原子改名(overwrite:false);已存在目标时抛异常,绝不替换第三方文件。</summary>
    public Action<string, string> MoveNoOverwrite { get; init; } = static (src, dst) => File.Move(src, dst, overwrite: false);
    /// <summary>复制到尚不存在的暂存路径(FileMode.CreateNew);中途取消/异常可留下本次部分暂存文件,由调用方只清理这个暂存路径。</summary>
    public Action<string, string, CancellationToken> CopyToNewFile { get; init; } = OutputCommitRules.CopyToNewFile;
    public Action<string> DeleteFile { get; init; } = static path => File.Delete(path);
    public Func<string, string> MakeStagePath { get; init; } = OutputCommitRules.MakeStagePath;
    /// <summary>同卷移动前钩子(测试并发抢占/取消/锁定)。</summary>
    public Action<string>? BeforeMove { get; init; }
    /// <summary>开始复制前钩子。</summary>
    public Action<string>? BeforeCopy { get; init; }
    /// <summary>暂存复制完成后、发布到最终路径前钩子(测试发布瞬间目标被抢占)。</summary>
    public Action<string>? BeforePublish { get; init; }
}

/// <summary>提交重试参数:默认沿用 IO_RETRY 的瞬时占用判据/次数/退避;测试可缩短退避。</summary>
public sealed class OutputCommitOptions
{
    public int MaxRetries { get; init; } = IO_RETRY.MaxRetries;
    public Func<int, int>? DelayMs { get; init; }
}

/// <summary>
/// 输出最终提交规则。
///
/// 跨目录提交使用 <see cref="CommitOwnedTempFile"/>，同目录自动避让重名使用 <see cref="PublishUnique"/>。
///   · 成功证据 = 本次无覆盖原子改名(同卷直接改名;跨卷先复制到目标目录内本次独占暂存文件,
///     校验长度后再无覆盖原子改名发布)真实返回,不靠事后 File.Exists / 词法路径猜测;
///   · 目标已存在或并发出现时保留目标原件、不覆盖、不删除,仅清理本次自有临时源/暂存;
///   · 跨卷复制中途失败/取消只清理本次暂存半成品,最终目标从未被直接写入,不会留半截成品;
///   · 保留瞬时占用重试(IO_RETRY 判据/次数/退避),并支持取消时清理自有临时文件。
/// </summary>
public static class OutputCommitRules
{
    /// <summary>已完成的临时文件在同目录改名。由文件系统决定名字是否可用，只有提交成功才返回实际路径。
    /// 失败或取消由调用方按任务归属回收临时文件。</summary>
    public static string PublishUnique(string sourcePath, string requestedPath, CancellationToken ct = default,
        Action<string>? log = null)
    {
        string source = Path.GetFullPath(sourcePath);
        string requested = Path.GetFullPath(requestedPath);
        string? dir = Path.GetDirectoryName(requested);
        if (dir == null || !IsInDirectory(source, dir) ||
            string.Equals(source, requested, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("成片和临时文件须在同一目录，且名称不能相同。");

        string stem = Path.GetFileNameWithoutExtension(requested);
        string ext = Path.GetExtension(requested);
        var options = new OutputCommitOptions();
        for (int n = 1; n <= 10000; n++)
        {
            ct.ThrowIfCancellationRequested();
            string candidate = n == 1 ? requested : Path.Combine(dir, $"{stem} ({n}){ext}");
            // 批量同名时跳过已知冲突，仍用无覆盖移动处理检查后才出现的文件。
            if (File.Exists(candidate) || Directory.Exists(candidate)) continue;
            try
            {
                return RunWithRetry("保存成品", source, ct, log, options, () =>
                {
                    File.Move(source, candidate, overwrite: false);
                    return candidate;
                });
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException)
                && File.Exists(source) && (File.Exists(candidate) || Directory.Exists(candidate)))
            {
                // 另一写入者抢先占用了这个名字，改试下一个。
            }
        }
        throw new IOException("同名文件过多，请更换输出目录。");
    }

    // 保存已有预览副本。只有用户确认过的保存路径才可替换，绝不覆盖原片。
    public static void SavePreviewCopy(string preview, string destination, string? original, bool overwrite)
    {
        if (overwrite && string.IsNullOrWhiteSpace(original))
            throw new IOException("无法确认对应原片路径，已禁止覆盖保存；请另存为新文件名。");
        string target = Path.GetFullPath(destination);
        if (string.Equals(target, Path.GetFullPath(preview), StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(original) &&
             string.Equals(target, Path.GetFullPath(original), StringComparison.OrdinalIgnoreCase)))
            throw new IOException("请另选保存位置，不能覆盖原片或预览缓存。");
        string stage = MakeStagePath(target);
        try
        {
            CopyToNewFile(preview, stage, CancellationToken.None);
            if (new FileInfo(stage).Length == 0) throw new IOException("预览文件为空，请重新生成。");
            File.Move(stage, target, overwrite);
        }
        finally
        {
            try { File.Delete(stage); } catch { }
        }
    }

    /// <summary>仅路径归类辅助(判断 filePath 的直接父目录是否为 directory),不能作为提交归属/成功证据。</summary>
    public static bool IsInDirectory(string? filePath, string? directory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(directory)) return false;
            string fullFile = Path.GetFullPath(filePath!);
            string fullParent = Path.GetDirectoryName(fullFile) ?? "";
            string fullDir = Path.GetFullPath(directory!);
            fullParent = fullParent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            fullDir = fullDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return fullParent.Length > 0 && string.Equals(fullParent, fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// 把本次任务独占的临时输出 <paramref name="sourcePath"/> 提交为 <paramref name="destinationPath"/>。
    /// 调用契约:sourcePath 是本次任务的临时文件(失败/取消/跨卷复制成功后允许清理);destinationPath 可能是
    /// 用户既有文件或并发第三方目标,提交全程“不覆盖、不删除目标”,只有确认本次发布成功才返回 Success=true。
    /// 返回结果里的 SourceExists/DestinationExists/StageExists 是清理动作之后的实际文件状态。
    /// </summary>
    public static OutputCommitResult CommitOwnedTempFile(
        string sourcePath,
        string destinationPath,
        CancellationToken ct = default,
        Action<string>? log = null,
        OutputCommitOps? ops = null,
        OutputCommitOptions? options = null)
    {
        ops ??= new OutputCommitOps();
        options ??= new OutputCommitOptions();

        string fullSrc, fullDst;
        try
        {
            fullSrc = Path.GetFullPath(sourcePath ?? "");
            fullDst = Path.GetFullPath(destinationPath ?? "");
        }
        catch (Exception ex)
        {
            return new OutputCommitResult(false, OutputCommitOutcome.InvalidPaths,
                SafeExists(ops, sourcePath), SafeExists(ops, destinationPath), false, ex.Message);
        }
        if (fullSrc.Length == 0 || fullDst.Length == 0 ||
            string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase))
        {
            return new OutputCommitResult(false, OutputCommitOutcome.InvalidPaths,
                SafeExists(ops, fullSrc), SafeExists(ops, fullDst), false, "源与目标路径相同或无效");
        }

        bool sourceWasPresent = false;
        string? stagePath = null;
        var failureOutcome = OutputCommitOutcome.MoveFailed;

        OutputCommitResult Finish(OutputCommitOutcome outcome, string? error = null)
        {
            // 只清理本次独占的暂存路径与自有临时源;绝不删除 destinationPath(可能是用户/第三方文件)
            if (stagePath != null && SafeExists(ops, stagePath))
            {
                try { ops.DeleteFile(stagePath); } catch { }
            }
            if (sourceWasPresent && SafeExists(ops, fullSrc))
            {
                try { ops.DeleteFile(fullSrc); } catch { }
            }
            bool srcNow = SafeExists(ops, fullSrc);
            bool dstNow = SafeExists(ops, fullDst);
            bool stageNow = stagePath != null && SafeExists(ops, stagePath);
            return new OutputCommitResult(outcome == OutputCommitOutcome.Committed, outcome, srcNow, dstNow, stageNow, error);
        }

        try
        {
            sourceWasPresent = SafeExists(ops, fullSrc);
            ct.ThrowIfCancellationRequested();   // 取消也走 Finish:只清理本次临时源
            if (!sourceWasPresent)
                return Finish(OutputCommitOutcome.SourceMissing, "源临时文件不存在");

            long expectedLength;
            try { expectedLength = ops.GetLength(fullSrc); }
            catch (Exception ex) { return Finish(OutputCommitOutcome.MoveFailed, "无法读取源临时文件:" + ex.Message); }

            if (SafeExists(ops, fullDst))
                return Finish(OutputCommitOutcome.DestinationAlreadyExists, "目标文件已存在,保留原文件不覆盖");

            bool sameVolume;
            try { sameVolume = ops.SameVolume(fullSrc, fullDst); }
            catch { sameVolume = false; }   // 判定不了就按跨卷走安全暂存,绝不直接把跨卷复制写进最终目标

            if (sameVolume)
            {
                // 同卷:先确认目标不存在,再无覆盖原子改名;改名返回成功才是本次提交证据
                failureOutcome = OutputCommitOutcome.MoveFailed;
                var moved = RunWithRetry("移动到输出目录", fullDst, ct, log, options, () =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (SafeExists(ops, fullDst)) return MoveAttempt.DestinationExists;
                    ops.BeforeMove?.Invoke(fullDst);
                    ct.ThrowIfCancellationRequested();
                    if (SafeExists(ops, fullDst)) return MoveAttempt.DestinationExists;
                    try
                    {
                        ops.MoveNoOverwrite(fullSrc, fullDst);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) when (SafeExists(ops, fullDst))
                    {
                        // 改名失败且目标已出现:可能是并发第三方文件,保留目标、不重试不覆盖
                        return MoveAttempt.DestinationExists;
                    }
                    if (SafeExists(ops, fullSrc) || !SafeExists(ops, fullDst))
                        return MoveAttempt.VerifyFailed;
                    try
                    {
                        return ops.GetLength(fullDst) == expectedLength ? MoveAttempt.Committed : MoveAttempt.VerifyFailed;
                    }
                    catch { return MoveAttempt.VerifyFailed; }
                });
                if (moved == MoveAttempt.Committed) return Finish(OutputCommitOutcome.Committed);
                if (moved == MoveAttempt.DestinationExists)
                    return Finish(OutputCommitOutcome.DestinationAlreadyExists, "目标文件已被占用或创建,保留原文件不覆盖");
                return Finish(OutputCommitOutcome.VerifyFailed, "移动完成后校验失败");
            }

            // 跨卷:目标目录内建立本次独占暂存文件(同卷),复制完整并校验长度后再原子改名发布。
            // 复制中断/取消只会留下可证归属的暂存半成品,由 Finish 清掉,最终目标从未被直接写入。
            failureOutcome = OutputCommitOutcome.CopyFailed;
            string candidate;
            try { candidate = ops.MakeStagePath(fullDst); }
            catch (Exception ex) { return Finish(OutputCommitOutcome.CopyFailed, "无法生成暂存路径:" + ex.Message); }
            if (string.IsNullOrWhiteSpace(candidate) ||
                string.Equals(candidate, fullSrc, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate, fullDst, StringComparison.OrdinalIgnoreCase) ||
                SafeExists(ops, candidate))
                return Finish(OutputCommitOutcome.CopyFailed, "暂存路径不可用或已存在");
            stagePath = candidate;

            var copied = RunWithRetry("复制到暂存文件", fullDst, ct, log, options, () =>
            {
                ct.ThrowIfCancellationRequested();
                if (SafeExists(ops, fullDst)) return CopyAttempt.DestinationExists;
                ops.BeforeCopy?.Invoke(stagePath);
                ct.ThrowIfCancellationRequested();
                if (SafeExists(ops, fullDst)) return CopyAttempt.DestinationExists;
                if (SafeExists(ops, stagePath))
                {
                    // 上一轮瞬时失败留下的本次暂存半成品:重试前清掉(只碰这个本次生成的随机暂存路径)
                    try { ops.DeleteFile(stagePath); } catch { }
                }
                ops.CopyToNewFile(fullSrc, stagePath, ct);
                if (!SafeExists(ops, stagePath)) return CopyAttempt.VerifyFailed;
                try
                {
                    return ops.GetLength(stagePath) == expectedLength ? CopyAttempt.Copied : CopyAttempt.VerifyFailed;
                }
                catch { return CopyAttempt.VerifyFailed; }
            });
            if (copied == CopyAttempt.DestinationExists)
                return Finish(OutputCommitOutcome.DestinationAlreadyExists, "目标文件已被占用或创建,保留原文件不覆盖");
            if (copied == CopyAttempt.VerifyFailed)
                return Finish(OutputCommitOutcome.VerifyFailed, "暂存复制完成后校验失败");

            failureOutcome = OutputCommitOutcome.PublishFailed;
            var published = RunWithRetry("发布到输出目录", fullDst, ct, log, options, () =>
            {
                ct.ThrowIfCancellationRequested();
                if (SafeExists(ops, fullDst)) return MoveAttempt.DestinationExists;
                ops.BeforePublish?.Invoke(stagePath);
                ct.ThrowIfCancellationRequested();
                if (SafeExists(ops, fullDst)) return MoveAttempt.DestinationExists;
                try
                {
                    ops.MoveNoOverwrite(stagePath, fullDst);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) when (SafeExists(ops, fullDst))
                {
                    return MoveAttempt.DestinationExists;
                }
                if (SafeExists(ops, stagePath) || !SafeExists(ops, fullDst))
                    return MoveAttempt.VerifyFailed;
                try
                {
                    return ops.GetLength(fullDst) == expectedLength ? MoveAttempt.Committed : MoveAttempt.VerifyFailed;
                }
                catch { return MoveAttempt.VerifyFailed; }
            });
            if (published == MoveAttempt.Committed) return Finish(OutputCommitOutcome.Committed);
            if (published == MoveAttempt.DestinationExists)
                return Finish(OutputCommitOutcome.DestinationAlreadyExists, "发布时目标文件已被占用或创建,保留原文件不覆盖");
            return Finish(OutputCommitOutcome.VerifyFailed, "发布完成后校验失败");
        }
        catch (OperationCanceledException)
        {
            return Finish(OutputCommitOutcome.Canceled, "已取消,仅清理本次临时/暂存输出");
        }
        catch (Exception ex)
        {
            return Finish(failureOutcome, ex.Message);
        }
    }

    /// <summary>默认跨卷复制:FileMode.CreateNew 独占创建暂存文件,分块复制并检查取消,落盘 flush。</summary>
    public static void CopyToNewFile(string sourcePath, string stagePath, CancellationToken ct)
    {
        const int BufferSize = 81920;
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        using var dst = new FileStream(stagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan);
        var buffer = new byte[BufferSize];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = src.Read(buffer, 0, buffer.Length);
            if (n <= 0) break;
            dst.Write(buffer, 0, n);
        }
        ct.ThrowIfCancellationRequested();
        dst.Flush(flushToDisk: true);
    }

    /// <summary>在目标目录内生成随机独占暂存路径(同卷,便于原子改名发布;保留扩展名)。</summary>
    public static string MakeStagePath(string destinationPath)
    {
        string dir = Path.GetDirectoryName(destinationPath) ?? "";
        string stem = Path.GetFileNameWithoutExtension(destinationPath);
        if (stem.Length > 60) stem = stem[..60];
        string ext = Path.GetExtension(destinationPath);
        return Path.Combine(dir, $".{stem}.{Guid.NewGuid():N}.alhstage{ext}");
    }

    /// <summary>真实卷判定:用 GetVolumePathNameW 取挂载根比较(不靠盘符前缀/词法路径);判定失败按跨卷走安全暂存。</summary>
    public static bool IsSameVolume(string sourcePath, string destinationPath)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return false;
            string? srcDir = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
            string? dstDir = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
            if (string.IsNullOrEmpty(srcDir) || string.IsNullOrEmpty(dstDir)) return false;
            string? srcVol = GetVolumePathNameSafe(srcDir);
            string? dstVol = GetVolumePathNameSafe(dstDir);
            return !string.IsNullOrEmpty(srcVol) && !string.IsNullOrEmpty(dstVol)
                && string.Equals(srcVol, dstVol, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private enum MoveAttempt { Committed, DestinationExists, VerifyFailed }
    private enum CopyAttempt { Copied, DestinationExists, VerifyFailed }

    private static T RunWithRetry<T>(string action, string path, CancellationToken ct, Action<string>? log,
        OutputCommitOptions options, Func<T> op)
    {
        int maxRetries = Math.Max(0, options.MaxRetries);
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                T result = op();
                // 操作已经成功，日志出口异常不能触发第二次移动。
                if (attempt > 1)
                {
                    try { log?.Invoke("[输出提交] " + IO_RETRY.DescribeRecovered(action, path, attempt - 1)); }
                    catch { }
                }
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (IO_RETRY.IsTransientShareViolation(ex))
            {
                if (attempt > maxRetries) throw new IOException(IO_RETRY.DescribeGiveUp(action, path, ex), ex);
                if (attempt == 1) log?.Invoke("[输出提交] " + IO_RETRY.DescribeTransient(action, path, attempt, ex));
                int delay = Math.Max(0, options.DelayMs?.Invoke(attempt) ?? IO_RETRY.DelayMsFor(attempt));
                if (ct.CanBeCanceled)
                {
                    if (ct.WaitHandle.WaitOne(delay)) ct.ThrowIfCancellationRequested();
                }
                else
                {
                    Thread.Sleep(delay);
                }
            }
        }
    }

    private static bool SafeExists(OutputCommitOps ops, string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { return ops.Exists(path!); } catch { return false; }
    }

    private static string? GetVolumePathNameSafe(string dir)
    {
        try
        {
            var sb = new StringBuilder(1024);
            return GetVolumePathNameW(dir, sb, (uint)sb.Capacity) && sb.Length > 0 ? sb.ToString() : null;
        }
        catch { return null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string lpszFileName, StringBuilder lpszVolumePathName, uint cchBufferLength);
}
