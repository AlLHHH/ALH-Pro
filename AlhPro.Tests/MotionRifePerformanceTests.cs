using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using AlhPro.Core;
using Xunit;
using Xunit.Abstractions;

namespace AlhPro.Tests;

public sealed class MotionRifePerformanceTests(ITestOutputHelper log)
{
    private static string ReadUi(string relative, [CallerFilePath] string file = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(file)!, "..", "ImgUpscalerUI", relative));

    private static string ReadRife([CallerFilePath] string file = "") =>
        ReadUi(Path.Combine("MemoryVideo", "MemoryDmlRife.cs"), file);

    [Fact]
    public void PrepareAndBindBothImagesOncePerTileBeforeRunningThePhases()
    {
        // The CPU-only test project does not reference WinUI or ONNX Runtime.
        string code = ReadRife();
        int tile = code.IndexOf("for (int col = 0; col < grid.Cols; col++)", StringComparison.Ordinal);
        int phases = code.IndexOf("i < times.Length", StringComparison.Ordinal);
        int run = code.IndexOf("session.RunWithBinding", StringComparison.Ordinal);
        Assert.True(tile >= 0 && tile < phases && phases < run);
        string prepare = code[tile..phases];
        Assert.Contains("BuildImageTensor(ref _left, left,", prepare);
        Assert.Contains("BuildImageTensor(ref _right, right,", prepare);
        Assert.Contains("BindInput(\"img0\"", prepare);
        Assert.Contains("BindInput(\"img1\"", prepare);
        Assert.Contains("BindOutput(", prepare);
        Assert.Contains("BindInput(\"timestep\"", code[phases..run]);
        Assert.DoesNotContain("BuildImageTensor(", code[phases..]);
        Assert.DoesNotContain("CopyTo(_result)", code);
        Assert.Contains("WriteI420FromTensor(", code[run..]);
        Assert.DoesNotContain("ConvertToI420(", code);
        Assert.Contains("IsPersistentDeviceError", code);
        Assert.Contains("IsVramShortage", code);
        Assert.Contains("ActualDmlDeviceOfSession(session) != _device", code);
    }

    [Fact]
    public void DeviceCompatibilityContractsAreWiredCorrectly()
    {
        string safeRender = ReadUi("SafeRender.cs");
        Assert.Contains("GetVramSnapshotForDml(int dmlDevice, bool refreshFree = false)", safeRender);
        Assert.Contains("ReadVramSnapshot(-1, name, refreshFree, adapters)", safeRender);
        Assert.Contains("DedicatedVramBytes >= AlhPro.Core.DmlDeviceRouting.OneGiB", safeRender);
        Assert.Contains("AlhPro.Core.GpuName.IsIntegrated(targetName)", safeRender);
        Assert.Contains("AvailableRamNowGB() => ProbeFreeRam(double.NaN)", safeRender);
        Assert.DoesNotContain("GlobalMemoryStatusEx(ref mi) && mi.ullAvailPhys > 0", safeRender);

        string rifeService = ReadUi("RifeOnnxService.cs");
        Assert.Contains("ResolveInterpTile(int w, int h, int concurrency, double vramGb, bool integrated = false)", rifeService);
        Assert.Contains("CreateSessionsCore(1, dmlDevice, budgetGb, requireDml: true, integrated: integrated)", rifeService);
        Assert.Contains("CreateSessionsCore(concurrency, dmlDevice, budgetGb, requireDml: false)", rifeService);
        Assert.Contains("AppendDmlProvider(dmlDevice, requireDml, opts.AppendExecutionProvider_DML)", rifeService);
        Assert.Contains("ResolveFileTile(w, h, device.Concurrency, device.BudgetGb, device.Integrated)", rifeService);

        string memoryRife = ReadRife();
        Assert.Contains("RifeOnnxService.RequireModelPath()", memoryRife);
        Assert.Contains("VideoService.ResolveBlurDmlDevice(engineGpu)", memoryRife);
        Assert.Contains("=> new(width, height, ct, dmlDevice);", memoryRife);
        Assert.Contains("SafeRender.GetVramSnapshotForDml(_device, refreshFree: true)", memoryRife);
        Assert.Contains("ResolveInterpTile(width, height, 1, _budgetGb, _integrated)", memoryRife);
        Assert.Contains("RebuildSessionAfterOom, _integrated", memoryRife);
        Assert.Contains("_session?.Dispose();", memoryRife);
        Assert.Contains("RifeOnnxService.CreateRequiredDmlSession(_device, _budgetGb, _integrated)", memoryRife);
        Assert.DoesNotContain("RifeOnnxService.CreateSessions(", memoryRife);
    }

    // Opt in on a Windows host by pointing ALH_RIFE_TEST_APP at a built ALHPro.dll.
    private sealed class AppAssemblyFactAttribute : FactAttribute
    {
        public AppAssemblyFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ALH_RIFE_TEST_APP")))
                Skip = "Requires a Windows x64 build and ALH_RIFE_TEST_APP.";
        }
    }

    // Opt in on a Windows DirectML host by pointing ALH_RIFE_TEST_APP at a built
    // ALHPro.dll. Keep test artifacts under the repo so EnginesDir finds rife49.onnx.
    private sealed class DirectMlFactAttribute : FactAttribute
    {
        public DirectMlFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ALH_RIFE_TEST_APP")))
                Skip = "Requires a Windows x64 DirectML build and ALH_RIFE_TEST_APP.";
        }
    }

    private static Type LoadRifeType()
    {
        var app = Assembly.LoadFrom(Environment.GetEnvironmentVariable("ALH_RIFE_TEST_APP")!);
        return app.GetType("ALHPro.MemoryDmlRife", throwOnError: true)!;
    }

    private static (int cols, int rows, int maxPw, int maxPh, long maxArea) CallPlanGrid(
        Type type, int width, int height, int tileLimit, int margin = 16, bool integrated = false)
    {
        var plan = type.GetMethod("PlanTileGrid", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [width, height, tileLimit, margin, integrated])!;
        var gType = plan.GetType();
        int cols = (int)gType.GetProperty("Cols")!.GetValue(plan)!;
        int rows = (int)gType.GetProperty("Rows")!.GetValue(plan)!;
        int maxPw = (int)gType.GetProperty("MaxPw")!.GetValue(plan)!;
        int maxPh = (int)gType.GetProperty("MaxPh")!.GetValue(plan)!;
        long maxArea = (long)gType.GetProperty("MaxTileArea")!.GetValue(plan)!;
        return (cols, rows, maxPw, maxPh, maxArea);
    }

    [AppAssemblyFact]
    public void BalancedTileGridCoversFrameWithoutThinTailsOrBudgetOverrun()
    {
        var type = LoadRifeType();
        var axisStart = type.GetMethod("AxisStart", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<int, int, int, int>>();
        const int margin = 16;
        var cases = new (int w, int h, int tile, int expectCols, int expectRows)[]
        {
            (1920, 1080, 0, 1, 1),
            (1920, 1080, 1024, 2, 1),
            (1920, 1080, 512, 4, 2),
            (1920, 1080, 256, 8, 5),
            (3840, 2160, 1024, 4, 2),
            (3840, 2160, 512, 8, 4),
            (2560, 1440, 1024, 2, 2),
            (1080, 1920, 1024, 1, 2),
            (2050, 1080, 1024, 3, 1),
            (418, 322, 256, 2, 2),
            (1056, 1056, 1024, 1, 1),
            (2, 2, 256, 1, 1),
            (16, 16, 256, 1, 1),
        };
        foreach (var (w, h, tile, expectCols, expectRows) in cases)
        {
            var g = CallPlanGrid(type, w, h, tile, margin);
            Assert.Equal(expectCols, g.cols);
            Assert.Equal(expectRows, g.rows);
            if (tile > 0 && !(w <= tile && h <= tile))
            {
                long budget = (long)(tile + 2 * margin) * (tile + 2 * margin);
                Assert.True(g.maxArea <= budget, $"{w}x{h} t={tile}: {g.maxArea} > {budget}");
            }
            for (int c = 0; c < g.cols; c++)
            {
                int x0 = axisStart(w, g.cols, c), x1 = axisStart(w, g.cols, c + 1);
                Assert.True((x0 & 1) == 0 && x1 > x0);
                Assert.True(((x1 - x0) & 1) == 0);
            }
            Assert.Equal(0, axisStart(w, g.cols, 0));
            Assert.Equal(w, axisStart(w, g.cols, g.cols));
            for (int r = 0; r < g.rows; r++)
            {
                int y0 = axisStart(h, g.rows, r), y1 = axisStart(h, g.rows, r + 1);
                Assert.True((y0 & 1) == 0 && y1 > y0);
                Assert.True(((y1 - y0) & 1) == 0);
            }
            Assert.Equal(0, axisStart(h, g.rows, 0));
            Assert.Equal(h, axisStart(h, g.rows, g.rows));
        }

        // Verify odd dimensions stay valid with non-empty segments.
        var odd = CallPlanGrid(type, 2051, 1081, 1024, margin);
        Assert.Equal(0, axisStart(2051, odd.cols, 0));
        Assert.Equal(2051, axisStart(2051, odd.cols, odd.cols));
        Assert.Equal(0, axisStart(1081, odd.rows, 0));
        Assert.Equal(1081, axisStart(1081, odd.rows, odd.rows));
    }

    [AppAssemblyFact]
    public void FallbackTileShrinksStrictlyAndTerminates()
    {
        var type = LoadRifeType();
        var planMethod = type.GetMethod("PlanTileGrid", BindingFlags.Static | BindingFlags.NonPublic)!;
        var nextMethod = type.GetMethod("TryNextFallbackTile", BindingFlags.Static | BindingFlags.NonPublic)!;

        int[] Trace(int w, int h, int startTile)
        {
            var steps = new List<int>();
            int curTile = startTile;
            object curGrid = planMethod.Invoke(null, [w, h, curTile, 16, false])!;
            long curArea = (long)curGrid.GetType().GetProperty("MaxTileArea")!.GetValue(curGrid)!;
            for (int i = 0; i < 16; i++)
            {
                object?[] args = [curTile, curGrid, w, h, 16, 0, null, false];
                bool ok = (bool)nextMethod.Invoke(null, args)!;
                if (!ok) break;
                int nextTile = (int)args[5]!;
                object nextGrid = args[6]!;
                long nextArea = (long)nextGrid.GetType().GetProperty("MaxTileArea")!.GetValue(nextGrid)!;
                Assert.True(nextArea < curArea, $"{w}x{h}: {nextArea} >= {curArea}");
                steps.Add(nextTile);
                curTile = nextTile;
                curGrid = nextGrid;
                curArea = nextArea;
            }
            return [.. steps];
        }

        Assert.Equal(new[] { 1024, 512, 256, 128 }, Trace(1920, 1080, 0));
        Assert.Equal(new[] { 512, 256, 128 }, Trace(3840, 2160, 1024));
        Assert.Equal(new[] { 128 }, Trace(256, 256, 0));
        Assert.Empty(Trace(128, 128, 0));
        Assert.Equal(new[] { 1024, 512, 256, 128 }, Trace(4096, 2160, 2048));
    }

    [AppAssemblyFact]
    public void IntegratedGpuIsCappedAt512AndNeverRunsWholeFrameAbove512()
    {
        var app = Assembly.LoadFrom(Environment.GetEnvironmentVariable("ALH_RIFE_TEST_APP")!);
        var svcType = app.GetType("ALHPro.RifeOnnxService", throwOnError: true)!;
        var resolve = svcType.GetMethod("ResolveInterpTile", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<int, int, int, double, bool, int>>();

        // 核显大图禁止整帧并封顶 512；显存更紧时照常降到 256。
        Assert.Equal(512, resolve(1920, 1080, 1, 16.0, true));
        Assert.Equal(512, resolve(3840, 2160, 1, 16.0, true));
        Assert.Equal(512, resolve(514, 512, 1, 8.0, true));
        Assert.Equal(256, resolve(1920, 1080, 1, 1.0, true));
        Assert.Equal(0, resolve(512, 512, 1, 4.0, true));

        // 独显行为保持不变。
        Assert.Equal(0, resolve(1920, 1080, 1, 6.0, false));
        Assert.Equal(1024, resolve(3840, 2160, 1, 6.0, false));

        var safeRender = app.GetType("ALHPro.SafeRender", throwOnError: true)!;
        var snapMethod = safeRender.GetMethod("GetVramSnapshotForDml", BindingFlags.Static | BindingFlags.Public)!;
        var parameters = snapMethod.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.Equal(typeof(int), parameters[0].ParameterType);
        Assert.Equal(typeof(bool), parameters[1].ParameterType);
        Assert.True(parameters[1].HasDefaultValue && Equals(parameters[1].DefaultValue, false));
    }

    [AppAssemblyFact]
    public void OrdinaryFileInterpolationReservesBothBordersOnIntegratedGpus()
    {
        var resolve = LoadRifeType().Assembly.GetType("ALHPro.RifeOnnxService")!
            .GetMethod("ResolveFileTile", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<int, int, int, double, bool, int>>();
        Assert.Equal(0, resolve(512, 512, 1, 4, true));
        Assert.Equal(0, resolve(1920, 1080, 1, 6, false));
        Assert.Equal(1024, resolve(3840, 2160, 1, 6, false));
        Assert.Equal(256, resolve(1920, 1080, 2, 2, true));
        foreach (var (w, h) in new[] { (513, 511), (544, 544), (680, 432), (1080, 1920), (3841, 2161) })
        {
            int step = resolve(w, h, 1, 16, true);
            Assert.InRange(step, 1, 480);
            foreach (int extent in new[] { w, h })
            for (int start = 0; start < extent; start += step)
            {
                int end = Math.Min(extent, start + step + 16);
                int length = end - Math.Max(0, start - 16);
                Assert.InRange((length + 3) & ~3, 4, 512);
            }
        }
    }

    [AppAssemblyFact]
    public void PaddedTensorBoundsHoldForIntegratedAndSmallTiles()
    {
        var type = LoadRifeType();
        var resolve = type.Assembly.GetType("ALHPro.RifeOnnxService")!
            .GetMethod("ResolveInterpTile", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<int, int, int, double, bool, int>>();
        var start = type.GetMethod("AxisStart", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<int, int, int, int>>();

        // Independently recompute every RunGrid input extent after clipping overlap and aligning to four.
        int MaxPadded(int size, int parts)
        {
            int max = 0;
            for (int i = 0; i < parts; i++)
            {
                int x = Math.Max(0, start(size, parts, i) - 16);
                int end = Math.Min(size, start(size, parts, i + 1) + 16);
                max = Math.Max(max, (end - x + 3) & ~3);
            }
            return max;
        }

        void Check(int w, int h, int tile, bool integrated, int cap)
        {
            var g = CallPlanGrid(type, w, h, tile, integrated: integrated);
            Assert.Equal(MaxPadded(w, g.cols), g.maxPw);
            Assert.Equal(MaxPadded(h, g.rows), g.maxPh);
            Assert.InRange(g.maxPw, 4, cap);
            Assert.InRange(g.maxPh, 4, cap);
            if (w > cap || h > cap) Assert.True(g.cols * g.rows > 1, $"{w}x{h}, tile {tile}");
        }

        // At 1 GB a 512x512 whole frame still fits; the 256 tier applies once a split is required.
        Assert.Equal(0, resolve(512, 512, 1, 1, true));
        Check(512, 512, 0, true, 512);
        Check(512, 512, 256, true, 288);
        foreach (var (w, h) in new[] { (513, 3), (514, 512), (544, 544), (640, 460),
            (672, 440), (680, 432), (432, 680), (641, 639), (1280, 720), (1282, 722), (1920, 1080),
            (1921, 1081), (2560, 1080), (3840, 2160), (7680, 4320), (16384, 2) })
        {
            Check(w, h, resolve(w, h, 1, 16, true), true, 512);
            int low = resolve(w, h, 1, 1, true);
            Assert.Equal(256, low);
            Check(w, h, low, true, 288);
        }
        Check(1920, 1080, 0, true, 512); // session created for a smaller image
        Check(1920, 1080, 256, false, 288);
        Check(360, 228, 256, false, 288);
        Check(1920, 1080, 128, false, 160);
        Check(200, 128, 128, true, 160);
    }

    [AppAssemblyFact]
    public void IntegratedVramSkipsDedicatedUsageForBothDeviceNumberingSchemes()
    {
        var safe = LoadRifeType().Assembly.GetType("ALHPro.SafeRender")!;
        var dml = safe.GetMethod("ReadDmlVramSnapshot", BindingFlags.NonPublic | BindingFlags.Static)!;
        var gpu = safe.GetMethod("GetVramSnapshotForGpu", BindingFlags.Public | BindingFlags.Static)!;

        static void Check(object snapshot)
        {
            object? Read(string name) => snapshot.GetType().GetProperty(name)!.GetValue(snapshot);
            Assert.True((bool)Read("Integrated")!);
            Assert.False((bool)Read("FreeMeasured")!);
            Assert.Null(Read("FreeGb"));
            Assert.InRange((double)Read("BudgetGb")!, 1, 1.5);
            Assert.Contains("核显", (string)Read("Source")!);
        }

        foreach (var name in new[] { "Intel(R) UHD Graphics 620", "Intel(R) Arc(TM) 140V",
            "Intel(R) Arc(TM) Graphics", "AMD Radeon(TM) 8060S", "AMD Radeon(TM) R5 Graphics" })
        {
            var adapters = new List<DxgiAdapterInfo> { new(3, name, 128L << 20, false) };
            Check(dml.Invoke(null, [3, true, adapters])!);
            adapters.Insert(0, new DxgiAdapterInfo(0, "NVIDIA GeForce RTX 4090", 24L << 30, false));
            Check(dml.Invoke(null, [3, false, adapters])!);
            Check(dml.Invoke(null, [1, true, adapters])!); // absent DXGI ID, never borrow #0
            Check(gpu.Invoke(null, [0, name, true])!);
        }
        Check(dml.Invoke(null, [0, true, new List<DxgiAdapterInfo>()])!);
    }

    [AppAssemblyFact]
    public void RequiredDirectMlRethrowsProviderFaultsWithoutCpuFallback()
    {
        var append = LoadRifeType().Assembly.GetType("ALHPro.RifeOnnxService")!
            .GetMethod("AppendDmlProvider", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<int, bool, Action<int>, bool>>();
        var oom = new Exception("") { HResult = unchecked((int)0x8007000E) };
        var removed = new InvalidOperationException("provider failed",
            new Exception("") { HResult = unchecked((int)0x887A0005) });
        Assert.Same(oom, Assert.Throws<Exception>(() => append(3, true, id =>
        {
            Assert.Equal(3, id);
            throw oom;
        })));
        Assert.True(GpuFault.IsVramShortage(oom));
        Assert.False(append(3, false, _ => throw oom));
        Assert.False(append(-1, false, _ => throw new Exception("CPU explicitly requested")));
        Assert.Throws<ArgumentOutOfRangeException>(() => append(-1, true, _ => { }));
        foreach (bool required in new[] { true, false })
        {
            Assert.Same(removed, Assert.Throws<InvalidOperationException>(() => append(3, required, _ => throw removed)));
            Assert.True(append(3, required, _ => { }));
        }
    }

    [AppAssemblyFact]
    public void MissingModelThrowsFriendlyChineseFileNotFoundException()
    {
        var validate = LoadRifeType().Assembly.GetType("ALHPro.RifeOnnxService")!
            .GetMethod("ValidateModelPath", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string?, string>>();
        var ex = Assert.Throws<FileNotFoundException>(() => validate(null));
        Assert.Contains("缺少 RIFE 模型文件 (engines/rife/rife49.onnx)", ex.Message);
        Assert.Contains("ALH Frame", ex.Message);
        Assert.Equal("rife49.onnx", validate("rife49.onnx"));
    }

    [AppAssemblyFact]
    public void RetryPolicyHandlesVramShortageWithoutSwallowingCancelOrDeviceLoss()
    {
        var type = LoadRifeType();
        var gridType = type.GetNestedType("TileGrid", BindingFlags.NonPublic)!;
        var runRetry = type.GetMethod("RunWithTileRetry", BindingFlags.Static | BindingFlags.NonPublic)!;

        int InvokeRetry(int initialTile, int w, int h, CancellationToken ct,
            Func<int, Exception?> onAttempt,
            out int attempts, out int deadTrips, out int transientFails, out int clears, out int resetCalls,
            out Exception? thrown, Func<int, Exception?>? onReset = null, Func<bool>? isDead = null)
        {
            int dead = 0, trans = 0, clr = 0, resets = 0;
            thrown = null;
            var gridCallbackType = typeof(Action<>).MakeGenericType(gridType);
            var logCallbackType = typeof(Action<,,>).MakeGenericType(gridType, gridType, typeof(Exception));
            var box = new RetryBox(onAttempt);
            var runner = Delegate.CreateDelegate(gridCallbackType, box,
                typeof(RetryBox).GetMethod(nameof(RetryBox.Run))!.MakeGenericMethod(gridType));
            var noopLog = Delegate.CreateDelegate(logCallbackType, box,
                typeof(RetryBox).GetMethod(nameof(RetryBox.Log))!.MakeGenericMethod(gridType));
            Action resetAction = () =>
            {
                resets++;
                var ex = onReset?.Invoke(resets);
                if (ex != null) throw ex;
            };
            try
            {
                int settled = (int)runRetry.Invoke(null, [
                    initialTile, w, h, 16, ct,
                    new Action(() => { }),
                    new Action<Exception>(_ => dead++),
                    new Action(() => trans++),
                    new Action(() => clr++),
                    new Func<Exception, bool>(e => e is InvalidDataException),
                    noopLog,
                    runner,
                    resetAction,
                    false,
                    isDead ?? new Func<bool>(() => false)
                ])!;
                attempts = box.Attempts;
                deadTrips = dead;
                transientFails = trans;
                clears = clr;
                resetCalls = resets;
                return settled;
            }
            catch (TargetInvocationException tie)
            {
                thrown = tie.InnerException;
                attempts = box.Attempts;
                deadTrips = dead;
                transientFails = trans;
                clears = clr;
                resetCalls = resets;
                return -1;
            }
        }

        // 1) Recoverable E_OUTOFMEMORY shrinks tile, rebuilds clean session, and succeeds cleanly.
        int settled1 = InvokeRetry(0, 1920, 1080, CancellationToken.None,
            n => n == 1 ? new Exception("E_OUTOFMEMORY") { HResult = unchecked((int)0x8007000E) } : null,
            out int att1, out int dead1, out int trans1, out int clr1, out int reset1, out var ex1);
        Assert.Null(ex1);
        Assert.Equal(2, att1);
        Assert.Equal(1, reset1);
        Assert.Equal(1024, settled1);
        Assert.Equal(0, dead1);
        Assert.Equal(0, trans1);
        Assert.Equal(1, clr1);

        // 2) Persistent E_OUTOFMEMORY stops after finite retries and records one transient failure.
        InvokeRetry(1024, 3840, 2160, CancellationToken.None,
            _ => new Exception("failed to allocate") { HResult = unchecked((int)0x8007000E) },
            out int att2, out int dead2, out int trans2, out int clr2, out int reset2, out var ex2);
        Assert.NotNull(ex2);
        Assert.Equal(4, att2); // 1024 -> 512 -> 256 -> 128
        Assert.Equal(3, reset2);
        Assert.Equal(0, dead2);
        Assert.Equal(1, trans2);
        Assert.Equal(0, clr2);

        // 3) Device removed never retries and trips device-dead immediately.
        InvokeRetry(0, 1920, 1080, CancellationToken.None,
            _ => new Exception("DXGI_ERROR_DEVICE_REMOVED") { HResult = unchecked((int)0x887A0005) },
            out int att3, out int dead3, out int trans3, out int clr3, out int reset3, out var ex3);
        Assert.NotNull(ex3);
        Assert.Equal(1, att3);
        Assert.Equal(0, reset3);
        Assert.Equal(1, dead3);
        Assert.Equal(0, trans3);
        Assert.Equal(0, clr3);

        // 4) Device removed while canceled still trips device-dead and is not swallowed as cancellation.
        using (var cts = new CancellationTokenSource())
        {
            InvokeRetry(0, 1920, 1080, cts.Token, _ =>
            {
                cts.Cancel();
                return new Exception("The GPU device instance has been suspended.") { HResult = unchecked((int)0x887A0006) };
            }, out int att4, out int dead4, out int trans4, out _, out int reset4, out var ex4);
            Assert.IsNotType<OperationCanceledException>(ex4);
            Assert.Equal(1, att4);
            Assert.Equal(0, reset4);
            Assert.Equal(1, dead4);
            Assert.Equal(0, trans4);
        }

        // 5) Wrapped termination during cancel (even with OOM text) converts to OperationCanceledException with 0 retries.
        using (var cts = new CancellationTokenSource())
        {
            InvokeRetry(0, 1920, 1080, cts.Token, _ =>
            {
                cts.Cancel();
                return new InvalidDataException("out of memory while terminating");
            }, out int att5, out int dead5, out int trans5, out _, out int reset5, out var ex5);
            Assert.IsType<OperationCanceledException>(ex5);
            Assert.Equal(1, att5);
            Assert.Equal(0, reset5);
            Assert.Equal(0, dead5);
            Assert.Equal(0, trans5);
        }

        // 6) Managed OutOfMemoryException is not retried or counted as transient DML failure.
        InvokeRetry(0, 1920, 1080, CancellationToken.None,
            _ => new OutOfMemoryException(),
            out int att6, out int dead6, out int trans6, out _, out int reset6, out var ex6);
        Assert.IsType<OutOfMemoryException>(ex6);
        Assert.Equal(1, att6);
        Assert.Equal(0, reset6);
        Assert.Equal(0, dead6);
        Assert.Equal(0, trans6);

        // 7) Persistent device loss during session rebuild stops retrying immediately and trips device-dead.
        InvokeRetry(0, 1920, 1080, CancellationToken.None,
            _ => new Exception("E_OUTOFMEMORY") { HResult = unchecked((int)0x8007000E) },
            out int att7, out int dead7, out int trans7, out int clr7, out int reset7, out var ex7,
            onReset: _ => new Exception("DXGI_ERROR_DEVICE_REMOVED") { HResult = unchecked((int)0x887A0005) });
        Assert.NotNull(ex7);
        Assert.Equal(1, att7);
        Assert.Equal(1, reset7);
        Assert.Equal(1, dead7);
        Assert.Equal(0, trans7);
        Assert.Equal(0, clr7);

        // 8) Cancellation during session rebuild stops retrying immediately without tripping faults.
        InvokeRetry(0, 1920, 1080, CancellationToken.None,
            _ => new Exception("E_OUTOFMEMORY") { HResult = unchecked((int)0x8007000E) },
            out int att8, out int dead8, out int trans8, out _, out int reset8, out var ex8,
            onReset: _ => new OperationCanceledException("canceled while rebuilding"));
        Assert.IsType<OperationCanceledException>(ex8);
        Assert.Equal(1, att8);
        Assert.Equal(1, reset8);
        Assert.Equal(0, dead8);
        Assert.Equal(0, trans8);

        // 9) Non-persistent failure during session rebuild stops retrying and records one transient failure.
        InvokeRetry(0, 1920, 1080, CancellationToken.None,
            _ => new Exception("E_OUTOFMEMORY") { HResult = unchecked((int)0x8007000E) },
            out int att9, out int dead9, out int trans9, out _, out int reset9, out var ex9,
            onReset: _ => new InvalidOperationException("备用补帧会话未使用所选 DirectML 设备"));
        Assert.IsType<InvalidOperationException>(ex9);
        Assert.Equal(1, att9);
        Assert.Equal(1, reset9);
        Assert.Equal(0, dead9);
        Assert.Equal(1, trans9);

        // Rebuilding after a failed dispatch may itself run out of VRAM, or observe another thread's dead flag.
        var rebuildOom = new InvalidOperationException("provider registration",
            new Exception("") { HResult = unchecked((int)0x8007000E) });
        var alreadyDead = new InvalidOperationException("当前 DirectML 设备已熔断");
        foreach (var fault in new Exception[] { rebuildOom, alreadyDead, new OutOfMemoryException() })
        {
            bool dead = false;
            InvokeRetry(512, 1920, 1080, CancellationToken.None, _ => new Exception("E_OUTOFMEMORY"),
                out int attempts, out int trips, out int strikes, out int clears, out int resets, out var error,
                onReset: _ =>
                {
                    dead = ReferenceEquals(fault, alreadyDead);
                    return fault;
                }, isDead: () => dead);
            Assert.Same(fault, error);
            Assert.Equal((1, 1, 0, 0, 0), (attempts, resets, trips, strikes, clears));
        }

        using (var cts = new CancellationTokenSource())
        {
            var hung = new InvalidDataException("provider registration",
                new Exception("") { HResult = unchecked((int)0x887A0006) });
            InvokeRetry(512, 1920, 1080, cts.Token, _ => new Exception("E_OUTOFMEMORY"),
                out _, out int trips, out int strikes, out _, out _, out var error,
                onReset: _ => { cts.Cancel(); return hung; });
            Assert.Same(hung, error);
            Assert.Equal((1, 0), (trips, strikes));
        }
    }

    private sealed class RetryBox(Func<int, Exception?> onAttempt)
    {
        public int Attempts;
        public void Run<T>(T _)
        {
            Attempts++;
            var ex = onAttempt(Attempts);
            if (ex != null) throw ex;
        }
        public void Log<T>(T _, T __, Exception ___) { }
    }

    [AppAssemblyFact]
    public void I420WriterRejectsOverflowingDimensionsAndCoordinatesBeforeAccessingPixels()
    {
        var writer = LoadRifeType().GetMethod("WriteI420FromTensor", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Action<float[], int, int, int, int, int, int, byte[], int, int, int, int, int, CancellationToken>>();
        float[] src = new float[12];
        byte[] dst = new byte[6];
        Array.Fill(dst, (byte)91);
        const int big = int.MaxValue - 1;
        // Validation must precede row processing. Even if the checks regress, cancel before any row dereferences a pointer.
        void Reject(int sw = 2, int sh = 2, int sx = 0, int sy = 0, int cw = 2, int ch = 2,
            int offset = 0, int w = 2, int h = 2, int x = 0, int y = 0)
        {
            Assert.ThrowsAny<ArgumentException>(() =>
                writer(src, sw, sh, sx, sy, cw, ch, dst, offset, w, h, x, y, new CancellationToken(true)));
        }
        Reject(sw: int.MaxValue, sh: int.MaxValue);
        Reject(sw: 0);
        Reject(sh: int.MinValue);
        Reject(w: 0);
        Reject(h: int.MinValue);
        Reject(w: big, h: big);
        Reject(sx: big);
        Reject(sy: big);
        Reject(x: big);
        Reject(y: big);
        Reject(cw: big, sx: 2, x: 2);
        Reject(ch: big, sy: 2, y: 2);
        Reject(offset: int.MaxValue);
        Reject(offset: int.MinValue);
        Assert.All(dst, value => Assert.Equal((byte)91, value));
    }

    [AppAssemblyFact]
    public void FusedI420WriterMatchesCropAndConvertBitExactly()
    {
        var type = LoadRifeType();
        var writer = type.GetMethod("WriteI420FromTensor", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Action<float[], int, int, int, int, int, int, byte[], int, int, int, int, int, CancellationToken>>();
        const int fullW = 320, fullH = 200, size = fullW * fullH * 3 / 2;
        const int srcW = 180, srcH = 152, copyW = 144, copyH = 132, srcX = 16, srcY = 12, dstX = 100, dstY = 40;
        var rnd = new Random(77);
        var tensor = new float[srcW * srcH * 3];
        for (int i = 0; i < tensor.Length; i++)
            tensor[i] = (float)(rnd.NextDouble() * 1.4 - 0.2); // include <0 and >1 clamping

        byte[] rgb = new byte[copyW * copyH * 3];
        byte[] expected = new byte[size], actual = new byte[size];
        Array.Fill(expected, (byte)173);
        Array.Fill(actual, (byte)173);

        int plane = srcW * srcH;
        for (int y = 0; y < copyH; y++)
        for (int x = 0; x < copyW; x++)
        {
            int si = (srcY + y) * srcW + srcX + x, di = (y * copyW + x) * 3;
            rgb[di] = ToByteRef(tensor[si]);
            rgb[di + 1] = ToByteRef(tensor[plane + si]);
            rgb[di + 2] = ToByteRef(tensor[plane * 2 + si]);
        }
        byte[] tileI420 = new byte[copyW * copyH * 3 / 2];
        MotionBlurProcessor.ConvertToI420(rgb, tileI420, copyW, copyH, 0, CancellationToken.None);
        int area = fullW * fullH, tArea = copyW * copyH;
        for (int y = 0; y < copyH; y++)
            Buffer.BlockCopy(tileI420, y * copyW, expected, (dstY + y) * fullW + dstX, copyW);
        for (int y = 0; y < copyH / 2; y++)
        {
            Buffer.BlockCopy(tileI420, tArea + y * (copyW / 2), expected, area + (dstY / 2 + y) * (fullW / 2) + dstX / 2, copyW / 2);
            Buffer.BlockCopy(tileI420, tArea + tArea / 4 + y * (copyW / 2), expected, area + area / 4 + (dstY / 2 + y) * (fullW / 2) + dstX / 2, copyW / 2);
        }

        writer(tensor, srcW, srcH, srcX, srcY, copyW, copyH, actual, 0, fullW, fullH, dstX, dstY, CancellationToken.None);
        Assert.True(expected.AsSpan().SequenceEqual(actual));

        tensor[(srcY + 10) * srcW + srcX + 10] = float.NaN;
        Assert.Throws<InvalidOperationException>(() =>
            writer(tensor, srcW, srcH, srcX, srcY, copyW, copyH, actual, 0, fullW, fullH, dstX, dstY, CancellationToken.None));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            writer(tensor, srcW, srcH, srcX, srcY, copyW, copyH, actual, 0, fullW, fullH, dstX, dstY, cts.Token));

        static byte ToByteRef(float v) => v <= 0f ? (byte)0 : v >= 1f ? (byte)255 : (byte)(v * 255f + 0.5f);
    }

    [DirectMlFact]
    public void NativePairMatchesScalarWithPaddedTilesAndRecycledInputs()
    {
        const int w = 418, h = 322, size = w * h * 3 / 2;
        var type = LoadRifeType();
        using var cts = new CancellationTokenSource();
        object?[] why = [null];
        int device = (int)type.Assembly.GetType("ALHPro.EngineService")!
            .GetMethod("PickFallbackDmlDevice")!.Invoke(null, why)!;
        Assert.True(device >= 0, why[0]?.ToString());
        using var rife = (IDisposable)type.GetMethod("FromDmlDevice", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [device, w, h, cts.Token])!;
        Assert.Equal($"DirectML GPU #{device}", type.GetProperty("BackendName")!.GetValue(rife));
        var scalar = type.GetMethod("Interpolate")!
            .CreateDelegate<Action<byte[], byte[], int, int, float, byte[]>>(rife);
        var pair = type.GetMethod("InterpolatePair")!
            .CreateDelegate<Action<byte[], byte[], int, int, float[], byte[]>>(rife);
        float[] times = [.79f, .15f, .42f, .79f];
        byte[] left = new byte[size * 2 + 13], right = new byte[left.Length], rgb = new byte[size * 2];
        byte[] expected = new byte[size * times.Length + 7], actual = new byte[expected.Length];
        var random = new Random(153);
        var timer = new Stopwatch();
        foreach (int tile in new[] { 0, 256, 128 })
        {
            // Exercise balanced single-row, multi-column and multi-row tiling even on large-VRAM GPUs.
            type.GetField("_tile", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(rife, tile);
            byte[]? firstPass = null;
            for (int repeat = 0; repeat < 2; repeat++)
            {
                random.NextBytes(left);
                random.NextBytes(right);
                Array.Reverse(times);
                Array.Fill(expected, (byte)219);
                Array.Fill(actual, (byte)219);
                timer.Restart();
                for (int i = 0; i < times.Length; i++)
                {
                    scalar(left, right, w, h, times[i], rgb);
                    MotionBlurProcessor.ConvertToI420(rgb, expected, w, h, i * size, cts.Token);
                }
                double scalarMs = timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                long start = GC.GetAllocatedBytesForCurrentThread();
                pair(left, right, w, h, times, actual);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                log.WriteLine($"Tile {tile}, pass {repeat}, scalar {scalarMs:F1} ms, pair {timer.Elapsed.TotalMilliseconds:F1} ms, {allocated} managed bytes");
                Assert.True(expected.AsSpan().SequenceEqual(actual));
                Assert.False(actual.AsSpan(0, size).SequenceEqual(actual.AsSpan(size, size)));
                // Both orders begin and end at .79. The same phase must be identical
                // within this pair and change after overwriting the source arrays.
                Assert.True(actual.AsSpan(0, size).SequenceEqual(actual.AsSpan(size * (times.Length - 1), size)));
                if (firstPass == null) firstPass = actual.AsSpan(0, size).ToArray();
                else
                {
                    Assert.False(actual.AsSpan(0, size).SequenceEqual(firstPass));
                    Assert.True(allocated < size, "Allocated at least one I420 frame after warm-up.");
                }
            }
        }

        // Exercise the integrated policy on a real DML session, including on discrete-only test hosts.
        // 514x512 must be split into 256+258 valid columns; overlap and alignment yield 272 and 276.
        const int edgeW = 514, edgeH = 512;
        byte[] edgeLeft = new byte[edgeW * edgeH * 3], edgeRight = new byte[edgeLeft.Length];
        MemoryRifeProbe.Paint(edgeLeft, edgeW, edgeH, 0);
        MemoryRifeProbe.Paint(edgeRight, edgeW, edgeH, 2);
        type.GetField("_integrated", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(rife, true);
        type.GetField("_tile", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(rife, 512);
        byte[] edgeRgb = new byte[edgeLeft.Length];
        scalar(edgeLeft, edgeRight, edgeW, edgeH, .5f, edgeRgb);
        Assert.True(MemoryRifeProbe.IsSane(edgeRgb, edgeW, edgeH));
        var resultBuffer = (float[])type.GetField("_result", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rife)!;
        Assert.Equal(276 * 512 * 3, resultBuffer.Length);

        Assert.Throws<ArgumentException>(() => pair(left, right, w - 1, h, times, actual));
        Assert.Throws<ArgumentException>(() => pair(left, right, w, h, times, new byte[size * times.Length - 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => pair(left, right, w, h, [float.NaN], actual));
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => pair(left, right, w, h, times, actual));
    }
}
