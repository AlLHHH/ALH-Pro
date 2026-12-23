using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

/// <summary>
/// 第二轮返修:最终输出提交的真实文件行为测试(临时目录 + 故障注入,直接跑 OutputCommitRules.CommitOwnedTempFile)。
/// 覆盖:正常同卷/跨卷提交、预存目标(源与目标都存在)、并发抢占(同卷移动前/移动瞬间、跨卷发布前)、
/// 跨卷复制中断/取消、源文件锁定(释放后重试成功/永久失败)、取消前清理自有临时文件;每个用例都核对
/// 清理后磁盘上实际存在哪些文件(只清理本次自有临时与暂存,绝不覆盖/删除第三方目标)。
/// </summary>
public sealed class OutputCommitBehaviorTests : IDisposable
{
    private readonly string _root;
    private readonly string _srcDir;
    private readonly string _outDir;

    public OutputCommitBehaviorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "alh_commit_behavior_" + Guid.NewGuid().ToString("N"));
        _srcDir = Path.Combine(_root, "src");
        _outDir = Path.Combine(_root, "out");
        Directory.CreateDirectory(_srcDir);
        Directory.CreateDirectory(_outDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private (string Src, string Dst) Paths(string stem = "输出")
    {
        string id = Guid.NewGuid().ToString("N");
        return (Path.Combine(_srcDir, $"{stem}_{id}.jpg"), Path.Combine(_outDir, $"{stem}_{id}.jpg"));
    }

    private static void Write(string path, string text) => File.WriteAllText(path, text);
    private static string Read(string path) => File.ReadAllText(path);

    private void AssertNoStageLeft()
    {
        var stages = Directory.EnumerateFiles(_outDir, "*", SearchOption.AllDirectories)
            .Where(f => f.Contains(".alhstage", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.True(stages.Length == 0, "残留本次暂存文件:" + string.Join(" | ", stages));
    }

    private static void AssertResult(OutputCommitResult r, bool success, OutputCommitOutcome outcome,
        bool sourceExists, bool destExists, bool stageExists)
    {
        Assert.Equal(success, r.Success);
        Assert.Equal(outcome, r.Outcome);
        Assert.Equal(sourceExists, r.SourceExists);
        Assert.Equal(destExists, r.DestinationExists);
        Assert.Equal(stageExists, r.StageExists);
    }

    // ---------- 正常提交 ----------

    [Fact]
    public void Normal_same_volume_commit_moves_file_and_removes_source()
    {
        var (src, dst) = Paths();
        Write(src, "GOOD-IMAGE");

        var r = OutputCommitRules.CommitOwnedTempFile(src, dst);

        AssertResult(r, true, OutputCommitOutcome.Committed, sourceExists: false, destExists: true, stageExists: false);
        Assert.False(File.Exists(src));
        Assert.True(File.Exists(dst));
        Assert.Equal("GOOD-IMAGE", Read(dst));
        AssertNoStageLeft();
    }

    [Fact]
    public void Normal_cross_volume_commit_copies_to_stage_publishes_and_removes_source()
    {
        var (src, dst) = Paths();
        string body = "CROSS-VOLUME-GOOD-DATA-" + new string('x', 4096);
        Write(src, body);
        // 强制走跨卷分支(真实跨卷由 SameVolume 判定;此处注入 false 以在单临时目录稳定覆盖复制/发布链)
        var ops = new OutputCommitOps { SameVolume = (_, _) => false };

        var r = OutputCommitRules.CommitOwnedTempFile(src, dst, ct: default, log: null, ops: ops);

        AssertResult(r, true, OutputCommitOutcome.Committed, sourceExists: false, destExists: true, stageExists: false);
        Assert.False(File.Exists(src));
        Assert.Equal(body, Read(dst));
        AssertNoStageLeft();
    }

    // ---------- 源和目标都存在 / 预存目标 ----------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Preexisting_destination_is_preserved_and_owned_temp_is_cleaned(bool sameVolume)
    {
        var (src, dst) = Paths();
        Write(src, "NEW-TEMP-OUTPUT");
        Write(dst, "USER-OLD-FILE");
        var ops = new OutputCommitOps { SameVolume = (_, _) => sameVolume };

        var r = OutputCommitRules.CommitOwnedTempFile(src, dst, ct: default, log: null, ops: ops);

        AssertResult(r, false, OutputCommitOutcome.DestinationAlreadyExists,
            sourceExists: false, destExists: true, stageExists: false);
        Assert.False(File.Exists(src));           // 自有临时文件清理
        Assert.True(File.Exists(dst));            // 预存目标保留
        Assert.Equal("USER-OLD-FILE", Read(dst)); // 内容未被覆盖
        AssertNoStageLeft();
    }

    // ---------- 并发抢占 ----------

    [Fact]
    public void Concurrent_target_created_in_before_move_hook_is_preserved()
    {
        var (src, dst) = Paths();
        Write(src, "OURS");
        var ops = new OutputCommitOps
        {
            SameVolume = (_, _) => true,
            BeforeMove = target => Write(target, "THIRD-PARTY-CREATED"),
        };

        var r = OutputCommitRules.CommitOwnedTempFile(src, dst, ct: default, log: null, ops: ops);

        AssertResult(r, false, OutputCommitOutcome.DestinationAlreadyExists,
            sourceExists: false, destExists: true, stageExists: false);
        Assert.Equal("THIRD-PARTY-CREATED", Read(dst));
        Assert.False(File.Exists(src));
        AssertNoStageLeft();
    }

    [Fact]
    public void Concurrent_target_appearing_inside_move_exception_is_preserved()
    {
        var (src, dst) = Paths();
        Write(src, "OURS");
        var ops = new OutputCommitOps
        {
            SameVolume = (_, _) => true,
            // 模拟检查通过后、改名瞬间第三方抢占了目标:本次移动抛异常,但目标已存在
            MoveNoOverwrite = (s, d) =>
            {
                Write(d, "THIRD-PARTY-RACE");
                throw new IOException("模拟移动瞬间目标被占用/创建");
            },
        };

        var r = OutputCommitRules.CommitOwnedTempFile(src, dst, ct: default, log: null, ops: ops);

        AssertResult(r, false, OutputCommitOutcome.DestinationAlreadyExists,
            sourceExists: false, destExists: true, stageExists: false);
        Assert.Equal("THIRD-PARTY-RACE", Read(dst));
        Assert.False(File.Exists(src));
        AssertNoStageLeft();
    }

    [Fact]
    public void Concurrent_target_created_before_cross_volume_publish_is_preserved_and_stage_is_cleaned()
    {
        var (src, dst) = Paths();
        Write(src, "OURS");
        string? seenStage = null;
        var ops = new OutputCommitOps
        {
            SameVolume = (_, _) => false,
            BeforePublish = stage =>
            {
                seenStage = stage;
                Assert.True(File.Exists(stage), "复制完成后应存在暂存文件,再进发布钩子");
                Write(dst, "THIRD-PARTY-DURING-PUBLISH");
            },
        };

        var r = OutputCommitRules.CommitOwnedTempFile(src, dst, ct: default, log: null, ops: ops);

        AssertResult(r, false, OutputCommitOutcome.DestinationAlreadyExists,
            sourceExists: false, destExists: true, stageExists: false);
        Assert.NotNull(seenStage);
        Assert.False(File.Exists(seenStage!));                    // 自有暂存清理
        Assert.Equal("THIRD-PARTY-DURING-PUBLISH", Read(dst));    // 第三方目标保留
        Assert.False(File.Exists(src));
        AssertNoStageLeft();
    }

    // ---------- 跨卷复制中断 / 取消 ----------

    [Fact]
    public void Cross_volume_copy_interruption_cleans_partial_stage_and_source_without_creating_target()
    {
        var (src, dst) = Paths();
        Write(src, "OURS");
        string? partialStage = null;
        var ops = new OutputCommitOps
        {
            SameVolume = (_, _) => false,
            CopyToNewFile = (s, stage, ct) =>
            {
                partialStage = stage;
                Write(stage, "HALF-WRITTEN-PARTIAL");
                throw new IOException("模拟跨卷复制中断(磁盘满/断线)");
            },
        };

        var r = OutputCommitRules.CommitOwnedTempFile(src, dst, ct: default, log: null, ops: ops);

        AssertResult(r, false, OutputCommitOutcome.CopyFailed,
            sourceExists: false, destExists: false, stageExists: false);
        Assert.NotNull(partialStage);
        Assert.False(File.Exists(partialStage!)); // 只清此次自有暂存半成品
        Assert.False(File.Exists(dst));           // 最终路径从未出现半截成品
        Assert.False(File.Exists(src));
        AssertNoStageLeft();
    }

    [Fact]
    public void Cross_volume_copy_cancellation_cleans_partial_stage_and_source_without_touching_target()
    {
        var (src, dst) = Paths();
        Write(src, "OURS");
        using var cts = new CancellationTokenSource();
        string? partialStage = null;
        var ops = new OutputCommitOps
        {
            SameVolume = (_, _) => false,
            CopyToNewFile = (s, stage, ct) =>
            {
                partialStage = stage;
                Write(stage, "PARTIAL-BEFORE-CANCEL");
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
            },
        };

        var r = OutputCommitRules.CommitOwnedTempFile(src, dst, cts.Token, log: null, ops: ops);

        AssertResult(r, false, OutputCommitOutcome.Canceled,
            sourceExists: false, destExists: false, stageExists: false);
        Assert.NotNull(partialStage);
        Assert.False(File.Exists(partialStage!));
        Assert.False(File.Exists(dst));
        Assert.False(File.Exists(src));
        AssertNoStageLeft();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancel_before_start_cleans_owned_temp_and_preserves_target(bool preexistingTarget)
    {
        var (src, dst) = Paths();
        Write(src, "OUR-TEMP");
        if (preexistingTarget) Write(dst, "USER-OLD");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var r = OutputCommitRules.CommitOwnedTempFile(src, dst, cts.Token);

        AssertResult(r, false, OutputCommitOutcome.Canceled,
            sourceExists: false, destExists: preexistingTarget, stageExists: false);
        Assert.False(File.Exists(src)); // 取消清自有临时
        if (preexistingTarget)
            Assert.Equal("USER-OLD", Read(dst)); // 不碰预存目标
        else
            Assert.False(File.Exists(dst));      // 调度前取消也不产生目标
        AssertNoStageLeft();
    }

    // ---------- 锁定 / 重试 ----------

    [Fact]
    public async Task Transient_source_lock_released_during_retry_eventually_commits()
    {
        var (src, dst) = Paths();
        Write(src, "LOCK-RETRY-TARGET");
        var options = new OutputCommitOptions { MaxRetries = 8, DelayMs = _ => 25 };
        using var held = new FileStream(src, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        int releasedOnTransient = 0;
        void ReleaseLockOnFirstTransient(string message)
        {
            // 第一次撞上瞬时占用日志后立刻释放锁,避免依赖 80ms 挂钟等待在并行测试负载下与重试预算赛跑
            if (message.Contains("HResult=", StringComparison.Ordinal)
                && Interlocked.Exchange(ref releasedOnTransient, 1) == 0)
            {
                held.Dispose();
            }
        }

        var task = Task.Run(() =>
            OutputCommitRules.CommitOwnedTempFile(src, dst, ct: default, log: ReleaseLockOnFirstTransient, ops: null, options: options));
        var result = await task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, Volatile.Read(ref releasedOnTransient)); // 确认真撞上瞬时占用并进入重试
        AssertResult(result, true, OutputCommitOutcome.Committed,
            sourceExists: false, destExists: true, stageExists: false);
        Assert.Equal("LOCK-RETRY-TARGET", Read(dst));
        AssertNoStageLeft();
    }

    [Fact]
    public void Permanent_source_lock_fails_and_reports_source_still_present_and_target_absent()
    {
        var (src, dst) = Paths();
        Write(src, "LOCKED-TEMP");
        var options = new OutputCommitOptions { MaxRetries = 1, DelayMs = _ => 1 };
        using var held = new FileStream(src, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var sw = Stopwatch.StartNew();
        var r = OutputCommitRules.CommitOwnedTempFile(src, dst, ct: default, log: null, ops: null, options: options);
        sw.Stop();

        // 实际文件状态:目标不存在;源临时虽属本次但被占用删不掉 ⇒ 如实报告仍存在
        AssertResult(r, false, OutputCommitOutcome.MoveFailed,
            sourceExists: true, destExists: false, stageExists: false);
        Assert.True(File.Exists(src));
        Assert.False(File.Exists(dst));
        Assert.False(string.IsNullOrWhiteSpace(r.Error));
        Assert.True(sw.ElapsedMilliseconds < 5000, "短退避选项未生效,永久锁不应长时间等待");
        AssertNoStageLeft();
    }

    // ---------- 安全边界 ----------

    [Fact]
    public void Same_volume_detection_uses_mounted_volume_not_lexical_path_prefix()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (src, dst) = Paths();
        Assert.True(OutputCommitRules.IsSameVolume(src, dst), "同一临时卷应判为同卷");
        string? root = Path.GetPathRoot(Path.GetFullPath(src));
        var other = DriveInfo.GetDrives().FirstOrDefault(d =>
            d.IsReady && d.DriveType == DriveType.Fixed
            && Directory.Exists(d.RootDirectory.FullName)
            && !string.Equals(d.RootDirectory.FullName.TrimEnd('\\'), root?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (other != null)
        {
            Assert.False(OutputCommitRules.IsSameVolume(src, Path.Combine(other.RootDirectory.FullName, "x.jpg")),
                "不同盘符/卷应判为跨卷,走目标目录暂存再原子发布");
        }
    }

    [Fact]
    public void Same_path_commit_is_rejected_without_deleting_the_file()
    {
        var (src, _) = Paths();
        Write(src, "KEEP-ME");

        var r = OutputCommitRules.CommitOwnedTempFile(src, src);

        Assert.False(r.Success);
        Assert.Equal(OutputCommitOutcome.InvalidPaths, r.Outcome);
        Assert.True(File.Exists(src));
        Assert.Equal("KEEP-ME", Read(src));
    }
}
