using System.Reflection;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// A backend that delegates to an <see cref="InMemoryBackend"/> and counts calls, optionally holding <c>SetPower</c> open for a
/// while, so a test can make two broker requests overlap inside the backend.
/// </summary>
public class CountingProxy : DispatchProxy
{
    internal IHyperVBackend Inner { get; set; } = null!;

    internal int SetPowerCalls;
    internal int ListVmsCalls;
    internal int SetPowerDelayMs;

    /// <summary>When set, the first <c>SetPower</c> signals it was entered and then blocks until <see cref="SetPowerRelease"/> is set (or 60 s pass).</summary>
    internal ManualResetEventSlim? SetPowerRelease;

    /// <summary>Set by the first <c>SetPower</c> that is blocked on <see cref="SetPowerRelease"/>.</summary>
    internal readonly ManualResetEventSlim SetPowerEntered = new();

    /// <summary>When set, every <c>SetPower</c> waits (up to 10 s) until this many are inside the backend at once, so overlap is observed, not timed.</summary>
    internal CountdownEvent? SetPowerRendezvous;

    private int _blocked;
    internal int SetPowerInFlight;
    internal int MaxSetPowerInFlight;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod!.Name)
        {
            case nameof(IHyperVBackend.SetPower):
                Interlocked.Increment(ref SetPowerCalls);
                var inFlight = Interlocked.Increment(ref SetPowerInFlight);
                int seen;
                while (inFlight > (seen = Volatile.Read(ref MaxSetPowerInFlight)) && Interlocked.CompareExchange(ref MaxSetPowerInFlight, inFlight, seen) != seen)
                {
                }

                try
                {
                    if (SetPowerDelayMs > 0)
                    {
                        Thread.Sleep(SetPowerDelayMs);
                    }

                    if (SetPowerRendezvous is { } rendezvous)
                    {
                        rendezvous.Signal();
                        rendezvous.Wait(TimeSpan.FromSeconds(10));
                    }

                    if (SetPowerRelease is { } release && Interlocked.CompareExchange(ref _blocked, 1, 0) == 0)
                    {
                        SetPowerEntered.Set();
                        release.Wait(TimeSpan.FromSeconds(60));
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref SetPowerInFlight);
                }

                break;
            case nameof(IHyperVBackend.ListVms):
                Interlocked.Increment(ref ListVmsCalls);
                break;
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

    internal static (IHyperVBackend Backend, CountingProxy Proxy) Wrap(IHyperVBackend inner)
    {
        var backend = Create<IHyperVBackend, CountingProxy>();
        var proxy = (CountingProxy)(object)backend;
        proxy.Inner = inner;
        return (backend, proxy);
    }
}

