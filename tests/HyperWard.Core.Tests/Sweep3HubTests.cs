using System.Reflection;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// The sweep tests that run timers, hold many connections or move 64 MiB run one at a time and after the rest, so that they do not
/// starve the thread pool the timing-sensitive tests of other classes depend on.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Sweep3Serial
{
    public const string Name = "Sweep3Serial";
}

/// <summary>A backend whose only working call is <c>ListVms</c>, answered by a delegate the test changes between polls.</summary>
public class ScriptedListBackend : DispatchProxy
{
    internal Func<IReadOnlyList<VmInfo>> List { get; set; } = () => [];

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod!.Name == nameof(IHyperVBackend.ListVms) ? List() : throw new NotSupportedException(targetMethod.Name);

    internal static IHyperVBackend Create(Func<IReadOnlyList<VmInfo>> list)
    {
        var backend = Create<IHyperVBackend, ScriptedListBackend>();
        ((ScriptedListBackend)(object)backend).List = list;
        return backend;
    }
}

/// <summary>Third mutation sweep: the event hub and the subscription it hands out (see docs/mutation-sweep.md).</summary>
[Collection(Sweep3Serial.Name)]
public sealed class Sweep3HubTests
{
    private const string Alice = "S-1-5-21-1-2-3-1001";
    private static readonly Policy Read = new([Tier.Read]);

    private static VmInfo Vm(Guid id, string name, VmState state = VmState.Off) => new(id, name, state, 2, 512, 0);

    private static List<JsonObject> Drain(VmSubscription sub)
    {
        var events = new List<JsonObject>();
        while (sub.Events.TryRead(out var ev))
        {
            events.Add(ev);
        }

        return events;
    }

