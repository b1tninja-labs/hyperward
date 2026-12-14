using System.Text.Json.Nodes;
using HyperWard.Broker.Client;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Adversarial review of the pinned subscription connection: what happens when dispose or a second subscribe races a read or a reply.</summary>
[Collection(Sweep3Serial.Name)]
public sealed class PinnedSubscriptionRaceTests
{
    private static readonly JsonObject Subscribe = new() { ["op"] = "subscribe" };

    private static async Task<bool> Eventually(Func<bool> condition, int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                return false;
            }

            await Task.Delay(10);
        }

        return true;
    }

    [Fact]
    public async Task ASubscribeReplyThatArrivesAfterDisposeDoesNotLeaveAPinnedConnectionOpen()
    {
        var gate = new TaskCompletionSource();
        await using var broker = new FakeBroker(async _ =>
        {
            await gate.Task;
            return FakeBroker.Ok();
        });
        var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        var call = transport.SendAsync(Subscribe, default);
        Assert.True(await Eventually(() => broker.Requests == 1));
        transport.Dispose();
        gate.SetResult();
        try
        {
            await call;
        }
        catch (ObjectDisposedException)
        {
        }

        Assert.True(await Eventually(() => broker.Closed == 1), "the connection pinned after dispose was never closed");
    }

    [Fact]
    public async Task ReadingEventsWhileTheTransportIsDisposedEndsTheStreamInsteadOfThrowingAnObjectDisposedException()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Ok()));
        var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        await transport.SendAsync(Subscribe, default);
        var read = transport.ReadEventAsync(default);
        await Task.Delay(200);
        transport.Dispose();
        Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ReadingEventsWhileASecondSubscribeReplacesTheConnectionEndsTheOldReadCleanly()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Ok()));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        await transport.SendAsync(Subscribe, default);
        var read = transport.ReadEventAsync(default);
        await Task.Delay(200);
        await transport.SendAsync(Subscribe, default);
        Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AWriteOnAPinnedConnectionAfterDisposeIsABrokerException()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Ok()));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        await transport.SendAsync(Subscribe, default);
        transport.Dispose();
        await Assert.ThrowsAsync<BrokerException>(() => transport.SendRawAsync("{}", default));
    }
}
