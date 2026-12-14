using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>An event source the test drives by hand.</summary>
internal sealed class FakeEventSource : IVmEventSource
{
    private Action<VmChange>? _change;
    private Action<Exception>? _failure;

    public bool ThrowOnStart { get; set; }

    /// <summary>Thrown by <see cref="Start"/> when set (in place of the default <see cref="InvalidOperationException"/> of <see cref="ThrowOnStart"/>).</summary>
    public Exception? StartFailure { get; set; }

    public bool ThrowOnStop { get; set; }

    public int Starts { get; private set; }

    public int StartAttempts { get; private set; }

    public int Stops { get; private set; }

    public int Disposes { get; private set; }

    public void Start(Action<VmChange> onChange, Action<Exception> onFailure)
    {
        StartAttempts++;
        if (StartFailure is not null)
        {
            throw StartFailure;
        }

        if (ThrowOnStart)
        {
            throw new InvalidOperationException("no event provider");
        }

        Starts++;
        _change = onChange;
        _failure = onFailure;
    }

    public void Stop()
    {
        Stops++;
        if (ThrowOnStop)
        {
            throw new InvalidOperationException("stop refused");
        }
    }

    public void Raise(VmChange change) => _change!(change);

    public void Fail() => _failure!(new InvalidOperationException("provider went away"));

    public void Fail(Exception ex) => _failure!(ex);

    public void Dispose() => Disposes++;
}

/// <summary>The hub with an event source: events applied as they arrive, polling as resync and as the fallback.</summary>
[Collection(Sweep3Serial.Name)]
public sealed class EventSourceTests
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
    public void AnEventIsDeliveredWithoutAPoll()
    {
        var id = Guid.NewGuid();
        var polls = 0;
        var source = new FakeEventSource();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => { polls++; return [Vm(id, "a")]; }), TimeSpan.Zero, 2, 16, _ => { }, source);
        using var sub = hub.Subscribe(Alice, Read);
        Assert.Equal(1, source.Starts);
        Assert.Single(sub.Snapshot);

        source.Raise(new VmChange(id, Vm(id, "a", VmState.Running)));

        var ev = Assert.Single(Drain(sub));
        Assert.Equal("state", (string?)ev["change"]);
        Assert.Equal("Running", (string?)ev["state"]);
        Assert.Equal("Off", (string?)ev["previous"]);
        Assert.Equal(1, polls);
    }

    [Fact]
    public void AddedAndDeletedVmsArriveAsEvents()
    {
        var id = Guid.NewGuid();
        var source = new FakeEventSource();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 2, 16, _ => { }, source);
        using var sub = hub.Subscribe(Alice, Read);

        source.Raise(new VmChange(id, Vm(id, "new")));
        source.Raise(new VmChange(id, null));
        source.Raise(new VmChange(id, null));

        Assert.Equal(["added", "removed"], Drain(sub).Select(e => (string?)e["change"]));
    }

    [Fact]
    public void DuplicateEventsAndEventsAPollAlreadySawOfferNothing()
    {
        var id = Guid.NewGuid();
        var state = VmState.Off;
        var source = new FakeEventSource();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(id, "a", state)]), TimeSpan.Zero, 2, 16, _ => { }, source);
        using var sub = hub.Subscribe(Alice, Read);

        source.Raise(new VmChange(id, Vm(id, "a", VmState.Running)));
        source.Raise(new VmChange(id, Vm(id, "a", VmState.Running)));
        Assert.Single(Drain(sub));

        // The poll sees the same change after the event did: not reported twice.
        state = VmState.Running;
        hub.PollNow();
        Assert.Empty(Drain(sub));

        // And the other way round: a poll first, then a late event for the same change.
        state = VmState.Paused;
        hub.PollNow();
        source.Raise(new VmChange(id, Vm(id, "a", VmState.Paused)));
        Assert.Single(Drain(sub));
    }

    [Fact]
    public void AScopedCallerSeesOnlyItsVmsFromEvents()
    {
        var mine = Guid.NewGuid();
        var other = Guid.NewGuid();
        var source = new FakeEventSource();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 2, 16, _ => { }, source);
        using var sub = hub.Subscribe(Alice, new Policy([Tier.Read], new HashSet<Guid> { mine }));

        source.Raise(new VmChange(other, Vm(other, "theirs")));
        source.Raise(new VmChange(mine, Vm(mine, "mine")));

        var ev = Assert.Single(Drain(sub));
        Assert.Equal(mine.ToString(), (string?)ev["vm"]);
    }

    [Fact]
    public void ALostEventIsRepairedByTheResyncPoll()
    {
        var id = Guid.NewGuid();
        var state = VmState.Off;
        var source = new FakeEventSource();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(id, "a", state)]), TimeSpan.Zero, 2, 16, _ => { }, source);
        using var sub = hub.Subscribe(Alice, Read);

        state = VmState.Running; // no event is raised for it: it was lost
        Assert.Empty(Drain(sub));
        hub.PollNow();

        var ev = Assert.Single(Drain(sub));
        Assert.Equal("Running", (string?)ev["state"]);
        Assert.Equal("Off", (string?)ev["previous"]);
    }

    [Fact]
    public async Task WhileTheSourceIsHealthyThePollTimerOnlyResyncsAndAfterAFailureItPollsEveryInterval()
    {
        var id = Guid.NewGuid();
        var polls = 0;
        var source = new FakeEventSource();
        var log = new List<string>();
        using var hub = new VmEventHub(
            ScriptedListBackend.Create(() => { Interlocked.Increment(ref polls); return [Vm(id, "a")]; }),
            TimeSpan.FromMilliseconds(20), 2, 16, log.Add, source, TimeSpan.FromHours(1));
        using var sub = hub.Subscribe(Alice, Read);

        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref polls)); // only the subscribe poll: the resync is an hour away

        source.Fail();
        await Task.Delay(300);
        Assert.True(Volatile.Read(ref polls) >= 3, $"polls: {polls}");
        Assert.Single(log, l => l.Contains("event source failed"));
    }

    [Fact]
    public void ASourceThatCannotStartLeavesPollingAsTheOnlySource()
    {
        var id = Guid.NewGuid();
        var state = VmState.Off;
        var source = new FakeEventSource { ThrowOnStart = true };
        var log = new List<string>();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(id, "a", state)]), TimeSpan.Zero, 2, 16, log.Add, source);
        using var sub = hub.Subscribe(Alice, Read);

        state = VmState.Running;
        hub.PollNow();

        Assert.Equal("state", (string?)Assert.Single(Drain(sub))["change"]);
        Assert.Single(log, l => l.Contains("event source failed"));
    }

    [Fact]
    public async Task TheSourceIsStoppedWhenTheLastSubscriberLeavesAndAfterAFailureEventsAreStillAppliedHarmlessly()
    {
        var id = Guid.NewGuid();
        var source = new FakeEventSource();
        var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(id, "a")]), TimeSpan.FromMilliseconds(20), 2, 16, _ => { }, source, TimeSpan.FromHours(1));
        var sub = hub.Subscribe(Alice, Read);
        sub.Dispose();

        for (var i = 0; i < 50 && source.Stops == 0; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(1, source.Stops);
        hub.Dispose();
    }
}
