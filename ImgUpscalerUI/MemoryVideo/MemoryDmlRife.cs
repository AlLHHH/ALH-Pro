using System;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ALHPro;

/// <summary>用户已同意备用引擎时，使用随包的 rife49.onnx。复用 DirectML 设备映射和分块预算。</summary>
internal sealed class MemoryDmlRife : IMemoryFrameInterpolator
{
    private readonly InferenceSession _session;
    private readonly CancellationToken _ct;
    private readonly int _device;
    private readonly int _tile;
    private float[] _left = Array.Empty<float>(), _right = Array.Empty<float>(), _result = Array.Empty<float>();

    public MemoryDmlRife(int engineGpu, int width, int height, CancellationToken ct)
    {
        _ct = ct;
        ct.ThrowIfCancellationRequested();
        _device = EngineService.ResolveDmlDevice(engineGpu);
        if (_device < 0) throw new InvalidOperationException("补帧没有可用的 DirectML 设备");
        RifeOnnxService.EnsureDeviceUsable(_device);
        _tile = RifeOnnxService.ResolveInterpTile(width, height, 1);
        _session = RifeOnnxService.CreateSessions(1, _device)[0];
        if (RifeOnnxService.ActualDmlDeviceOfSession(_session) != _device)
        {
            _session.Dispose();
            throw new InvalidOperationException("备用补帧会话未使用所选 DirectML 设备");
        }
    }

    public string Engine => "ONNX";
    public string Model => "rife49.onnx";
    public bool UsesVulkan => false;
    public int VulkanDeviceIndex => -1;
    public MemoryTimestepMode TimestepMode => MemoryTimestepMode.Scalar;
    public string BackendName => $"DirectML GPU #{_device}";
    public void Dispose() => _session.Dispose();

    public void Interpolate(byte[] rgb0, byte[] rgb1, int width, int height, float time, byte[] rgbOut)
    {
        RifeOnnxService.EnsureDeviceUsable(_device);
        int tile = _tile > 0 ? _tile : Math.Max(width, height);
        int margin = RifeOnnxService.TileMargin;
        var ts = new DenseTensor<float>(new[] { time }, new[] { 1 });
        try
        {
            for (int y = 0; y < height; y += tile)
            for (int x = 0; x < width; x += tile)
            {
                _ct.ThrowIfCancellationRequested();
                int tw = Math.Min(tile, width - x), th = Math.Min(tile, height - y);
                int ox = Math.Max(0, x - margin), oy = Math.Max(0, y - margin);
                int bw = Math.Min(width, x + tw + margin) - ox, bh = Math.Min(height, y + th + margin) - oy;
                int pw = (bw + 3) & ~3, ph = (bh + 3) & ~3;
                int length = checked(pw * ph * 3);
                int[] shape = { 1, 3, ph, pw };
                MemoryModelMath.BuildImageTensor(ref _left, rgb0, width, height, ox, oy, bw, bh, 0, 0, pw, ph);
                MemoryModelMath.BuildImageTensor(ref _right, rgb1, width, height, ox, oy, bw, bh, 0, 0, pw, ph);
                using var results = _session.Run(new[]
                {
                    NamedOnnxValue.CreateFromTensor("img0", new DenseTensor<float>(_left.AsMemory(0, length), shape)),
                    NamedOnnxValue.CreateFromTensor("img1", new DenseTensor<float>(_right.AsMemory(0, length), shape)),
                    NamedOnnxValue.CreateFromTensor("timestep", ts)
                });
                var output = results.First().AsTensor<float>();
                if (!output.Dimensions.SequenceEqual(shape)) throw new InvalidDataException("DirectML 补帧输出尺寸异常");
                if (_result.Length < length) _result = new float[length];
                if (output is DenseTensor<float> dense) dense.Buffer.Span.CopyTo(_result);
                else for (int i = 0; i < length; ++i) _result[i] = output.GetValue(i);
                MemoryModelMath.CropToRgb(_result, pw, ph, x - ox, y - oy, tw, th, rgbOut, width, x, y);
            }
            EsrganOnnxService.ClearDmlStrikes(_device);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (AlhPro.Core.GpuFault.IsPersistentDeviceError(ex)) EsrganOnnxService.TripDmlDead(_device, ex);
            else EsrganOnnxService.NoteDmlTransientFailure(_device);
            throw;
        }
    }
}
