using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Wmi;
using Xunit;
using static HyperWard.Core.Tests.WmiStorageLogicTests;

namespace HyperWard.Core.Tests;

/// <summary>Fourth mutation sweep: the event source of the hub, the pinned subscription and the repeated-member check of the client transport, the orphaned subscription of the server, and the small logic added since (see docs/mutation-sweep.md).</summary>
[Collection(Sweep3Serial.Name)]
public sealed class Sweep4HubTests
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
    public void ARenameArrivesAsAnEventWithNoPreviousStateAndIsOfferedOnce()
    {
        var id = Guid.NewGuid();
        var source = new FakeEventSource();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(id, "old")]), TimeSpan.Zero, 2, 16, _ => { }, source);
        using var sub = hub.Subscribe(Alice, Read);

        source.Raise(new VmChange(id, Vm(id, "new")));
        source.Raise(new VmChange(id, Vm(id, "new")));

        var ev = Assert.Single(Drain(sub));
        Assert.Equal("renamed", (string?)ev["change"]);
        Assert.Equal("new", (string?)ev["name"]);
        Assert.Null(ev["previous"]);
    }

    [Fact]
    public void ManySubscribersStartTheSourceOnceAndAFailedStartIsNeverRetried()
    {
        var source = new FakeEventSource();
        using (var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 4, 16, _ => { }, source))
        {
            using var a = hub.Subscribe(Alice, Read);
            using var b = hub.Subscribe(Alice, Read);
            Assert.Equal(1, source.StartAttempts);
        }

        var broken = new FakeEventSource { ThrowOnStart = true };
        using var second = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 4, 16, _ => { }, broken);
        using var c = second.Subscribe(Alice, Read);
        using var d = second.Subscribe(Alice, Read);
        Assert.Equal(1, broken.StartAttempts);
    }

    [Fact]
    public async Task ASourceThatFailedWhileRunningIsNotStartedAgainByTheNextSubscriber()
    {
        var source = new FakeEventSource();
        var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.FromMilliseconds(20), 2, 16, _ => { }, source, TimeSpan.FromHours(1));
        var first = hub.Subscribe(Alice, Read);
        source.Fail();
        first.Dispose();
        Assert.True(await Eventually(() => source.Stops == 1));

        using var second = hub.Subscribe(Alice, Read);
        Assert.Equal(1, source.Starts);
        hub.Dispose();
    }

    public static TheoryData<Exception> StartFailures() => new()
    {
        new NotSupportedException("no"),
        new COMException("no"),
        new HyperWardException(ErrorCode.BackendFailure, "no"),
        new InvalidOperationException("no"),
    };

    [Theory]
    [MemberData(nameof(StartFailures))]
    public void EveryKindOfStartFailureLeavesPollingAsTheOnlySourceAndIsLoggedOnce(Exception failure)
    {
        var id = Guid.NewGuid();
        var state = VmState.Off;
        var source = new FakeEventSource { StartFailure = failure };
        var log = new List<string>();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [Vm(id, "a", state)]), TimeSpan.Zero, 2, 16, log.Add, source);
        using var sub = hub.Subscribe(Alice, Read);
        state = VmState.Running;
        hub.PollNow();
        Assert.Equal("state", (string?)Assert.Single(Drain(sub))["change"]);
        Assert.Single(log, l => l.Contains("event source failed") && l.Contains(failure.GetType().Name));
    }

    [Fact]
    public void ALongStartFailureMessageIsClippedInTheLog()
    {
        var source = new FakeEventSource { StartFailure = new InvalidOperationException(new string('x', 5000)) };
        var log = new List<string>();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 2, 16, log.Add, source);
        using var sub = hub.Subscribe(Alice, Read);
        Assert.InRange(Assert.Single(log).Length, 1, 600);
    }

    [Fact]
    public void ARepeatedFailureOfTheSourceIsSaidOnce()
    {
        var source = new FakeEventSource();
        var log = new List<string>();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 2, 16, log.Add, source);
        using var sub = hub.Subscribe(Alice, Read);
        source.Fail();
        source.Fail(new InvalidOperationException("again"));
        Assert.Single(log, l => l.Contains("event source failed"));
    }

    [Fact]
    public async Task ANeutralResyncOfZeroMeansTheDefaultNotAPollOnEveryTick()
    {
        var polls = 0;
        var source = new FakeEventSource();
        using var hub = new VmEventHub(
            ScriptedListBackend.Create(() => { Interlocked.Increment(ref polls); return []; }),
            TimeSpan.FromMilliseconds(20), 2, 16, _ => { }, source, TimeSpan.Zero);
        using var sub = hub.Subscribe(Alice, Read);
        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref polls));
    }

    [Fact]
    public async Task WithNoResyncGivenTheDefaultIsHalfAMinuteNotAFewMilliseconds()
    {
        var polls = 0;
        var source = new FakeEventSource();
        using var hub = new VmEventHub(
            ScriptedListBackend.Create(() => { Interlocked.Increment(ref polls); return []; }),
            TimeSpan.FromMilliseconds(20), 2, 16, _ => { }, source);
        using var sub = hub.Subscribe(Alice, Read);
        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref polls));
    }

    [Fact]
    public async Task SeveralSubscribersShareOneTimerLoopNotOneEach()
    {
        var polls = 0;
        using var hub = new VmEventHub(
            ScriptedListBackend.Create(() => { Interlocked.Increment(ref polls); return []; }),
            TimeSpan.FromMilliseconds(100), 4, 16, _ => { });
        var subs = Enumerable.Range(0, 4).Select(_ => hub.Subscribe(Alice, Read)).ToArray();
        await Task.Delay(1000);
        foreach (var sub in subs)
        {
            sub.Dispose();
        }

        // Four subscribe polls and about ten ticks of one loop; four loops would make it about forty-four.
        Assert.InRange(Volatile.Read(ref polls), 5, 25);
    }

    [Fact]
    public async Task TheSourceIsStartedAgainByTheNextSubscriberAfterTheLastOneLeft()
    {
        var source = new FakeEventSource();
        var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.FromMilliseconds(20), 2, 16, _ => { }, source, TimeSpan.FromHours(1));
        hub.Subscribe(Alice, Read).Dispose();
        Assert.True(await Eventually(() => source.Stops == 1));

        using var again = hub.Subscribe(Alice, Read);
        Assert.Equal(2, source.Starts);
        hub.Dispose();
    }

    [Fact]
    public async Task ASourceThatNeverStartedIsNotStoppedWhenTheLastSubscriberLeaves()
    {
        var source = new FakeEventSource { ThrowOnStart = true };
        var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.FromMilliseconds(20), 2, 16, _ => { }, source, TimeSpan.FromHours(1));
        hub.Subscribe(Alice, Read).Dispose();
        await Task.Delay(300);
        Assert.Equal(0, source.Stops);
        hub.Dispose();
        Assert.Equal(0, source.Stops);
    }

    [Fact]
    public void DisposingTheHubStopsAndDisposesItsSourceAndClosesTheSubscribers()
    {
        var source = new FakeEventSource();
        var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 2, 16, _ => { }, source);
        var sub = hub.Subscribe(Alice, Read);
        hub.Dispose();
        Assert.Equal(1, source.Stops);
        Assert.Equal(1, source.Disposes);
        Assert.Equal("shutdown", sub.Reason);
    }

    [Fact]
    public async Task ASourceWhoseStopThrowsIsLoggedAndTheHubGoesOn()
    {
        var source = new FakeEventSource { ThrowOnStop = true };
        var log = new List<string>();
        var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.FromMilliseconds(20), 2, 16, log.Add, source, TimeSpan.FromHours(1));
        hub.Subscribe(Alice, Read).Dispose();
        Assert.True(await Eventually(() => { lock (log) { return log.Any(l => l.Contains("event source stop failed")); } }));

        using var again = hub.Subscribe(Alice, Read);
        hub.Dispose(); // the second stop throws too, and Dispose still completes
        Assert.Equal(2, source.Stops);
    }

    [Fact]
    public async Task EventsFromManyThreadsAreAppliedOneAtATimeSoEachNewVmIsAddedExactlyOnce()
    {
        const int threads = 8;
        const int vms = 1500;
        var ids = Enumerable.Range(0, vms).Select(_ => Guid.NewGuid()).ToArray();
        var source = new FakeEventSource();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => []), TimeSpan.Zero, 2, threads * vms + 10, _ => { }, source);
        using var sub = hub.Subscribe(Alice, Read);
        using var barrier = new Barrier(threads);
        var workers = Enumerable.Range(0, threads).Select(_ => Task.Run(() =>
        {
            barrier.SignalAndWait();
            foreach (var id in ids)
            {
                source.Raise(new VmChange(id, Vm(id, "same")));
            }
        })).ToArray();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(60));

        var added = Drain(sub);
        Assert.Equal(vms, added.Count);
        Assert.Equal(vms, added.Select(e => (string?)e["vm"]).Distinct().Count());
    }
}

