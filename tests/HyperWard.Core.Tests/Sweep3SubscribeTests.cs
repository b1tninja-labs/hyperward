using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Third mutation sweep: <c>expect_state</c> ordering and <c>subscribe</c> over a real pipe (docs/mutation-sweep.md).</summary>
[Collection(Sweep3Serial.Name)]
public sealed class Sweep3SubscribeTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private readonly string _dir = TestTemp.NewPath("hw-s3sub");
    private readonly List<IDisposable> _cleanup = [];

    public Sweep3SubscribeTests() => Directory.CreateDirectory(_dir);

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

    private static JsonObject Parse(string reply) => JsonNode.Parse(reply)!.AsObject();

    private static VmInfo Vm(Guid id, string name, VmState state = VmState.Off) => new(id, name, state, 2, 512, 0);

    [Fact]
    public void EveryExpectStateOperationChecksTheTierBeforeTheStateSoANoGrantCallerLearnsNothing()
    {
        var vm = Guid.NewGuid();
        var backend = new InMemoryBackend([Vm(vm, "scratch", VmState.Running)]);
        var server = new BrokerServer("unused", backend, new BrokerConfig([]));
        var caller = new BrokerServer.Caller("DOM\\me", [MySid], new Policy([Tier.Read]));
        foreach (var op in OpCatalog.All.Where(o => o.ExpectState))
        {
            var request = new JsonObject
            {
                ["op"] = op.Op, ["vm"] = vm.ToString(), ["checkpoint"] = Guid.NewGuid().ToString(), ["action"] = "turn_off", ["expect_state"] = "Saved",
            };
            var reply = Parse(server.Handle(caller, request.ToJsonString()));
            Assert.False((bool)reply["ok"]!, op.Op);
            Assert.True((int)reply["code"]! == (int)ErrorCode.PolicyDenied, op.Op + ": " + reply.ToJsonString());
        }

        Assert.Equal(VmState.Running, backend.ListVms()[0].State);
    }

    [Fact]
    public void ATierBelowTheOperationsIsRefusedForTheTierWhateverTheStateIs()
    {
        var vm = Guid.NewGuid();
        var server = new BrokerServer("unused", new InMemoryBackend([Vm(vm, "scratch", VmState.Running)]), new BrokerConfig([]));
        var caller = new BrokerServer.Caller("DOM\\me", [MySid], new Policy([Tier.Read, Tier.Operate, Tier.Provision]));
        foreach (var op in new[] { "delete_vm", "delete_checkpoint" })
        {
            var request = new JsonObject { ["op"] = op, ["vm"] = vm.ToString(), ["checkpoint"] = Guid.NewGuid().ToString(), ["name"] = "scratch", ["expect_state"] = "Off" };
            Assert.Equal((int)ErrorCode.PolicyDenied, (int)Parse(server.Handle(caller, request.ToJsonString()))["code"]!);
        }

        var operateOnly = new BrokerServer.Caller("DOM\\me", [MySid], new Policy([Tier.Read, Tier.Operate]));
        var attach = new JsonObject { ["op"] = "attach_vm_disk", ["vm"] = vm.ToString(), ["expect_state"] = "Running" };
        Assert.Equal((int)ErrorCode.PolicyDenied, (int)Parse(server.Handle(operateOnly, attach.ToJsonString()))["code"]!);
    }

    [Fact]
    public async Task ChangesToTwoVmsInDifferentLockStripesRunAtOnce()
    {
        // The lock is one of 64 chosen by the VM's id: two VMs on different stripes do not wait for each other.
        static uint Stripe(Guid g) => (uint)g.GetHashCode() % 64;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        while (Stripe(a) == Stripe(b))
        {
            b = Guid.NewGuid();
        }

        var inner = new InMemoryBackend([new VmInfo(a, "a", VmState.Running, 2, 512, 10), new VmInfo(b, "b", VmState.Running, 2, 512, 10)]);
        var (backend, proxy) = CountingProxy.Wrap(inner);
        proxy.SetPowerRendezvous = new CountdownEvent(2); // each change waits in the backend until the other one is in it too
        var server = new BrokerServer("unused", backend, new BrokerConfig([]));
        var caller = new BrokerServer.Caller("DOM\\me", [MySid], new Policy([Tier.Read, Tier.Operate]));
        string Power(Guid vm) => new JsonObject { ["op"] = "vm_power", ["vm"] = vm.ToString(), ["action"] = "turn_off", ["expect_state"] = "Running" }.ToJsonString();

        var both = await Task.WhenAll(Task.Run(() => server.Handle(caller, Power(a))), Task.Run(() => server.Handle(caller, Power(b))));
        Assert.All(both, r => Assert.True((bool)Parse(r)["ok"]!, r));
        Assert.Equal(2, proxy.MaxSetPowerInFlight); // overlap observed directly: changes to two VMs ran one after the other otherwise
    }

    [Fact]
    public void ThePollIntervalIsReportedInMilliseconds()
    {
        var server = new BrokerServer("unused", new InMemoryBackend([]), new BrokerConfig([]) { EventPollInterval = TimeSpan.FromMilliseconds(250) });
        _cleanup.Add(server.Events);
        var caller = new BrokerServer.Caller("DOM\\me", [MySid], new Policy([Tier.Read]));
        var slot = new BrokerServer.StreamSlot();
        var reply = Parse(server.Handle(caller, """{"op":"subscribe"}""", slot));
        Assert.Equal(250, (int)reply["result"]!["poll_ms"]!);
        slot.Subscription!.Dispose();
    }

    [Fact]
    public void TheHubsStallLimitIsTenSeconds() => Assert.Equal(10_000, VmEventHub.WriteStallMs);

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

    private Running Start(IHyperVBackend backend, AuditLog log, int queue = 256)
    {
        var pipe = "hw-s3sub-" + Guid.NewGuid().ToString("N");
        var config = new BrokerConfig([(MySid, Policy.Parse("read", null))])
        {
            EventPollInterval = TimeSpan.FromMilliseconds(25),
            SubscriberQueueEvents = queue,
        };
        var server = new BrokerServer(pipe, backend, config, auditLog: log);
        _cleanup.Add(server.Events);
        var stop = new CancellationTokenSource();
        return new Running { Pipe = pipe, Server = server, Stop = stop, Task = Task.Run(() => server.RunAsync(stop.Token)) };
    }

    private static T Within<T>(Func<T> read)
    {
        var task = Task.Run(read);
        Assert.True(task.Wait(TimeSpan.FromSeconds(15)), "nothing arrived in 15 seconds");
        return task.Result;
    }

    private static JsonObject[] Records(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return [.. new StreamReader(stream).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject())];
    }

    [Fact]
    public async Task TheEndedRecordCountsTheEventsWrittenAndNamesWhyItEnded()
    {
        var path = Path.Combine(_dir, "count.jsonl");
        using var log = new AuditLog(path);
        var a = Guid.NewGuid();
        var backend = new InMemoryBackend([Vm(a, "alpha")]);
        await using var running = Start(backend, log);
        var client = BrokerClient.Connect(running.Pipe);
        client.Send(new JsonObject { ["op"] = "subscribe" });
        backend.SetPower(a, PowerAction.Start);
        Within(client.ReadEvent);
        backend.SetPower(a, PowerAction.Pause);
        Within(client.ReadEvent);
        client.Dispose();
        Assert.True(SpinWait.SpinUntil(() => Records(path).Any(r => (string)r["phase"]! == "ended"), TimeSpan.FromSeconds(10)));
        var ended = Records(path).Single(r => (string)r["phase"]! == "ended");
        Assert.Equal(2, (int)ended["events"]!);
        Assert.Equal("client", (string)ended["reason"]!);
    }

    [Fact]
    public async Task WhenTheHubIsStoppedTheSubscriberIsToldWhyAndTheRecordSaysTheSame()
    {
        var path = Path.Combine(_dir, "shutdown.jsonl");
        using var log = new AuditLog(path);
        var backend = new InMemoryBackend([Vm(Guid.NewGuid(), "alpha")]);
        await using var running = Start(backend, log);
        using var client = BrokerClient.Connect(running.Pipe);
        client.Send(new JsonObject { ["op"] = "subscribe" });
        running.Server.Events.Dispose();
        var closing = Within(client.ReadEvent)!;
        Assert.Equal("closed", (string)closing["event"]!);
        Assert.Equal("shutdown", (string)closing["reason"]!);
        Assert.True(SpinWait.SpinUntil(() => Records(path).Any(r => (string)r["phase"]! == "ended"), TimeSpan.FromSeconds(10)));
        Assert.Equal("shutdown", (string)Records(path).Single(r => (string)r["phase"]! == "ended")["reason"]!);
    }

    [Fact]
    public async Task ASubscriberThatStopsReadingIsCutOffAsStalledAfterAboutTenSeconds()
    {
        var path = Path.Combine(_dir, "stall.jsonl");
        using var log = new AuditLog(path);
        var flip = 0;
        var id = Guid.NewGuid();
        var backend = ScriptedListBackend.Create(() => [Vm(id, new string('n', 200), Interlocked.Increment(ref flip) % 2 == 0 ? VmState.Running : VmState.Off)]);
        await using var running = Start(backend, log, queue: 100_000);
        using var client = BrokerClient.Connect(running.Pipe);
        client.Send(new JsonObject { ["op"] = "subscribe" });

        // The client never reads again. The pipe has no buffer worth the name, so the next write cannot finish.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(SpinWait.SpinUntil(() => Records(path).Any(r => (string)r["phase"]! == "ended"), TimeSpan.FromSeconds(30)), "a stalled write was never cut off");
        Assert.InRange(watch.Elapsed.TotalSeconds, 8, 25);
        Assert.Equal("stalled", (string)Records(path).Single(r => (string)r["phase"]! == "ended")["reason"]!);
    }
}
