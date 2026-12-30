using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace AlhPro.Core;

/// <summary>并发批次按实测帧数累加。推理、缩回分别计数，批次起始帧号不能用于推测进度。</summary>
public sealed class ParallelUpscaleProgress
{
    private static readonly Regex Frame = new(@"^(.+?) 第 (\d+) 帧 / 共 (\d+) 帧", RegexOptions.CultureInvariant);
    private readonly object _gate = new();
    private readonly int[] _sizes, _inferred, _resized;
    private readonly int _lo, _hi, _total;
    private readonly Func<int, int, string> _eta;
    private readonly IProgress<(int pct, string msg)> _sink;
    private int _done, _scaled;

    public ParallelUpscaleProgress(int[] sizes, int lo, int hi, Func<int, int, string> eta,
        IProgress<(int pct, string msg)> sink)
    {
        if (sizes.Length == 0 || sizes.Any(n => n <= 0)) throw new ArgumentOutOfRangeException(nameof(sizes));
        _sizes = sizes.ToArray();
        _total = sizes.Sum();
        _inferred = new int[sizes.Length];
        _resized = new int[sizes.Length];
        _lo = lo;
        _hi = hi;
        _sink = sink;
        _eta = eta;
    }

    public int Percent { get { lock (_gate) return _lo + (int)((long)(_hi - _lo) * _done / _total); } }

    public IProgress<(int pct, string msg)> ForBatch(int index) => new Batch(this, index);

    public void Finish(int index)
    {
        lock (_gate)
        {
            _done += _sizes[index] - _inferred[index];
            _inferred[index] = _sizes[index];
            _sink.Report((Percent, $"超分 已处理 {_done} 帧 / 共 {_total} 帧"));
        }
    }

    private sealed class Batch(ParallelUpscaleProgress owner, int index) : IProgress<(int pct, string msg)>
    {
        public void Report((int pct, string msg) value) => owner.Update(index, value.msg);
    }

    private void Update(int index, string message)
    {
        lock (_gate)
        {
            var match = Frame.Match(message);
            if (!match.Success || !int.TryParse(match.Groups[2].Value, out int current))
            {
                _sink.Report((Percent, message));
                return;
            }
            string stage = match.Groups[1].Value;
            bool resize = stage.StartsWith("超分 缩放回", StringComparison.Ordinal);
            var counts = resize ? _resized : _inferred;
            current = Math.Clamp(current, counts[index], _sizes[index]);
            int delta = current - counts[index];
            counts[index] = current;
            if (resize)
            {
                _scaled += delta;
                // 引擎很快时，最后一次目录轮询可能发生在写完末帧之前。
                _done += _sizes[index] - _inferred[index];
                _inferred[index] = _sizes[index];
            }
            else _done += delta;
            int completed = resize ? _scaled : _done;
            string eta = resize ? "" : _eta(completed, _total).TrimStart(' ', '·');
            _sink.Report((Percent, $"{stage} 第 {completed} 帧 / 共 {_total} 帧" + (eta.Length == 0 ? "" : "，" + eta)));
        }
    }
}