/// <summary>Fourth sweep: the client transport's pinned subscription.</summary>
[Collection(Sweep3Serial.Name)]
public sealed class Sweep4TransportTests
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
    public async Task ASubscribeThatIsAnsweredAfterDisposeFailsWithObjectDisposedAndLeavesNothingPinned()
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

        await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        Assert.True(await Eventually(() => broker.Closed == 1));
        var e = await Assert.ThrowsAsync<BrokerException>(() => transport.SendRawAsync("{}", default));
        Assert.Equal(ErrorCode.InvalidState, e.Code);
    }

    [Fact]
    public async Task ARepeatedMemberInAnEventLineIsABrokerExceptionNotAnArgumentException()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(
            FakeBroker.Ok().Concat(FakeBroker.Line("{\"event\":\"vm\",\"seq\":1,\"seq\":2}")).ToArray()));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        await transport.SendAsync(Subscribe, default);
        var e = await Assert.ThrowsAsync<BrokerException>(() => transport.ReadEventAsync(default));
        Assert.Equal(ErrorCode.Internal, e.Code);
        Assert.IsType<ArgumentException>(e.Cause, exactMatch: false);
    }

    [Fact]
    public async Task ARepeatedMemberInAReplyKeepsTheArgumentExceptionAsItsCause()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Line("{\"ok\":true,\"result\":{\"a\":1,\"a\":2}}")));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        var e = await Assert.ThrowsAsync<BrokerException>(() => transport.SendAsync(new JsonObject { ["op"] = "list_vms" }, default));
        Assert.Equal(ErrorCode.Internal, e.Code);
        Assert.IsType<ArgumentException>(e.Cause, exactMatch: false);
    }
}