/// <summary>The <c>expect_state</c> precondition on state-changing VM operations (docs/gui-design.md, section 5).</summary>
public sealed class ExpectStateTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private static readonly Policy Everything = Policy.Parse("read,operate,provision,destructive", null);
    private readonly string _dir = TestTemp.NewPath("hw-expect");

    public ExpectStateTests() => Directory.CreateDirectory(_dir);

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

    private static BrokerServer.Caller Me(Policy? policy = null) => new("DOM\\me", [MySid], policy ?? Everything);

    private static (BrokerServer Server, InMemoryBackend Backend, Guid Vm) Rig(VmState state = VmState.Running, AuditLog? log = null)
    {
        var vm = Guid.NewGuid();
        var backend = new InMemoryBackend([new VmInfo(vm, "scratch", state, 2, 512, 10)]);
        return (new BrokerServer("unused", backend, new BrokerConfig([]), auditLog: log), backend, vm);
    }

    private static JsonObject Parse(string reply) => JsonNode.Parse(reply)!.AsObject();

    private static ErrorCode Code(string reply)
    {
        var node = Parse(reply);
        Assert.False((bool)node["ok"]!, reply);
        return (ErrorCode)(int)node["code"]!;
    }

    private static string Error(string reply) => (string)Parse(reply)["error"]!;

    private static string Power(Guid vm, string action, string? expect)
    {
        var request = new JsonObject { ["op"] = "vm_power", ["vm"] = vm.ToString(), ["action"] = action };
        if (expect is not null)
        {
            request["expect_state"] = expect;
        }

        return request.ToJsonString();
    }

    [Fact]
    public void AMatchingStateLetsTheOperationRun()
    {
        var (server, backend, vm) = Rig(VmState.Off);
        Assert.True((bool)Parse(server.Handle(Me(), Power(vm, "start", "Off")))["ok"]!);
        Assert.Equal(VmState.Running, backend.ListVms()[0].State);
    }

    [Fact]
    public void AMismatchIsInvalidStateNamesBothStatesAndChangesNothing()
    {
        var (server, backend, vm) = Rig(VmState.Off);
        var reply = server.Handle(Me(), Power(vm, "start", "Running"));
        Assert.Equal(ErrorCode.InvalidState, Code(reply));
        Assert.Contains("Running", Error(reply), StringComparison.Ordinal);
        Assert.Contains("Off", Error(reply), StringComparison.Ordinal);
        Assert.Contains("nothing was changed", Error(reply), StringComparison.Ordinal);
        Assert.Equal(VmState.Off, backend.ListVms()[0].State);
    }

    [Fact]
    public void WithoutTheFieldNothingChanges()
    {
        var (server, backend, vm) = Rig(VmState.Off);
        Assert.True((bool)Parse(server.Handle(Me(), $$"""{"op":"vm_power","vm":"{{vm}}","action":"start"}"""))["ok"]!);
        Assert.Equal(VmState.Running, backend.ListVms()[0].State);
    }

    [Fact]
    public void EveryOperationTheTableMarksRefusesAMismatchAndTouchesNothing()
    {
        // The table says which operations take the field; this makes each of them prove it. The request is only as complete as the
        // check needs: the state is checked right after the tier, before the rest of the request is read.
        var marked = OpCatalog.All.Where(o => o.ExpectState).ToArray();
        Assert.Equal(
            ["add_vm_dvd_drive", "add_vm_nic", "apply_checkpoint", "attach_vm_disk", "connect_vm_nic", "create_checkpoint", "delete_checkpoint", "delete_vm", "detach_vm_disk", "eject_vm_dvd", "export_vm", "insert_vm_dvd", "modify_vm", "remove_vm_dvd_drive", "remove_vm_nic", "vm_power"],
            marked.Select(o => o.Op).Order(StringComparer.Ordinal));
        foreach (var op in marked)
        {
            var (server, backend, vm) = Rig(VmState.Running);
            var request = new JsonObject
            {
                ["op"] = op.Op, ["vm"] = vm.ToString(), ["checkpoint"] = Guid.NewGuid().ToString(), ["action"] = "turn_off", ["expect_state"] = "Saved",
            };
            var reply = server.Handle(Me(), request.ToJsonString());
            Assert.True(Code(reply) == ErrorCode.InvalidState, op.Op + ": " + reply);
            Assert.Contains("expect_state", Error(reply), StringComparison.Ordinal);
            Assert.Equal(VmState.Running, backend.ListVms()[0].State);
            Assert.Empty(backend.ListCheckpoints(vm));
        }
    }

    [Fact]
    public void EveryOtherOperationRefusesTheFieldInsteadOfIgnoringIt()
    {
        var (server, _, _) = Rig();
        foreach (var op in OpCatalog.All.Where(o => !o.ExpectState))
        {
            var reply = server.Handle(Me(), $$"""{"op":"{{op.Op}}","expect_state":"Off"}""");
            Assert.True(Code(reply) == ErrorCode.InvalidArgument, op.Op + ": " + reply);
            Assert.Contains("does not take", Error(reply), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("\"running\"")]
    [InlineData("\"RUNNING\"")]
    [InlineData("\"Running \"")]
    [InlineData("\"Unknown\"")]
    [InlineData("\"\"")]
    [InlineData("\"Starting\"")]
    [InlineData("null")]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("[\"Running\"]")]
    [InlineData("{\"state\":\"Running\"}")]
    public void ADifferentSpellingOrTypeIsRefusedNotGuessed(string value)
    {
        var (server, backend, vm) = Rig(VmState.Running);
        var reply = server.Handle(Me(), $$"""{"op":"vm_power","vm":"{{vm}}","action":"turn_off","expect_state":{{value}}}""");
        Assert.Equal(ErrorCode.InvalidArgument, Code(reply));
        Assert.Contains("one of: Running, Off, Saved, Paused, Transitioning", Error(reply), StringComparison.Ordinal);
        Assert.Equal(VmState.Running, backend.ListVms()[0].State);
    }

    [Fact]
    public void AMemberRepeatedInTheRequestIsStillRefused()
    {
        var (server, _, vm) = Rig();
        Assert.Equal(ErrorCode.InvalidArgument, Code(server.Handle(Me(), $$"""{"op":"vm_power","vm":"{{vm}}","action":"turn_off","expect_state":"Running","expect_state":"Off"}""")));
    }

    [Fact]
    public void TheTierIsUnchangedAndAnUnauthorizedCallerLearnsNothingAboutTheState()
    {
        var (server, backend, vm) = Rig(VmState.Running);

        // No operate grant: refused for the tier, exactly as without the field, whatever the state.
        var noOperate = new Policy([Tier.Read]);
        Assert.Equal(ErrorCode.PolicyDenied, Code(server.Handle(Me(noOperate), Power(vm, "turn_off", "Running"))));
        Assert.Equal(ErrorCode.PolicyDenied, Code(server.Handle(Me(noOperate), Power(vm, "turn_off", "Off"))));

        // A VM scope that does not name this VM.
        var elsewhere = Policy.Parse("read,operate", Guid.NewGuid().ToString());
        Assert.Equal(ErrorCode.PolicyDenied, Code(server.Handle(Me(elsewhere), Power(vm, "turn_off", "Off"))));

        // Operate without read: the mismatch is refused, but the error does not say what state the VM is in.
        var operateOnly = new Policy([Tier.Operate]);
        var reply = server.Handle(Me(operateOnly), Power(vm, "turn_off", "Off"));
        Assert.Equal(ErrorCode.InvalidState, Code(reply));
        Assert.DoesNotContain("Running", Error(reply), StringComparison.Ordinal);
        Assert.Equal(VmState.Running, backend.ListVms()[0].State);
    }

    [Fact]
    public void AnUnknownVmIsNotFound()
    {
        var (server, _, _) = Rig();
        Assert.Equal(ErrorCode.NotFound, Code(server.Handle(Me(), Power(Guid.NewGuid(), "turn_off", "Running"))));
    }

    [Fact]
    public void AStaleViewIsRefusedWhenAnotherCallerMovedTheVm()
    {
        // The GUI drew the VM as Running; someone else shut it down first. Deleting it must not go ahead on the old picture.
        var (server, backend, vm) = Rig(VmState.Running);
        Assert.True((bool)Parse(server.Handle(Me(), Power(vm, "turn_off", null)))["ok"]!);
        var reply = server.Handle(Me(), $$"""{"op":"delete_vm","vm":"{{vm}}","name":"scratch","expect_state":"Running"}""");
        Assert.Equal(ErrorCode.InvalidState, Code(reply));
        Assert.Single(backend.ListVms());

        Assert.True((bool)Parse(server.Handle(Me(), $$"""{"op":"delete_vm","vm":"{{vm}}","name":"scratch","expect_state":"Off"}"""))["ok"]!);
        Assert.Empty(backend.ListVms());
    }

    [Fact]
    public async Task TwoCallersAcquiringTheSameVmAtOnceCannotBothPassTheCheck()
    {
        // Sixteen requests race to turn off a VM they all saw as Running, and the backend takes 40 ms to do it. Check-then-act without
        // the per-VM lock lets several through to the backend; with it exactly one gets there and the rest see Off.
        var vm = Guid.NewGuid();
        var inner = new InMemoryBackend([new VmInfo(vm, "scratch", VmState.Running, 2, 512, 10)]);
        var (backend, proxy) = CountingProxy.Wrap(inner);
        proxy.SetPowerDelayMs = 40;
        var server = new BrokerServer("unused", backend, new BrokerConfig([]));
        var gate = new ManualResetEventSlim();

        var replies = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            gate.Wait();
            return server.Handle(Me(), Power(vm, "turn_off", "Running"));
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(replies);

        var ok = results.Count(r => (bool)Parse(r)["ok"]!);
        Assert.Equal(1, ok);
        Assert.Equal(1, proxy.SetPowerCalls);
        Assert.All(results.Where(r => !(bool)Parse(r)["ok"]!), r => Assert.Equal(ErrorCode.InvalidState, Code(r)));
    }

    [Fact]
    public async Task RequestsForOtherVmsAreNotHeldBehindASlowOne()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        // The broker locks by one of 64 stripes, so two VMs on one stripe do wait for each other: pick two that are not.
        static uint Stripe(Guid id) => (uint)id.GetHashCode() % 64;
        while (Stripe(a) == Stripe(b))
        {
            b = Guid.NewGuid();
        }

        var inner = new InMemoryBackend([new VmInfo(a, "a", VmState.Running, 2, 512, 10), new VmInfo(b, "b", VmState.Running, 2, 512, 10)]);
        var (backend, proxy) = CountingProxy.Wrap(inner);
        using var release = new ManualResetEventSlim();
        proxy.SetPowerRelease = release;
        var server = new BrokerServer("unused", backend, new BrokerConfig([]));

        var slow = Task.Factory.StartNew(() => server.Handle(Me(), Power(a, "turn_off", "Running")), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(proxy.SetPowerEntered.Wait(TimeSpan.FromSeconds(30)), "the slow change never reached the backend");

        // A read is never held, and neither is a list or a change to another VM: the lock is only around changes to one VM. The slow
        // change is blocked in the backend until released below, so a held request would never finish; no stopwatch is needed.
        var list = Task.Factory.StartNew(() => server.Handle(Me(), """{"op":"list_vms"}"""), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var other = Task.Factory.StartNew(() => server.Handle(Me(), Power(b, "turn_off", "Running")), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var finished = Task.WhenAll(list, other);
        var done = await Task.WhenAny(finished, Task.Delay(TimeSpan.FromSeconds(30)));
        release.Set();
        Assert.True(done == finished, "a request was held behind a slow change to a different VM");
        Assert.True((bool)Parse(await list)["ok"]!);
        Assert.True((bool)Parse(await other)["ok"]!);
        Assert.True((bool)Parse(await slow)["ok"]!);
    }

    [Fact]
    public void ACapabilitiesReplyTellsWhichOperationsTakeTheField()
    {
        var (server, _, _) = Rig();
        var ops = Parse(server.Handle(Me(), """{"op":"capabilities"}"""))["result"]!["ops"]!.AsArray();
        foreach (var op in ops)
        {
            Assert.Equal(OpCatalog.Find((string)op!["op"]!)!.ExpectState, (bool)op["expect_state"]!);
        }

        Assert.True((bool)ops.Single(o => (string)o!["op"]! == "vm_power")!["expect_state"]!);
        Assert.False((bool)ops.Single(o => (string)o!["op"]! == "list_vms")!["expect_state"]!);
    }

    [Fact]
    public void AnApprovalCoversTheFieldSoAnOperatorApprovesTheRequestThatWillRun()
    {
        var plain = JsonNode.Parse("""{"op":"delete_vm","vm":"x","name":"n"}""")!.AsObject();
        var guarded = JsonNode.Parse("""{"op":"delete_vm","vm":"x","name":"n","expect_state":"Off"}""")!.AsObject();
        Assert.NotEqual(ApprovalStore.HashRequest(plain), ApprovalStore.HashRequest(guarded));
        Assert.Contains("expect_state='Off'", ApprovalSummary.Build("delete_vm", guarded, "n"), StringComparison.Ordinal);
    }

    [Fact]
    public void ARefusedPreconditionIsAnAuditedOutcomeAfterTheStartedRecord()
    {
        using var log = new AuditLog(Path.Combine(_dir, "audit.jsonl"));
        var (server, _, vm) = Rig(VmState.Off, log);
        Assert.Equal(ErrorCode.InvalidState, Code(server.Handle(Me(), Power(vm, "start", "Running"))));

        using var stream = new FileStream(log.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var records = new StreamReader(stream).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        Assert.Equal(["started", "outcome"], records.Select(r => (string)r["phase"]!));
        Assert.Equal((int)ErrorCode.InvalidState, (int)records[1]["code"]!);
    }
}
