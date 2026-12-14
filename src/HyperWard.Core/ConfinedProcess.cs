using System.ComponentModel;
using System.Diagnostics;

namespace HyperWard.Core;

/// <summary>
/// Runs a parser of a hostile file as a confined child process, shared by <see cref="CliVhdInspector"/> and
/// <see cref="CliIsoInspector"/>: arguments passed one by one (never a command line string), an empty environment except
/// SystemRoot, no standard input, an empty scratch directory as its working directory, a cap on standard output, standard error
/// discarded, one total wall-clock deadline, and a job object that holds the child from its creation and ends the whole tree on
/// every exit path.
/// </summary>
internal static class ConfinedProcess
{
    /// <summary>What one run may use. <paramref name="Name"/> is how the child is called in refusals.</summary>
    public sealed record Limits(
        string Name, string ScratchPrefix, TimeSpan Timeout, int MaxOutputBytes, long MaxProcessMemoryBytes, int MaxActiveProcesses, TimeSpan DrainGrace, Action<int>? BeforeWait, Action<int>? AfterStart);

    /// <summary>A child that ended inside its limits.</summary>
    public sealed record Result(int ExitCode, byte[] Output);

    public static Result Run(string exe, IReadOnlyList<string> arguments, Limits limits)
    {
        var scratch = Path.Combine(Path.GetTempPath(), limits.ScratchPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var environment = new Dictionary<string, string>();
            var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
            if (!string.IsNullOrEmpty(systemRoot))
            {
                environment["SystemRoot"] = systemRoot;
            }

            using var job = JobObject.Create(limits.MaxProcessMemoryBytes, limits.MaxActiveProcesses);
            ConfinedChild child;
            try
            {
                // In the job from the start: a child that cannot be confined is never run.
                child = ConfinedChild.Start(exe, arguments, environment, scratch, job, limits.AfterStart);
            }
            catch (Exception ex) when (ex is Win32Exception or IOException)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, $"The {limits.Name} could not be started.");
            }

            using (child)
            {
                return Supervise(child, job, limits);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(scratch, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static Result Supervise(ConfinedChild child, JobObject job, Limits limits)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan Remaining() => limits.Timeout - clock.Elapsed is { } left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

        var exceeded = false;
        var stdout = new MemoryStream();
        Task outTask = Task.CompletedTask;
        try
        {
            // A dedicated thread, not the shared pool: the drain has a fixed grace, and a busy pool (a loaded host, a parallel test run)
            // must not turn a child that exited cleanly into a "kept its output open" refusal because the reader was never scheduled.
            outTask = Task.Factory.StartNew(() =>
            {
                var buffer = new byte[8192];
                int n;
                while ((n = child.Output.Read(buffer, 0, buffer.Length)) > 0)
                {
                    lock (stdout)
                    {
                        if (stdout.Length + n > limits.MaxOutputBytes)
                        {
                            Volatile.Write(ref exceeded, true);
                            job.Terminate();
                            return;
                        }

                        stdout.Write(buffer, 0, n);
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            limits.BeforeWait?.Invoke(child.Id);

            // One deadline for all of it: the child's exit and the drain of its output share the same budget.
            if (!child.WaitForExit(Remaining()) && !Volatile.Read(ref exceeded))
            {
                throw new HyperWardException(ErrorCode.BackendFailure, $"The {limits.Name} timed out and was stopped.");
            }

            var drain = Remaining() < limits.DrainGrace ? Remaining() : limits.DrainGrace;
            if (!outTask.Wait(drain) && !Volatile.Read(ref exceeded))
            {
                if (!child.HasExited)
                {
                    throw new HyperWardException(ErrorCode.BackendFailure, $"The {limits.Name} timed out and was stopped.");
                }

                // Every descendant is in the job. If it is empty, the pipe is held by something that is not of this run: another
                // process start in this program that happened to inherit the write end while it was inheritable. The child has
                // ended and what it wrote has been read, so that holder says nothing about the answer.
                if (job.ActiveProcesses != 0)
                {
                    throw new HyperWardException(ErrorCode.BackendFailure, $"The {limits.Name} exited but a process it started kept its output open, and was stopped.");
                }
            }

            if (Volatile.Read(ref exceeded))
            {
                throw new HyperWardException(ErrorCode.BackendFailure, $"The {limits.Name}'s output exceeded its limit and it was stopped.");
            }

            lock (stdout)
            {
                return new Result(child.ExitCode, stdout.ToArray());
            }
        }
        finally
        {
            // Every exit path, a thrown exception included, ends the whole tree.
            job.Terminate();
            try
            {
                child.WaitForExit(TimeSpan.FromSeconds(2));
                outTask.Wait(1000);
            }
            catch (AggregateException)
            {
            }
        }
    }
}
