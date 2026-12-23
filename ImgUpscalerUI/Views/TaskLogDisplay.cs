using Microsoft.UI.Dispatching;

namespace ALHPro.Views;

internal static class TaskLogDisplay
{
    public static void Append(ScrollViewer scroll, TextBlock text, string message)
    {
        if (VideoView.SuppressUiLogUpdates) return;
        try
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            string previous = text.Text;
            string next = string.IsNullOrEmpty(previous) || previous == "日志:等待任务..."
                ? line : previous + "\n" + line;
            var lines = next.Split('\n');
            // 每次只更新一次文本，避免追加后再裁剪导致反复测量。
            text.Text = lines.Length > 200 ? string.Join("\n", lines.TakeLast(120)) : next;
            scroll.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    if (scroll.IsLoaded && !VideoView.SuppressUiLogUpdates)
                        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
                }
                catch (Exception ex) { VideoView.NoteUiRefreshFailure("任务日志滚动", ex); }
            });
        }
        catch (Exception ex) { VideoView.NoteUiRefreshFailure("任务日志追加", ex); }
    }
}