    [Fact]
    public void ARenameIsItsOwnEventWithNoPreviousState()
    {
        var id = Guid.NewGuid();
        var name = "old";
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(id, name)]), TimeSpan.Zero, 2, 16, _ => { });
        using var sub = hub.Subscribe(Alice, Read);
        name = "new";
        hub.PollNow();
        var ev = Assert.Single(Drain(sub));
        Assert.Equal("renamed", (string)ev["change"]!);
        Assert.Equal("new", (string)ev["name"]!);
        Assert.Null(ev["previous"]);
    }

    [Fact]
    public void TwoVmsWithOneNameAreListedInIdOrder()
    {
        var low = new Guid("00000000-0000-0000-0000-000000000001");
        var high = new Guid("00000000-0000-0000-0000-000000000002");
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(high, "same"), Vm(low, "same")]), TimeSpan.Zero, 2, 16, _ => { });
        using var sub = hub.Subscribe(Alice, Read);
        Assert.Equal([low, high], sub.Snapshot.Select(v => v.Id));
    }

    [Fact]
    public async Task ClosingASubscriptionEndsItsReader()
    {
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 2, 16, _ => { });
        using var sub = hub.Subscribe(Alice, Read);
        sub.Close("request");
        var ended = await Task.WhenAny(sub.Events.Completion, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(sub.Events.Completion, ended);
        Assert.Equal("request", sub.Reason);
    }

    [Fact]
    public void AScopeThatNamesNoVmShowsNothingNotEverything()
    {
        var id = Guid.NewGuid();
        var state = VmState.Off;
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(id, "a", state)]), TimeSpan.Zero, 2, 16, _ => { });
        using var sub = hub.Subscribe(Alice, new Policy([Tier.Read], vmScope: []));
        Assert.Empty(sub.Snapshot);
        state = VmState.Running;
        hub.PollNow();
        Assert.Empty(Drain(sub));
    }

    [Fact]
    public void AnOwnersSlotIsFreedByDisposeAndCountsAreExactPerOwnerWithoutCase()
    {
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 2, 16, _ => { });
        var a = hub.Subscribe("S-1-5-21-ABC", Read);
        var b = hub.Subscribe("s-1-5-21-abc", Read);
        Assert.Equal(2, hub.CountFor("S-1-5-21-ABC"));
        Assert.Equal(2, hub.Count);
        Assert.Equal(ErrorCode.PolicyDenied, Assert.Throws<HyperWardException>(() => hub.Subscribe("S-1-5-21-abc", Read)).Code);
        a.Dispose();
        Assert.Equal(1, hub.CountFor("S-1-5-21-abc"));
        b.Dispose();
        b.Dispose();
        Assert.Equal(0, hub.CountFor("S-1-5-21-abc"));
        Assert.Equal(0, hub.Count);
    }

    [Fact]
    public void ASubscribeAfterDisposeIsRefused()
    {
        var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 2, 16, _ => { });
        hub.Dispose();
        Assert.Throws<ObjectDisposedException>(() => hub.Subscribe(Alice, Read));
    }

    [Fact]
    public void DisposingTheHubClosesEverySubscriptionWithTheReasonShutdown()
    {
        var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 3, 16, _ => { });
        var subs = new[] { hub.Subscribe(Alice, Read), hub.Subscribe(Alice, Read) };
        hub.Dispose();
        Assert.All(subs, s => Assert.Equal("shutdown", s.Reason));
    }

    [Fact]
    public void TheSnapshotIsTakenFromAFreshPollNotTheLastOne()
    {
        var id = Guid.NewGuid();
        var state = VmState.Off;
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(id, "a", state)]), TimeSpan.Zero, 3, 16, _ => { });
        using var first = hub.Subscribe(Alice, Read);
        state = VmState.Running;
        using var second = hub.Subscribe(Alice, Read);
        Assert.Equal(VmState.Running, Assert.Single(second.Snapshot).State);
        // The poll that opened the second one told the first about the change, and the second is not told again.
        Assert.Single(Drain(first));
        hub.PollNow();
        Assert.Empty(Drain(second));
    }

    [Fact]
    public async Task AFailedPollIsLoggedOncePerRunOfFailuresAndAgainAfterARecovery()
    {
        var failing = false;
        var logs = new List<string>();
        using var hub = new VmEventHub(
            ScriptedListBackend.Create(() => failing ? throw new HyperWardException(ErrorCode.BackendFailure, "down") : []),
            TimeSpan.FromMilliseconds(15), 2, 16, t => { lock (logs) { logs.Add(t); } });
        using var sub = hub.Subscribe(Alice, Read);
        failing = true;
        await WaitFor(() => { lock (logs) { return logs.Count == 1; } });
        await Task.Delay(300);
        lock (logs) { Assert.Single(logs); }
        failing = false;
        await Task.Delay(300);
        failing = true;
        await WaitFor(() => { lock (logs) { return logs.Count == 2; } });
    }

    [Fact]
    public async Task ThePollLoopRestartsAfterItWentIdle()
    {
        var id = Guid.NewGuid();
        var state = VmState.Off;
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(id, "a", state)]), TimeSpan.FromMilliseconds(15), 2, 16, _ => { });
        hub.Subscribe(Alice, Read).Dispose();
        await Task.Delay(300); // the loop sees no subscriber and ends
        using var again = hub.Subscribe(Alice, Read);
        state = VmState.Running;
        await WaitFor(() => again.Events.Count > 0);
        Assert.Equal("state", (string)Drain(again)[0]["change"]!);
    }

    [Fact]
    public async Task DisposingTheHubStopsThePollLoop()
    {
        var polls = 0;
        var hub = new VmEventHub(ScriptedListBackend.Create(() => { Interlocked.Increment(ref polls); return []; }), TimeSpan.FromMilliseconds(15), 2, 16, _ => { });
        hub.Subscribe(Alice, Read);
        await WaitFor(() => Volatile.Read(ref polls) > 3);
        hub.Dispose();
        await Task.Delay(200);
        var after = Volatile.Read(ref polls);
        await Task.Delay(300);
        Assert.Equal(after, Volatile.Read(ref polls));
    }

    [Fact]
    public async Task OneLoopServesManySubscribers()
    {
        var polls = 0;
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => { Interlocked.Increment(ref polls); return []; }), TimeSpan.FromMilliseconds(100), 5, 16, _ => { });
        using var a = hub.Subscribe(Alice, Read);
        using var b = hub.Subscribe(Alice, Read);
        using var c = hub.Subscribe(Alice, Read);
        var before = Volatile.Read(ref polls);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Task.Delay(1050);
        var made = Volatile.Read(ref polls) - before;
        var ticks = (int)(watch.ElapsedMilliseconds / 100); // what one loop could have made in the time the delay really took
        // One loop makes at most one poll per tick (plus a little slack for the tick in flight); three loops would make about three times as many.
        // The floor is only "the loop runs": a starved machine may be late with its ticks, which is not the bug this guards.
        Assert.InRange(made, 2, ticks + 3);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "the condition did not come true");
            await Task.Delay(10);
        }
    }
}