/// <summary>Fourth sweep: a subscription whose reply never reached the client leaves an audit record and a line for the operator.</summary>
public sealed class Sweep4ServerTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private readonly string _dir = TestTemp.NewPath("hw-s4");

    public Sweep4ServerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_dir);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task AClientThatLeavesBeforeItsSubscribeReplyIsWrittenIsAuditedAsEndedOnceWithNoEvents()
    {
        var backend = System.Reflection.DispatchProxy.Create<IHyperVBackend, LastRoundReviewTests.GateProxy>();
        var gate = (LastRoundReviewTests.GateProxy)(object)backend;
        gate.Inner = new InMemoryBackend([new VmInfo(Guid.NewGuid(), "alpha", VmState.Off, 2, 512, 0)]);

        var logPath = Path.Combine(_dir, "audit.jsonl");
        using var auditLog = new AuditLog(logPath);
        var lines = new List<string>();
        var pipe = "hw-s4-" + Guid.NewGuid().ToString("N");
        var config = new BrokerConfig([(MySid, Policy.Parse("read", null))]) { MaxSubscriptionsPerCaller = 1, EventPollInterval = TimeSpan.Zero };
        var server = new BrokerServer(pipe, backend, config, audit: l => { lock (lines) { lines.Add(l); } }, auditLog: auditLog);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            gate.Armed = true;
            var client = new System.IO.Pipes.NamedPipeClientStream(".", pipe, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Identification);
            await client.ConnectAsync(5000);
            await client.WriteAsync(Encoding.UTF8.GetBytes("{\"op\":\"subscribe\"}\n"));
            await client.FlushAsync();
            Assert.True(gate.Entered.Wait(TimeSpan.FromSeconds(10)));
            client.Dispose();
            gate.Armed = false;
            gate.Release.Set();

            JsonObject[] Records()
            {
                using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return [.. new StreamReader(stream).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject())];
            }

            Assert.True(SpinWait.SpinUntil(() => server.Events.Count == 0, TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(() => File.Exists(logPath) && Records().Any(r => (string)r["phase"]! == "ended"), TimeSpan.FromSeconds(5)));
            await Task.Delay(300); // a second record, if one were wrongly written, would be here by now
            var ended = Records().Where(r => (string)r["phase"]! == "ended").ToArray();
            var record = Assert.Single(ended);
            Assert.Equal("subscribe", (string)record["op"]!);
            Assert.Equal("client", (string)record["reason"]!);
            Assert.Equal(0, (int)record["events"]!);
            Assert.Equal(MySid, (string)record["sid"]!);
            lock (lines)
            {
                Assert.Single(lines, l => l.Contains("subscribe: ended (client, reply not delivered)"));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAny(running, Task.Delay(3000));
            server.Events.Dispose();
        }
    }
}

