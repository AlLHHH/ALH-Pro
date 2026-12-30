using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AlhPro.Core;
using Xunit;

namespace AlhPro.Tests;

public sealed class MotionBlurIoTests
{
    [Fact]
    public async Task StaticFramesObserveWriteFailureWithoutSchedulingAnotherWrite()
    {
        var io = new FrameIoTasks();
        var full = new IOException("临时盘空间不足");
        io.StartWrite(() => throw full, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var failure = await Assert.ThrowsAsync<IOException>(async () =>
        {
            while (true)
            {
                await io.BeforeFrameAsync(null, timeout.Token);
                await Task.Delay(1, timeout.Token);
            }
        });
        Assert.Same(full, failure);
        await io.DrainAfterErrorAsync((_, _) => Assert.Fail("已经传播的异常不能被重复记录"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PauseCallbackDrainsPendingIoBeforeWaitingForResume(bool writing)
    {
        var io = new FrameIoTasks();
        using var pauseRequested = new ManualResetEventSlim();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new IOException("后台读写失败");
        void FailAfterPause()
        {
            Assert.True(pauseRequested.Wait(TimeSpan.FromSeconds(5)));
            throw error;
        }
        if (writing) io.StartWrite(FailAfterPause, default);
        else io.StartRead(() => throw error, default);
        Task paused = io.BeforeFrameAsync(() =>
        {
            pauseRequested.Set();
            return resume.Task;
        }, default);
        var failure = await Assert.ThrowsAsync<IOException>(() => paused.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(error, failure);
        Assert.False(resume.Task.IsCompleted);
        resume.SetResult();
    }

    [Fact]
    public async Task FailureCleanupObservesBothExceptionsAndReleasesBothBuffers()
    {
        var io = new FrameIoTasks();
        var read = new InvalidDataException("损坏帧");
        var write = new IOException("磁盘已满");
        io.StartRead(() => throw read, default);
        io.StartWrite(() => throw write, default);
        var logged = new List<Exception>();
        await io.DrainAfterErrorAsync((_, ex) => logged.Add(ex));
        Assert.Contains(read, logged);
        Assert.Contains(write, logged);
        io.StartRead(() => { }, default);
        io.StartWrite(() => { }, default);
        await io.BeforeFrameAsync(null, default);
        await io.FinishWriteAsync();
    }

    // 与 MotionRifePerformanceTests 共用已构建应用的入口，让常规测试项目仍然只依赖 Core。
    private sealed class AppFactAttribute : FactAttribute
    {
        public AppFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ALH_RIFE_TEST_APP")))
                Skip = "Requires a Windows x64 build and ALH_RIFE_TEST_APP.";
        }
    }

    private static T ServiceMethod<T>(string name) where T : Delegate =>
        Assembly.LoadFrom(Environment.GetEnvironmentVariable("ALH_RIFE_TEST_APP")!)
            .GetType("ALHPro.VideoService", throwOnError: true)!
            .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate<T>();

    private delegate void Preflight(int width, int height, double fps, MotionBlurSettings settings,
        int gpu, bool memory, CancellationToken ct);

    [AppFact]
    public void ExplicitCpuNeverStartsHardwareOrFallsBackToTheFileRoute()
    {
        var resolve = ServiceMethod<Func<int, int>>("ResolveBlurDmlDevice");
        Assert.Contains("仅 CPU", Assert.Throws<InvalidOperationException>(() => resolve(-1)).Message);
        var preflight = ServiceMethod<Preflight>("PreflightMotionBlur");
        var error = Assert.ThrowsAny<Exception>(() => preflight(32, 32, 25, new(1, 80, 90, 0), -1, true, default));
        Assert.Contains("仅 CPU", error.Message);
        Assert.False((bool)error.GetType().GetProperty("AllowRouteFallback")!.GetValue(error)!);
        preflight(32, 32, 25, new(0, 80, 90, 0), -1, true, default);
    }

    private delegate DxgiAdapterInfo SelectAdapter(int gpu, DxgiAdapterInfo? verified,
        Func<(int Id, string Name)[]> snapshot, Action wait, Func<List<DxgiAdapterInfo>> hardware,
        CancellationToken ct);

    [AppFact]
    public void EnumerationFinishingDuringDxgiLookupPreservesTheSelectedAdapter()
    {
        var select = ServiceMethod<SelectAdapter>("SelectBlurAdapter");
        var integrated = new DxgiAdapterInfo(5, "Intel UHD Graphics 620", 128L << 20, false);
        var discrete = new DxgiAdapterInfo(2, "NVIDIA GeForce RTX 4060", 8L << 30, false);
        (int, string)[] devices = [];
        int waits = 0, lookups = 0;
        List<DxgiAdapterInfo> ReadHardware()
        {
            if (++lookups == 1) devices = [(2, integrated.Name), (5, discrete.Name)];
            return [discrete, integrated];
        }
        Assert.Throws<InvalidOperationException>(() => select(-1, null, () => devices, () => waits++, ReadHardware, default));
        Assert.Equal(0, waits);
        Assert.Equal(0, lookups);
        Assert.Equal(integrated, select(2, null, () => devices, () => waits++, ReadHardware, default));
        Assert.Equal(1, waits);
        Assert.Equal(2, lookups);
        // 设备表已知时，选中卡消失或无法匹配不能静默改走另一张卡。
        Assert.Throws<InvalidOperationException>(() => select(2, null, () => devices, () => { }, () => [discrete], default));
        Assert.Throws<InvalidOperationException>(() => select(7, null, () => devices, () => { }, ReadHardware, default));
        // 正式会话遇到空表时仍复核预检卡；一直没有 Vulkan 时保留硬件 DXGI 兜底。
        devices = [];
        Assert.Equal(integrated, select(2, integrated, () => devices, () => waits++, ReadHardware, default));
        Assert.Equal(1, waits);
        Assert.Equal(discrete, select(2, null, () => devices, () => waits++, ReadHardware, default));
        Assert.Equal(2, waits);
    }

    [AppFact]
    public void MidStreamInferenceFailureAllowsOnlyRecoverableGpuMemoryErrorsToRetry()
    {
        var process = ServiceMethod<Func<MotionBlurProcessor, bool, byte[]?, long, CancellationToken, bool>>("ProcessBlurFrame");
        Exception Inject(Exception cause, bool dml = true)
        {
            int pairs = 0;
            using var processor = new MotionBlurProcessor(32, 32, 25, new(1, 80, 90, 0), null,
                (_, _, _, _, _, dst) =>
                {
                    if (++pairs == 2) throw cause;
                    Array.Fill(dst, (byte)128);
                });
            byte[] frame = new byte[32 * 32 * 3];
            Array.Fill(frame, (byte)100);
            Assert.False(process(processor, dml, frame, 0, default));
            Array.Fill(frame, (byte)104);
            Assert.True(process(processor, dml, frame, 40_000, default));
            Array.Fill(frame, (byte)108);
            var error = Assert.ThrowsAny<Exception>(() => process(processor, dml, frame, 80_000, default));
            Assert.Equal(2, pairs);
            return error;
        }
        foreach (var (cause, dml, allow) in new (Exception, bool, bool)[]
        {
            (new InvalidOperationException("NaN/Inf"), true, false),
            (new InvalidDataException("ALH 采样失败"), false, false),
            (new InvalidOperationException("E_OUTOFMEMORY") { HResult = unchecked((int)0x887A0005) }, true, false),
            (new InvalidOperationException("显存不足"), false, false),
            (new InvalidOperationException("DML") { HResult = unchecked((int)0x8007000E) }, true, true)
        })
        {
            var error = Inject(cause, dml);
            Assert.Same(cause, error.InnerException);
            Assert.Equal("BlurEngineException", error.GetType().Name);
            Assert.Equal(allow, error.GetType().GetProperty("AllowRouteFallback")!.GetValue(error));
            Assert.Same(error, MemoryVideoLimits.PickPipelineException([new OperationCanceledException(), error], false));
        }
        var canceled = new OperationCanceledException();
        Assert.Same(canceled, Inject(canceled));
        var oom = new OutOfMemoryException();
        Assert.Same(oom, Inject(oom));
    }

    private delegate void VerifyProbe(DxgiAdapterInfo device, (string Path, long Size, DateTime Written) model,
        Func<int> tile, Action<byte[], byte[], int, int, float, byte[]> interpolate, CancellationToken ct);

    [AppFact]
    public void ProbeCachesOnlySuccessOnSameDeviceModelVersionAndTile()
    {
        var verify = ServiceMethod<VerifyProbe>("VerifyBlurRife");
        var fingerprint = ServiceMethod<Func<string, (string, long, DateTime)>>("BlurModelFingerprint");
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "rife49.onnx");
        File.WriteAllText(path, "test");
        var first = fingerprint(path);
        int calls = 0, tile = 0;
        void Pass(byte[] left, byte[] right, int w, int h, float t, byte[] output)
        {
            calls++;
            Assert.Equal(.5f, t);
            if (tile > 0) Assert.True(w > tile + 32);
            MemoryRifeProbe.Paint(output, w, h, 1);
        }
        void Run(DxgiAdapterInfo device) => verify(device, fingerprint(path), () => tile, Pass, default);
        var gpu = new DxgiAdapterInfo(4001, "Test adapter", 0, false);
        Assert.Throws<InvalidDataException>(() => verify(gpu, first, () => tile, (_, _, _, _, _, _) => { }, default));
        Assert.Throws<IOException>(() => verify(gpu, first, () => tile, (_, _, _, _, _, _) => throw new IOException(), default));
        using (var stop = new CancellationTokenSource())
        {
            Assert.Throws<OperationCanceledException>(() => verify(gpu, first, () => tile, (_, _, w, h, _, output) =>
            {
                MemoryRifeProbe.Paint(output, w, h, 1);
                stop.Cancel();
            }, stop.Token));
        }
        Run(gpu);
        Run(gpu);
        Assert.Equal(1, calls);
        Run(gpu with { Index = 4002 });
        Run(gpu);
        Assert.Equal(2, calls);
        tile = 512;
        Run(gpu);
        tile = 0;
        Run(gpu);
        tile = 512;
        Run(gpu);
        Assert.Equal(3, calls);
        File.SetLastWriteTimeUtc(path, first.Item3.AddMinutes(2));
        Run(gpu);
        Assert.Equal(4, calls);
        var written = File.GetLastWriteTimeUtc(path);
        File.AppendAllText(path, "x");
        File.SetLastWriteTimeUtc(path, written);
        Run(gpu);
        Assert.Equal(5, calls);
        string other = Path.Combine(Directory.CreateDirectory(Path.Combine(dir.Path, "other")).FullName, "rife49.onnx");
        File.Copy(path, other);
        verify(gpu, fingerprint(other), () => tile, Pass, default);
        Assert.Equal(6, calls);
        verify(gpu with { Name = "New adapter" }, fingerprint(other), () => tile, Pass, default);
        Assert.Equal(7, calls);
    }

    [AppFact]
    public async Task ConcurrentProbesShareSuccessButDoNotPublishChangedWeights()
    {
        var verify = ServiceMethod<VerifyProbe>("VerifyBlurRife");
        var fingerprint = ServiceMethod<Func<string, (string, long, DateTime)>>("BlurModelFingerprint");
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "rife49.onnx");
        File.WriteAllText(path, "v1");
        var gpu = new DxgiAdapterInfo(4003, "Test adapter", 0, false);
        Assert.Throws<InvalidDataException>(() => verify(gpu, fingerprint(path), () => 0, (_, _, w, h, _, output) =>
        {
            MemoryRifeProbe.Paint(output, w, h, 1);
            File.AppendAllText(path, "-changed");
        }, default));
        int count = 0;
        var stamp = fingerprint(path);
        void Run() => verify(gpu, stamp, () => 0, (_, _, w, h, _, output) =>
        {
            Interlocked.Increment(ref count);
            MemoryRifeProbe.Paint(output, w, h, 1);
        }, default);
        await Task.WhenAll(Task.Run(Run), Task.Run(Run), Task.Run(Run));
        Assert.Equal(1, count);
    }

    private delegate Task ApplyBlur(string directory, double fps, IReadOnlyList<double>? durations,
        MotionBlurSettings settings, int gpu, IProgress<(int, string)>? progress, Func<Task>? pause,
        CancellationToken ct, int pctFrom, int pctTo);

    [AppFact]
    public async Task CorruptFramesAreIdentifiedByPathAndNeverSilentlyReplaced()
    {
        var apply = ServiceMethod<ApplyBlur>("ApplyMotionBlurAsync");
        using var dir = new TempFolder();
        string first = Path.Combine(dir.Path, "frame_000001.jpg");
        string second = Path.Combine(dir.Path, "frame_000002.jpg");
        File.WriteAllBytes(second, []);
        Task Run() => apply(dir.Path, 25, null, new(0, 80, 90, 0), -1, null, null, default, 0, 100);
        foreach (var damaged in new byte[][] { [], [0xff, 0xd8, 1, 2], [1, 2, 3, 4] })
        {
            File.WriteAllBytes(first, damaged);
            var failure = await Assert.ThrowsAsync<InvalidDataException>(Run);
            Assert.Contains(first, failure.Message);
            Assert.Equal(damaged, File.ReadAllBytes(first));
        }

        // 正常首帧 + 在预读线程解码失败的第二帧，再补回正常 JPEG 跑完整个流水线。
        SaveMovingFrame(first, 40);
        var original = File.ReadAllBytes(first);
        Assert.Contains(second, (await Assert.ThrowsAsync<InvalidDataException>(Run)).Message);
        Assert.Equal(original, File.ReadAllBytes(first));
        File.Copy(first, second, true);
        await Run();
        Assert.Equal(original, File.ReadAllBytes(second));
        Assert.Empty(Directory.GetFiles(dir.Path, "blur-*.tmp"));
    }

    [AppFact]
    public async Task ZeroIntervalSkipsExposureAndLockedOutputReportsTargetWithoutLosingOriginal()
    {
        var apply = ServiceMethod<ApplyBlur>("ApplyMotionBlurAsync");
        using var dir = new TempFolder();
        string first = Path.Combine(dir.Path, "frame_000001.jpg");
        string second = Path.Combine(dir.Path, "frame_000002.jpg");
        SaveMovingFrame(first, 40);
        SaveMovingFrame(second, 50);
        var original = File.ReadAllBytes(first);
        Task Run(double interval) => apply(dir.Path, 25, [interval, .04], new(0, 85, 90, 0),
            -1, null, null, default, 0, 100);
        await Run(0);
        Assert.Equal(original, File.ReadAllBytes(first));
        using (File.Open(first, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => Run(.04));
            Assert.Contains(first, failure.Message);
        }
        Assert.Equal(original, File.ReadAllBytes(first));
        Assert.Empty(Directory.GetFiles(dir.Path, "blur-*.tmp"));
        await Run(.04);
        Assert.NotEqual(original, File.ReadAllBytes(first));
        Assert.Empty(Directory.GetFiles(dir.Path, "blur-*.tmp"));
    }

    private static void SaveMovingFrame(string path, int x)
    {
        var drawing = Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(
            Environment.GetEnvironmentVariable("ALH_RIFE_TEST_APP"))!, "System.Drawing.Common.dll"));
        var bitmapType = drawing.GetType("System.Drawing.Bitmap", true)!;
        var formatType = drawing.GetType("System.Drawing.Imaging.ImageFormat", true)!;
        using var bmp = (IDisposable)Activator.CreateInstance(bitmapType, 192, 128)!;
        var pixel = bitmapType.GetMethod("SetPixel")!.CreateDelegate<Action<int, int, Color>>(bmp);
        for (int y = 32; y < 96; y++)
        for (int i = 0; i < 54; i++)
        {
            int value = 230 - i % 8 * 5;
            pixel(x + i, y, Color.FromArgb(value, value, value));
        }
        bitmapType.GetMethod("Save", [typeof(string), formatType])!.Invoke(bmp,
            [path, formatType.GetProperty("Jpeg")!.GetValue(null)]);
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("alh-blur-io-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
