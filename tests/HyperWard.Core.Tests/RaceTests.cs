using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The finish of a guest channel against a read that times out at the same instant (docs/mutation-sweep.md, fifth sweep).</summary>
public sealed class RaceTests
{
    private static readonly Guid Vm = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Policy GuestExec = Policy.Parse("read,guest-exec", null);
    private const string Alice = "S-1-5-21-1-2-3-1001";

    [Fact]
    public void AReadThatTimesOutWhileTheExitIsBeingQueuedDoesNotLoseTheExit()
    {
        FakeAgentStream? stream = null;
        GuestClient? client = null;
        using var table = new GuestSessionTable((_, _) =>
        {
            stream = new FakeAgentStream();
            client = GuestClient.FromStream(stream, TimeSpan.FromSeconds(30));
            return client;
        });
        var session = table.Open(Alice, GuestExec, Vm, TimeSpan.FromSeconds(10));
        var channel = table.Start(Alice, GuestExec, session, ["prog"], null, null);

        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        client!.FinishHook = () =>
        {
            reached.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        stream!.Inject(Frame.EncodeJson(FrameType.Exit, channel, new ExitMessage(7), AgentJson.Default.ExitMessage));
        Assert.True(reached.Wait(TimeSpan.FromSeconds(30)));

        // The exit is half-way through being queued. A reader that gives up now must be told to try again, not that the channel is gone.
        var ex = Assert.Throws<HyperWardException>(() => table.Read(Alice, session, channel, TimeSpan.FromMilliseconds(50)));
        Assert.Equal(ErrorCode.Timeout, ex.Code);

        release.Set();
        var exit = table.Read(Alice, session, channel, TimeSpan.FromSeconds(10));
        Assert.Equal(GuestEventKind.Exit, exit.Kind);
        Assert.Equal(7, exit.ExitCode);

        // Once the exit has been delivered the channel is gone.
        var after = Assert.Throws<HyperWardException>(() => table.Read(Alice, session, channel, TimeSpan.FromMilliseconds(50)));
        Assert.Equal(ErrorCode.NotFound, after.Code);
    }

    [Fact]
    public void AChannelWhoseExitHasBeenReadIsFinishedEvenIfTheReaderOvertookTheFinish()
    {
        var stream = new FakeAgentStream();
        using var client = GuestClient.FromStream(stream, TimeSpan.FromSeconds(30));
        var channel = client.Start(["prog"]);

        // The receiving thread is held right after it queued the exit, which is what it looks like to a reader that runs first.
        using var release = new ManualResetEventSlim();
        client.FinalQueuedHook = () => release.Wait(TimeSpan.FromSeconds(60));
        stream.Inject(Frame.EncodeJson(FrameType.Exit, channel.Id, new ExitMessage(3), AgentJson.Default.ExitMessage));
        try
        {
            Assert.Equal(3, channel.Read(TimeSpan.FromSeconds(30))!.ExitCode);
            Assert.True(channel.IsFinished, "the exit was delivered, so the channel is finished");
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void AFinishBetweenTheEmptyReadAndTheFinishedCheckDoesNotLoseTheExit()
    {
        FakeAgentStream? stream = null;
        using var table = new GuestSessionTable((_, _) =>
        {
            stream = new FakeAgentStream();
            return GuestClient.FromStream(stream, TimeSpan.FromSeconds(30));
        });
        var session = table.Open(Alice, GuestExec, Vm, TimeSpan.FromSeconds(10));
        var channel = table.Start(Alice, GuestExec, session, ["prog"], null, null);

        // The channel read has returned nothing; before the table checks IsFinished, the whole finish completes.
        table.ReadGapHook = () =>
        {
            table.ReadGapHook = null;
            stream!.Inject(Frame.EncodeJson(FrameType.Exit, channel, new ExitMessage(9), AgentJson.Default.ExitMessage));
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTime.UtcNow < deadline && !FinishedFlag(table, session, channel))
            {
                Thread.Sleep(1);
            }
        };

        var exit = table.Read(Alice, session, channel, TimeSpan.FromMilliseconds(50));
        Assert.Equal(GuestEventKind.Exit, exit.Kind);
        Assert.Equal(9, exit.ExitCode);

        var after = Assert.Throws<HyperWardException>(() => table.Read(Alice, session, channel, TimeSpan.FromMilliseconds(50)));
        Assert.Equal(ErrorCode.NotFound, after.Code);
    }

    private static bool FinishedFlag(GuestSessionTable table, long session, uint channel) =>
        table.IsChannelFinished(Alice, session, channel);

    [Fact]
    public void ADrainedFinishedChannelAnswersNullAndIsFinished()
    {
        var stream = new FakeAgentStream();
        using var client = GuestClient.FromStream(stream, TimeSpan.FromSeconds(30));
        var channel = client.Start(["prog"]);
        stream.Inject(Frame.EncodeJson(FrameType.Exit, channel.Id, new ExitMessage(3), AgentJson.Default.ExitMessage));
        var exit = channel.Read(TimeSpan.FromSeconds(10));
        Assert.Equal(GuestEventKind.Exit, exit!.Kind);
        Assert.True(channel.IsFinished);
        Assert.Null(channel.Read(TimeSpan.FromMilliseconds(20)));
    }
}
