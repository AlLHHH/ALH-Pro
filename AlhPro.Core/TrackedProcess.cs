using System.Diagnostics;

namespace AlhPro.Core;

// Process.Dispose on Windows can close the handle without raising Component.Disposed.
// Remove the exact instance before the handle and ID become inaccessible.
public sealed class TrackedProcess : Process
{
    private Action<int, Process>? _release;
    private int _pid;

    private TrackedProcess() { }

    public static Process? Launch(ProcessStartInfo info, Action<Process> register, Action<int, Process> release)
    {
        var child = new TrackedProcess { StartInfo = info };
        try
        {
            if (!child.Start()) { child.Dispose(); return null; }
            child._pid = child.Id;
            child._release = release;
            register(child);
            return child;
        }
        catch
        {
            try { if (!child.HasExited) child.Kill(true); } catch { }
            child.Dispose();
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing) Interlocked.Exchange(ref _release, null)?.Invoke(_pid, this);
        }
        finally { base.Dispose(disposing); }
    }
}
