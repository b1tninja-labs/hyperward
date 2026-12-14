using System.Runtime.CompilerServices;

namespace HyperWard.Core.Tests;

/// <summary>
/// Test classes run in parallel and many block pool threads (waits, sleeps, synchronous broker calls). The pool adds a thread about
/// every half second once past its minimum, so a few hundred blocked tests starve every timing-sensitive test for seconds. A high
/// minimum removes that ramp-up; threads are only created when there is queued work, so it costs nothing on a quiet machine.
/// </summary>
internal static class TestAssemblyInit
{
    [ModuleInitializer]
    internal static void RaisePoolMinimum()
    {
        ThreadPool.GetMinThreads(out var worker, out var io);
        ThreadPool.SetMinThreads(Math.Max(worker, 256), Math.Max(io, 256));
    }

    /// <summary>
    /// Gives this run a private temp root and arranges for it to be removed at exit; a root that cannot be removed fails the run
    /// (non-zero exit code and a list of what is left on stderr). See <see cref="TestTemp"/>.
    /// </summary>
    [ModuleInitializer]
    internal static void ClaimTempRoot() => TestTemp.Initialise();
}
