namespace HyperWard.Core;

/// <summary>
/// Progress and cancellation of the long Hyper-V jobs (export, import, disk creation, file copy) for whoever made the call.
/// The observer belongs to the calling thread, because the native ABI runs a call on the caller's own thread. It gets the
/// job's percentage and returns true to ask for cancellation. Clean-up jobs are never watched, so a cancel cannot stop one.
/// </summary>
public static class JobWatch
{
    [ThreadStatic] private static Func<int, bool>? s_observer;

    /// <summary>True when the calling thread has an observer.</summary>
    public static bool Active => s_observer is not null;

    /// <summary>Sets the calling thread's observer; null removes it.</summary>
    public static void Set(Func<int, bool>? observer) => s_observer = observer;

    /// <summary>Tells the observer how far the job is. True when it asks for the job to be cancelled.</summary>
    public static bool Report(int percent) => s_observer?.Invoke(Math.Clamp(percent, 0, 100)) ?? false;

    /// <summary>The exception of a job that stopped because the caller asked it to.</summary>
    public static HyperWardException Cancelled(string what) => new(
        ErrorCode.Cancelled,
        $"{what} was cancelled. Hyper-V may have left part of the work behind: look at the result before trying again.");
}
