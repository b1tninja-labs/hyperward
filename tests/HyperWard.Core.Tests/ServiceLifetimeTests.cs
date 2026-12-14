using HyperWard.Broker;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The start/stop logic of the Windows service host, driven without the Service Control Manager.</summary>
public sealed class ServiceLifetimeTests
{
    [Fact]
    public void StopCancelsTheRunAndWaitsForIt()
    {
        var started = new ManualResetEventSlim();
        var finished = false;
        var ended = new List<Exception?>();
        var lifetime = new ServiceLifetime(
            async token =>
            {
                started.Set();
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            },
            ended.Add,
            TimeSpan.FromSeconds(10));
        lifetime.Start();
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        finished = lifetime.Stop();

        Assert.True(finished);
        Assert.Empty(ended);
    }

    [Fact]
    public void ARunThatReturnsAfterCancellationIsAQuietStop()
    {
        var started = new ManualResetEventSlim();
        var ended = new List<Exception?>();
        var lifetime = new ServiceLifetime(
            async token =>
            {
                started.Set();
                // RunAsync returns, rather than throws, when cancelled.
                try
                {
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            ended.Add,
            TimeSpan.FromSeconds(10));
        lifetime.Start();
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(lifetime.Stop());
        Assert.Empty(ended);
    }

    [Fact]
    public async Task AFailedRunIsReportedSoTheServiceCanStopItself()
    {
        var reported = new TaskCompletionSource<Exception?>();
        var lifetime = new ServiceLifetime(
            _ => throw new IOException("pipe name is taken"),
            reported.SetResult,
            TimeSpan.FromSeconds(10));

        lifetime.Start();

        var failure = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsType<IOException>(failure);
    }

    [Fact]
    public async Task ARunThatEndsByItselfIsReportedWithoutAFailure()
    {
        var reported = new TaskCompletionSource<Exception?>();
        var lifetime = new ServiceLifetime(_ => Task.CompletedTask, reported.SetResult, TimeSpan.FromSeconds(10));

        lifetime.Start();

        Assert.Null(await reported.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task StopCalledFromTheEndedCallbackDoesNotWaitForItsOwnTask()
    {
        ServiceLifetime? lifetime = null;
        var returned = new TaskCompletionSource<bool>();
        lifetime = new ServiceLifetime(
            _ => Task.CompletedTask,
            _ => returned.SetResult(lifetime!.Stop()),
            TimeSpan.FromSeconds(30));

        lifetime.Start();

        // Without the guard this waits the full 30 seconds on the task that is calling Stop.
        Assert.True(await returned.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void StopGivesUpAfterTheWaitWhenTheRunIgnoresCancellation()
    {
        var release = new ManualResetEventSlim();
        var lifetime = new ServiceLifetime(_ => Task.Run(() => release.Wait()), _ => { }, TimeSpan.FromMilliseconds(200));
        lifetime.Start();

        Assert.False(lifetime.Stop());
        release.Set();
    }
}
