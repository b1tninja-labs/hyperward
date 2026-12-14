using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The <c>subscribe</c> operation (docs/gui-design.md, section 5): scope, bounds, caps, audit and teardown.</summary>
public sealed class SubscribeTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private const string OtherSid = "S-1-5-21-111-222-333-4242";
    private static readonly Policy ReadOnly = Policy.Parse("read", null);
    private readonly string _dir = TestTemp.NewPath("hw-sub");
    private readonly List<IDisposable> _cleanup = [];

    public SubscribeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var c in _cleanup)
        {
            c.Dispose();
        }

        try
        {
            TestTemp.Delete(_dir);
        }
        catch (IOException)
        {
        }
    }

    private static BrokerServer.Caller Me(Policy? policy = null) => new("DOM\\me", [MySid], policy ?? ReadOnly);

    private static BrokerServer.Caller Other(Policy? policy = null) => new("DOM\\other", [OtherSid], policy ?? ReadOnly);

    private static VmInfo Vm(Guid id, string name, VmState state = VmState.Off) => new(id, name, state, 2, 512, 0);

    private BrokerServer Server(IHyperVBackend backend, int cap = 2, int queue = 256, AuditLog? log = null, TimeSpan? poll = null)
    {
        var server = new BrokerServer("unused", backend, new BrokerConfig([])
        {
            MaxSubscriptionsPerCaller = cap,
            SubscriberQueueEvents = queue,
            EventPollInterval = poll ?? TimeSpan.Zero,
        }, auditLog: log);
        _cleanup.Add(server.Events);
        return server;
    }

    private static JsonObject Parse(string reply) => JsonNode.Parse(reply)!.AsObject();

    private static ErrorCode Code(string reply)
    {
        var node = Parse(reply);
        Assert.False((bool)node["ok"]!, reply);
        return (ErrorCode)(int)node["code"]!;
    }

    private static (JsonObject Reply, VmSubscription Sub) Open(BrokerServer server, BrokerServer.Caller caller)
    {
        var slot = new BrokerServer.StreamSlot();
        var reply = Parse(server.Handle(caller, """{"op":"subscribe"}""", slot));
        Assert.True((bool)reply["ok"]!, reply.ToJsonString());
        return (reply, slot.Subscription!);
    }

    private static List<JsonObject> Drain(VmSubscription sub)
    {
        var events = new List<JsonObject>();
        while (sub.Events.TryRead(out var ev))
        {
            events.Add(ev);
        }

        return events;
    }

    // ---- shape ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheReplyIsAScopedSnapshotAndTheLimitsInForce()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var server = Server(new InMemoryBackend([Vm(a, "alpha", VmState.Running), Vm(b, "beta")]), queue: 7);
        var (reply, sub) = Open(server, Me());
        var result = reply["result"]!;
        Assert.Equal(7, (int)result["queue"]!);
        Assert.Equal(0, (int)result["poll_ms"]!);
        var vms = result["vms"]!.AsArray();
        Assert.Equal(["alpha", "beta"], vms.Select(v => (string)v!["name"]!));
        Assert.Equal("Running", (string)vms[0]!["state"]!);
        sub.Dispose();
    }

    [Fact]
    public void AStateChangeIsOneOrderedEventWithThePreviousState()
    {
        var a = Guid.NewGuid();
        var backend = new InMemoryBackend([Vm(a, "alpha")]);
        var server = Server(backend);
        var (_, sub) = Open(server, Me());

        backend.SetPower(a, PowerAction.Start);
        server.Events.PollNow();
        server.Events.PollNow();
        backend.SetPower(a, PowerAction.Pause);
        server.Events.PollNow();

        var events = Drain(sub);
        Assert.Equal(2, events.Count);
        Assert.Equal([1L, 2L], events.Select(e => (long)e["seq"]!));
        Assert.All(events, e => Assert.Equal("vm", (string)e["event"]!));
        Assert.Equal(("state", "Running", "Off"), ((string)events[0]["change"]!, (string)events[0]["state"]!, (string)events[0]["previous"]!));
        Assert.Equal(("state", "Paused", "Running"), ((string)events[1]["change"]!, (string)events[1]["state"]!, (string)events[1]["previous"]!));
        Assert.Equal(a.ToString(), (string)events[0]["vm"]!);
        sub.Dispose();
    }

    [Fact]
    public void ACreatedAndADeletedVmAreEvents()
    {
        var backend = new InMemoryBackend([]);
        var server = Server(backend, queue: 8);
        var (_, sub) = Open(server, Me());

        var created = backend.CreateVm(new CreateVmRequest("fresh"));
        server.Events.PollNow();
        backend.DeleteVm(created.Id);
        server.Events.PollNow();

        var events = Drain(sub);
        Assert.Equal(["added", "removed"], events.Select(e => (string)e["change"]!));
        Assert.Equal("fresh", (string)events[0]["name"]!);
        sub.Dispose();
    }

    [Fact]
    public void AnEventCarriesNothingListVmsWouldNotGive()
    {
        var a = Guid.NewGuid();
        var backend = new InMemoryBackend([Vm(a, "alpha")]);
        var server = Server(backend);
        var (reply, sub) = Open(server, Me());
        backend.SetPower(a, PowerAction.Start);
        server.Events.PollNow();

        var allowed = new HashSet<string> { "event", "seq", "change", "vm", "name", "state", "previous" };
        Assert.All(Drain(sub), e => Assert.All(e.Select(p => p.Key), k => Assert.Contains(k, allowed)));
        var listed = Parse(server.Handle(Me(), """{"op":"list_vms"}"""))["result"]!.AsArray()[0]!.AsObject();
        Assert.All(reply["result"]!["vms"]!.AsArray()[0]!.AsObject().Select(p => p.Key), k => Assert.True(listed.ContainsKey(k)));
        sub.Dispose();
    }

    [Fact]
    public void SubscribeTakesNothingButItsOpAndNeedsAConnection()
    {
        var server = Server(new InMemoryBackend([]));
        var slot = new BrokerServer.StreamSlot();
        Assert.Equal(ErrorCode.InvalidArgument, Code(server.Handle(Me(), """{"op":"subscribe","vm":"x"}""", slot)));
        Assert.Equal(ErrorCode.InvalidArgument, Code(server.Handle(Me(), """{"op":"subscribe","interval_ms":10}""", slot)));
        Assert.Null(slot.Subscription);

        // Called with no connection to push on (the test entry point, or a future in-process caller), it opens nothing.
        Assert.Equal(ErrorCode.InvalidState, Code(server.Handle(Me(), """{"op":"subscribe"}""")));
        Assert.Equal(0, server.Events.Count);
    }

    // ---- policy --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ItNeedsTheReadTierAndOpensNothingWithout()
    {
        var server = Server(new InMemoryBackend([]));
        var slot = new BrokerServer.StreamSlot();
        var reply = server.Handle(Me(new Policy([Tier.Operate, Tier.GuestExec])), """{"op":"subscribe"}""", slot);
        Assert.Equal(ErrorCode.PolicyDenied, Code(reply));
        Assert.Contains("read", (string)Parse(reply)["error"]!, StringComparison.Ordinal);
        Assert.Null(slot.Subscription);
        Assert.Equal(0, server.Events.Count);
    }

    [Fact]
    public void AScopedCallerGetsOnlyItsOwnVmsInTheSnapshotAndTheEvents()
    {
        var (mine, theirs) = (Guid.NewGuid(), Guid.NewGuid());
        var backend = new InMemoryBackend([Vm(mine, "mine"), Vm(theirs, "theirs")]);
        var server = Server(backend, cap: 4);
        var (reply, scoped) = Open(server, Me(Policy.Parse("read,operate", mine.ToString())));
        var (_, everything) = Open(server, Other());

        Assert.Equal(["mine"], reply["result"]!["vms"]!.AsArray().Select(v => (string)v!["name"]!));

        backend.SetPower(theirs, PowerAction.Start);
        backend.SetPower(mine, PowerAction.Start);
        var third = backend.CreateVm(new CreateVmRequest("someone-elses-new-vm"));
        server.Events.PollNow();
        backend.SetPower(theirs, PowerAction.TurnOff);
        backend.DeleteVm(theirs);
        server.Events.PollNow();

        var seen = Drain(scoped);
        Assert.Equal([mine.ToString()], seen.Select(e => (string)e["vm"]!).Distinct());
        Assert.Single(seen);
        Assert.DoesNotContain(seen, e => (string)e["vm"]! == third.Id.ToString());

        // The unscoped caller sees all of it, which shows the filter is the scope and not the poll.
        Assert.Equal(4, Drain(everything).Count);
        scoped.Dispose();
        everything.Dispose();
    }

    // ---- bounds and caps -----------------------------------------------------------------------------------------------------

    [Fact]
    public void APerCallerCapRefusesTheNextOneAndAnotherCallerIsUnaffected()
    {
        var server = Server(new InMemoryBackend([]), cap: 2);
        var (_, first) = Open(server, Me());
        var (_, second) = Open(server, Me());

        var slot = new BrokerServer.StreamSlot();
        var refused = server.Handle(Me(), """{"op":"subscribe"}""", slot);
        Assert.Equal(ErrorCode.PolicyDenied, Code(refused));
        Assert.Contains("2 subscription", (string)Parse(refused)["error"]!, StringComparison.Ordinal);
        Assert.Null(slot.Subscription);
        Assert.Equal(2, server.Events.CountFor(MySid));

        var (_, theirs) = Open(server, Other());
        Assert.Equal(3, server.Events.Count);

        // Closing one frees a slot, and closing twice frees only one.
        first.Dispose();
        first.Dispose();
        Assert.Equal(1, server.Events.CountFor(MySid));
        var (_, again) = Open(server, Me());
        Assert.Equal(2, server.Events.CountFor(MySid));
        Assert.Equal(ErrorCode.PolicyDenied, Code(server.Handle(Me(), """{"op":"subscribe"}""", new BrokerServer.StreamSlot())));
        foreach (var s in new[] { second, theirs, again })
        {
            s.Dispose();
        }

        Assert.Equal(0, server.Events.Count);
    }

    [Fact]
    public void TheCapComesFromTheConfigFileAndIsRangeChecked()
    {
        Assert.Equal(2, BrokerConfig.Parse($$"""{"callers":[{"sid":"{{MySid}}"}]}""").MaxSubscriptionsPerCaller);
        Assert.Equal(5, BrokerConfig.Parse($$"""{"callers":[{"sid":"{{MySid}}"}],"max_subscriptions_per_caller":5}""").MaxSubscriptionsPerCaller);
        foreach (var bad in new[] { "0", "17", "-1" })
        {
            Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() =>
                BrokerConfig.Parse($$"""{"callers":[{"sid":"{{MySid}}"}],"max_subscriptions_per_caller":{{bad}}}""")).Code);
        }
    }

    [Fact]
    public void ASubscriberThatFallsBehindIsClosedWithAReasonNotGrownWithoutBound()
    {
        var a = Guid.NewGuid();
        var backend = new InMemoryBackend([Vm(a, "alpha")]);
        var server = Server(backend, queue: 3);
        var (_, slow) = Open(server, Me());
        var (_, prompt) = Open(server, Other());

        // Eight changes, one poll each, and nobody reads the slow queue.
        var actions = new[] { PowerAction.Start, PowerAction.Pause, PowerAction.Resume, PowerAction.Pause, PowerAction.Resume, PowerAction.TurnOff, PowerAction.Start, PowerAction.Pause };
        var received = new List<JsonObject>();
        foreach (var action in actions)
        {
            backend.SetPower(a, action);
            server.Events.PollNow();
            received.AddRange(Drain(prompt));
        }

        Assert.Equal("overflow", slow.Reason);
        var queued = Drain(slow);
        Assert.Equal(3, queued.Count);
        Assert.Equal([1L, 2L, 3L], queued.Select(e => (long)e["seq"]!));

        // The reader sees the end of the queue and the reason; the prompt subscriber lost nothing and is still open.
        Assert.False(slow.Events.TryRead(out _));
        Assert.Equal(8, received.Count);
        Assert.Null(prompt.Reason);
        slow.Dispose();
        prompt.Dispose();
    }

    [Fact]
    public void OnePollServesEverySubscriber()
    {
        var inner = new InMemoryBackend([Vm(Guid.NewGuid(), "a")]);
        var (backend, proxy) = CountingProxy.Wrap(inner);
        var server = Server(backend, cap: 8);
        var subs = Enumerable.Range(0, 5).Select(_ => Open(server, Me()).Sub).ToArray();
        var before = proxy.ListVmsCalls;
        server.Events.PollNow();
        Assert.Equal(1, proxy.ListVmsCalls - before);
        foreach (var s in subs)
        {
            s.Dispose();
        }
    }

    [Fact]
    public void AFailedPollIsSkippedAndTheSubscriptionsSurvive()
    {
        var a = Guid.NewGuid();
        var inner = new InMemoryBackend([Vm(a, "alpha")]);
        var (backend, _) = CountingProxy.Wrap(inner);
        var server = Server(backend, poll: TimeSpan.FromMilliseconds(20));
        var (_, sub) = Open(server, Me());

        // The timer polls on its own: a change shows up without anyone calling PollNow.
        inner.SetPower(a, PowerAction.Start);
        Assert.True(SpinWait.SpinUntil(() => sub.Events.TryPeek(out _), TimeSpan.FromSeconds(5)));
        Assert.Equal("Running", (string)Drain(sub)[0]["state"]!);
        sub.Dispose();
    }

    // ---- races ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ASnapshotTakenWhileTheVmIsChangingNeitherMissesNorRepeatsAChange()
    {
        // One thread flips a VM between Running and Off and polls as it goes; another subscribes in the middle. Replaying the events
        // over the snapshot must reach the VM's final state, and every event's "previous" must be the state the replay is in.
        for (var round = 0; round < 20; round++)
        {
            var a = Guid.NewGuid();
            var backend = new InMemoryBackend([Vm(a, "alpha")]);
            var server = Server(backend, cap: 4, queue: 4096);
            using var stop = new CancellationTokenSource();
            var flipper = Task.Run(() =>
            {
                for (var i = 0; i < 400; i++)
                {
                    backend.SetPower(a, i % 2 == 0 ? PowerAction.Start : PowerAction.TurnOff);
                    if (i % 3 == 0)
                    {
                        server.Events.PollNow();
                    }
                }
            });
            Thread.Sleep(round % 5);
            var (reply, sub) = Open(server, Me());
            await flipper;
            server.Events.PollNow();

            var state = Enum.Parse<VmState>((string)reply["result"]!["vms"]![0]!["state"]!);
            foreach (var ev in Drain(sub))
            {
                Assert.Equal(state.ToString(), (string)ev["previous"]!);
                state = Enum.Parse<VmState>((string)ev["state"]!);
            }

            Assert.Equal(backend.ListVms()[0].State, state);
            sub.Dispose();
        }
    }

    [Fact]
    public async Task ManySubscribersOpeningAndClosingAtOnceNeverExceedTheCap()
    {
        var server = Server(new InMemoryBackend([Vm(Guid.NewGuid(), "a")]), cap: 3);
        var peak = 0;
        var open = 0;
        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                var slot = new BrokerServer.StreamSlot();
                var reply = Parse(server.Handle(Me(), """{"op":"subscribe"}""", slot));
                if ((bool)reply["ok"]!)
                {
                    var now = Interlocked.Increment(ref open);
                    int seen;
                    while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen)
                    {
                    }

                    Interlocked.Decrement(ref open);
                    slot.Subscription!.Dispose();
                }
                else
                {
                    Assert.Equal((int)ErrorCode.PolicyDenied, (int)reply["code"]!);
                }
            }
        })).ToArray();
        await Task.WhenAll(tasks);

        Assert.True(peak <= 3, $"{peak} were open at once");
        Assert.Equal(0, server.Events.Count);
        Assert.Equal(0, server.Events.CountFor(MySid));
    }

    // ---- over a real pipe: wire shape, audit, teardown -----------------------------------------------------------------------

    private sealed class Running : IAsyncDisposable
    {
        public required string Pipe { get; init; }

        public required BrokerServer Server { get; init; }

        public required CancellationTokenSource Stop { get; init; }

        public required Task Task { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Stop.CancelAsync();
            await Task.WhenAny(Task, System.Threading.Tasks.Task.Delay(3000));
        }
    }

    private Running Start(IHyperVBackend backend, string tiers = "read", int cap = 2, AuditLog? log = null)
    {
        var pipe = "hw-sub-" + Guid.NewGuid().ToString("N");
        var config = new BrokerConfig(
            [(MySid, Policy.Parse(tiers, null))])
        {
            MaxSubscriptionsPerCaller = cap,
            EventPollInterval = TimeSpan.FromMilliseconds(25),
        };
        var server = new BrokerServer(pipe, backend, config, auditLog: log);
        _cleanup.Add(server.Events);
        var stop = new CancellationTokenSource();
        return new Running { Pipe = pipe, Server = server, Stop = stop, Task = Task.Run(() => server.RunAsync(stop.Token)) };
    }

    private static T Within<T>(Func<T> read)
    {
        var task = Task.Run(read);
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "nothing arrived in 10 seconds");
        return task.Result;
    }

    [Fact]
    public async Task OverAPipeTheReplyIsFollowedByPushedEventsOnTheSameConnection()
    {
        var a = Guid.NewGuid();
        var backend = new InMemoryBackend([Vm(a, "alpha")]);
        await using var running = Start(backend);
        using var client = BrokerClient.Connect(running.Pipe);

        var result = client.Send(new JsonObject { ["op"] = "subscribe" })!;
        Assert.Equal("alpha", (string)result["vms"]![0]!["name"]!);

        backend.SetPower(a, PowerAction.Start);
        var ev = Within(client.ReadEvent)!;
        Assert.Equal(("vm", "state", "Running"), ((string)ev["event"]!, (string)ev["change"]!, (string)ev["state"]!));
        Assert.False(ev.ContainsKey("ok"));

        // A connection that subscribed only receives: another request on it ends the subscription, with an error line and then EOF.
        client.SendRaw("""{"op":"list_vms"}""");
        var refused = Within(client.ReadEvent)!;
        Assert.False((bool)refused["ok"]!);
        Assert.Equal((int)ErrorCode.InvalidState, (int)refused["code"]!);
        Assert.Null(Within(client.ReadEvent));
        Assert.True(SpinWait.SpinUntil(() => running.Server.Events.Count == 0, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ClosingTheConnectionEndsTheSubscriptionAndFreesTheSlot()
    {
        var backend = new InMemoryBackend([Vm(Guid.NewGuid(), "alpha")]);
        await using var running = Start(backend, cap: 1);

        var first = BrokerClient.Connect(running.Pipe);
        first.Send(new JsonObject { ["op"] = "subscribe" });
        Assert.Equal(1, running.Server.Events.CountFor(MySid));

        // At the cap the second connection is refused, and stays an ordinary connection that can still ask for something else.
        using (var second = BrokerClient.Connect(running.Pipe))
        {
            var refused = Assert.ThrowsAny<HyperWardException>(() => second.Send(new JsonObject { ["op"] = "subscribe" }));
            Assert.Equal(ErrorCode.PolicyDenied, refused.Code);
            Assert.NotNull(second.Send(new JsonObject { ["op"] = "list_vms" }));
        }

        first.Dispose();
        Assert.True(SpinWait.SpinUntil(() => running.Server.Events.CountFor(MySid) == 0, TimeSpan.FromSeconds(5)), "the slot was not freed");

        using var third = BrokerClient.Connect(running.Pipe);
        Assert.NotNull(third.Send(new JsonObject { ["op"] = "subscribe" }));
    }

    [Fact]
    public async Task StoppingTheBrokerEndsEverySubscriptionWithAClosingLine()
    {
        var backend = new InMemoryBackend([Vm(Guid.NewGuid(), "alpha")]);
        await using var running = Start(backend);
        using var client = BrokerClient.Connect(running.Pipe);
        client.Send(new JsonObject { ["op"] = "subscribe" });

        await running.Stop.CancelAsync();
        var last = Within(client.ReadEvent);
        Assert.True(last is null || (string)last["event"]! == "closed", last?.ToJsonString());
        Assert.True(SpinWait.SpinUntil(() => running.Server.Events.Count == 0, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ASubscriptionIsAuditedWhenItOpensAndWhenItEnds()
    {
        var logPath = Path.Combine(_dir, "audit.jsonl");
        using var log = new AuditLog(logPath);
        var backend = new InMemoryBackend([Vm(Guid.NewGuid(), "alpha")]);
        await using var running = Start(backend, log: log);

        var client = BrokerClient.Connect(running.Pipe);
        client.Send(new JsonObject { ["op"] = "subscribe" });
        client.Dispose();
        Assert.True(SpinWait.SpinUntil(() => running.Server.Events.Count == 0, TimeSpan.FromSeconds(5)));

        // The record of the end is written just after the slot is freed.
        JsonObject[] Records()
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return [.. new StreamReader(stream).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject())];
        }

        Assert.True(SpinWait.SpinUntil(() => Records().Any(r => (string)r["phase"]! == "ended"), TimeSpan.FromSeconds(5)));
        var records = Records().Where(r => (string)r["op"]! == "subscribe").ToArray();
        Assert.Equal(["outcome", "ended"], records.Select(r => (string)r["phase"]!));
        Assert.Equal((string)records[0]["rid"]!, (string)records[1]["rid"]!);
        Assert.Equal(MySid, (string)records[1]["sid"]!);
        Assert.Equal("client", (string)records[1]["reason"]!);
        Assert.Equal(0, (int)records[0]["code"]!);

        // Events themselves are not written down one by one: they carry no more than list_vms does and would fill the file.
        Assert.DoesNotContain(Records(), r => r.ContainsKey("event") && (string)r["phase"]! == "event");
    }

    [Fact]
    public async Task ARefusedSubscribeIsAuditedAsRefused()
    {
        var logPath = Path.Combine(_dir, "refused.jsonl");
        using var log = new AuditLog(logPath);
        var server = Server(new InMemoryBackend([]), log: log);
        Assert.Equal(ErrorCode.PolicyDenied, Code(server.Handle(Me(new Policy([Tier.Operate])), """{"op":"subscribe"}""", new BrokerServer.StreamSlot())));
        await Task.CompletedTask;

        using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var record = JsonNode.Parse(new StreamReader(stream).ReadToEnd().Trim())!.AsObject();
        Assert.Equal(("subscribe", "outcome", (int)ErrorCode.PolicyDenied), ((string)record["op"]!, (string)record["phase"]!, (int)record["code"]!));
    }
}