/// <summary>Fourth sweep: the small pure logic added since the third (thumbnail null reply, import limit message, switch path matching).</summary>
public sealed class Sweep4LogicTests
{
    public class NullThumbnailBackend : DispatchProxy
    {
        internal IHyperVBackend Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IHyperVBackend.GetThumbnail))
            {
                return null;
            }

            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    [Fact]
    public void ABackendThatAnswersWithNothingAtAllIsABackendFailureNotANullReference()
    {
        var vm = new VmInfo(Guid.NewGuid(), "run", VmState.Running, 2, 1024, 5);
        var backend = DispatchProxy.Create<IHyperVBackend, NullThumbnailBackend>();
        ((NullThumbnailBackend)(object)backend).Inner = new InMemoryBackend([vm]);
        var e = Assert.Throws<HyperWardException>(() => ThumbnailOperations.Get(Policy.ReadOnly, backend, vm.Id, 4, 4));
        Assert.Equal(ErrorCode.BackendFailure, e.Code);
    }

    [Fact]
    public void AnUnreadableLimitIsNamedAsTheLimitNotAsTheStartupSize()
    {
        var planId = "6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77";
        var memory = Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", 512UL), ("DynamicMemoryEnabled", true), ("Limit", "lots"));
        var cpu = Row("Msvm_ProcessorSettingData", ("InstanceID", "p"), ("VirtualQuantity", 1UL));
        var e = Assert.Throws<HyperWardException>(() => ImportLogic.Interpret(planId, "vm", [memory, cpu], []));
        Assert.Contains("unreadable Limit", e.Message);

        var none = Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", 512UL), ("DynamicMemoryEnabled", true));
        var missing = Assert.Throws<HyperWardException>(() => ImportLogic.Interpret(planId, "vm", [none, cpu], []));
        Assert.Contains("no Limit", missing.Message);
    }

    [Fact]
    public void AnAdapterIdIsMatchedAsAWholeQuotedValueAtBothEndsAndAnEmptyIdMatchesNothing()
    {
        // The wanted adapter's id is the tail of another adapter's id: the port of the other is not a port of this one.
        var wanted = Row("Msvm_ExternalEthernetPort", ("Name", "A"), ("DeviceID", "0001"), ("SystemName", "H"));
        var other = Row("Msvm_ExternalEthernetPort", ("Name", "B"), ("DeviceID", "Microsoft:0001"), ("SystemName", "H"));
        var port = Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "p"), ("HostResource", new[] { SwitchLogic.ExternalPortPath(other) }));
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated("external", wanted, [port])).Code);
        SwitchLogic.RequireAdapterFree(wanted, [port]);

        // An adapter with an empty id is not named by a path that merely contains an empty quoted value.
        var blank = Row("Msvm_ExternalEthernetPort", ("Name", "C"), ("DeviceID", ""), ("SystemName", "H"));
        var emptyKey = Row(
            "Msvm_EthernetPortAllocationSettingData", ("InstanceID", "q"),
            ("HostResource", new[] { "\\\\.\\root\\virtualization\\v2:Msvm_ExternalEthernetPort.CreationClassName=\"x\",DeviceID=\"\",SystemName=\"H\"" }));
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated("external", blank, [emptyKey])).Code);
    }
}
