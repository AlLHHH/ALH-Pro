using AlhPro.Core;

namespace ALHPro;

/// <summary>抠图和选区放大先写同目录的独立 PNG。放弃任务只清理临时文件。</summary>
internal sealed class PendingImageOutput : IDisposable
{
    public string TempPath { get; }
    private bool _published;

    public PendingImageOutput(string directory)
    {
        TempPath = Path.Combine(directory, $".alh-{Guid.NewGuid():N}.tmp.png");
        App.ActiveProcesses.TrackOutput(TempPath);
    }

    public Task<string> PublishAsync(string requestedPath, CancellationToken ct = default)
        => Task.Run(() =>
        {
            var actual = OutputCommitRules.PublishUnique(TempPath, requestedPath, ct, AppLogger.Info);
            _published = true;
            App.ActiveProcesses.ReleaseOutput(TempPath);
            return actual;
        });

    public void Dispose()
    {
        if (!_published) App.ActiveProcesses.DiscardOutput(TempPath);
    }
}
