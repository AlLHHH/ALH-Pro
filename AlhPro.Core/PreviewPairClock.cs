namespace AlhPro.Core;

/// <summary>原片和效果片的播放时钟。输入为效果片相对原片的偏差，正值表示效果片领先。</summary>
public sealed class PreviewPairClock
{
    private long _lastSample = -1;
    private long _largeSince = -1;
    private long _lastAlign = -1500;
    private double _previous;
    private bool _offsetCorrected;
    public bool NeedsRealignment { get; private set; }

    public void Reset()
    {
        _offsetCorrected = false;
        ClearSamples();
    }

    private void ClearSamples()
    {
        _lastSample = _largeSince = -1;
        _previous = 0;
        NeedsRealignment = false;
    }

    // WinRT MediaPlayer 改速时会短暂停住解码时钟。两路始终同速，每轮只允许一次普通偏差
    // 校正。若之后出现解码停顿引起的大偏差，同向持续 100ms 才恢复，并保留 1.5s 冷却。
    public void Observe(double error, long nowMs)
    {
        if (!double.IsFinite(error))
        {
            ClearSamples();
            return;
        }

        if (_lastSample < 0 || nowMs - _lastSample > 200 || nowMs < _lastSample)
            ClearSamples();
        NeedsRealignment = false;
        bool sameSide = error * _previous > 0;
        double threshold = _offsetCorrected ? 0.35 : 0.075;
        if (Math.Abs(error) <= threshold)
            _largeSince = -1;
        else if (!sameSide || _largeSince < 0)
            _largeSince = nowMs;
        else if (nowMs - _largeSince >= 100 && nowMs - _lastAlign >= 1500)
        {
            ClearSamples();
            _offsetCorrected = true;
            _lastAlign = nowMs;
            NeedsRealignment = true;
            return;
        }
        _lastSample = nowMs;
        _previous = error;
    }

    // 刚发出回绕请求时，播放器可能仍报告上一轮末帧，不能据此提前启动另一路。
    public static bool CanResumeOriginal(double resultPosition, double duration, long elapsedMs)
        => (resultPosition >= 0.02 && resultPosition < duration / 2) || elapsedMs >= 350;
}
