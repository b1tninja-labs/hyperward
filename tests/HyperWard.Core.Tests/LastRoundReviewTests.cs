using System.IO.Pipes;
using System.Reflection;
using System.Text;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;
using static HyperWard.Core.Tests.WmiStorageLogicTests;

namespace HyperWard.Core.Tests;

/// <summary>
/// Tests written by an adversarial review of the switch, import, subscribe and thumbnail round. Each one failed before its fix.
/// </summary>
public sealed class LastRoundReviewTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private readonly List<IDisposable> _cleanup = [];

    public void Dispose()
    {
        foreach (var c in _cleanup)
        {
            c.Dispose();
        }
    }

    // ---- 1. A subscription whose reply never reached the client must not keep its slot ----------------------------------------

    /// <summary>Delegates to an in-memory backend, and holds <c>ListVms</c> open while armed, so a test can close the client mid-request.</summary>
    public class GateProxy : DispatchProxy
    {
        internal IHyperVBackend Inner { get; set; } = null!;

        internal volatile bool Armed;

        internal ManualResetEventSlim Entered { get; } = new(false);

        internal ManualResetEventSlim Release { get; } = new(false);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (Armed && targetMethod!.Name == nameof(IHyperVBackend.ListVms))
            {
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(10));
            }

            try
            {
                return targetMethod!.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    [Fact]
    public async Task AClientThatLeavesBeforeItsSubscribeReplyIsWrittenDoesNotLeakTheSlot()
    {
        var backend = DispatchProxy.Create<IHyperVBackend, GateProxy>();
        var gate = (GateProxy)(object)backend;
        gate.Inner = new InMemoryBackend([new VmInfo(Guid.NewGuid(), "alpha", VmState.Off, 2, 512, 0)]);

        var pipe = "hw-rev-" + Guid.NewGuid().ToString("N");
        var config = new BrokerConfig([(MySid, Policy.Parse("read", null))])
        {
            MaxSubscriptionsPerCaller = 1,
            EventPollInterval = TimeSpan.Zero,
        };
        var server = new BrokerServer(pipe, backend, config);
        _cleanup.Add(server.Events);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            gate.Armed = true;
            var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Identification);
            await client.ConnectAsync(5000);
            await client.WriteAsync(Encoding.UTF8.GetBytes("{\"op\":\"subscribe\"}\n"));
            await client.FlushAsync();

            // The broker is now inside the request, past the caller's identification and holding the subscription slot's lock.
            Assert.True(gate.Entered.Wait(TimeSpan.FromSeconds(10)), "the request never reached the backend");
            client.Dispose();
            gate.Armed = false;
            gate.Release.Set();

            Assert.True(
                SpinWait.SpinUntil(() => server.Events.CountFor(MySid) == 0, TimeSpan.FromSeconds(5)),
                "the subscription's slot is still taken although its connection is gone");
            Assert.Equal(0, server.Events.Count);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAny(running, Task.Delay(3000));
        }
    }

    // ---- 2. A path to a physical adapter is not a path to an allowed switch ---------------------------------------------------

    private static CimInstance Nic(string host) =>
        Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "n"), ("HostResource", new string?[] { host }));

    private static string AdapterPathNamingASwitch(Guid allowed) =>
        $"\\\\.\\root\\virtualization\\v2:Msvm_ExternalEthernetPort.CreationClassName=\"Msvm_VirtualEthernetSwitch.\",Name=\"{allowed:D}\"";

    [Fact]
    public void AnAdapterPathThatCarriesASwitchsWordsIsNotThatSwitch()
    {
        var allowed = Guid.NewGuid();
        Assert.Null(NetworkLogic.SwitchIdOf(Nic(AdapterPathNamingASwitch(allowed))));
        Assert.Null(NetworkLogic.SwitchIdOf(Nic($"x:Msvm_ExternalEthernetPort.DeviceID=\"1\":Msvm_VirtualEthernetSwitch.Name=\"{allowed:D}\"")));
        Assert.Null(NetworkLogic.SwitchIdOf(Nic($"Msvm_VirtualEthernetSwitch.Name=\"{allowed:D}\"trailing")));
    }

    [Fact]
    public void AnImportedAdapterOnSuchAPathIsRefusedNotCountedAsTheAllowedSwitch()
    {
        var allowed = Guid.NewGuid();
        var memory = Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", 512UL));
        var cpu = Row("Msvm_ProcessorSettingData", ("InstanceID", "p"), ("VirtualQuantity", 1UL));
        var e = Assert.Throws<HyperWardException>(() =>
            ImportLogic.Interpret("6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77", "vm", [memory, cpu, Nic(AdapterPathNamingASwitch(allowed))], []));
        Assert.Equal(ErrorCode.PolicyDenied, e.Code);
    }

    [Fact]
    public void TheRealSwitchPathsStillReadWithAndWithoutAHostPrefix()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, NetworkLogic.SwitchIdOf(Nic($"\\\\HOST\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.CreationClassName=\"Msvm_VirtualEthernetSwitch\",Name=\"{id:D}\"")));
        Assert.Equal(id, NetworkLogic.SwitchIdOf(Nic($"\\\\.\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.Name=\"{id:D}\",CreationClassName=\"Msvm_VirtualEthernetSwitch\"")));
        Assert.Equal(id, NetworkLogic.SwitchIdOf(Nic($"Msvm_VirtualEthernetSwitch.Name=\"{id:D}\"")));
    }

    // ---- 3. Dynamic memory is a way past the memory cap on import --------------------------------------------------------------

    private const string PlanId = "6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77";

    private static CimInstance Cpu() => Row("Msvm_ProcessorSettingData", ("InstanceID", "p"), ("VirtualQuantity", 1UL));

    [Fact]
    public void ADefinitionWithDynamicMemoryIsHeldToItsMaximumNotItsStartupSize()
    {
        var dynamic = Row(
            "Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", 512UL), ("DynamicMemoryEnabled", true), ("Limit", 1048576UL));
        var plan = ImportLogic.Interpret(PlanId, "vm", [dynamic, Cpu()], []);
        Assert.Equal(1048576, plan.MemoryMb);

        var policy = Policy.Parse("read,provision", null);
        var e = Assert.Throws<HyperWardException>(() => TransferOperations.CheckPlan(policy, new InMemoryBackend([]), plan, NoVhdInspector.Instance));
        Assert.Equal(ErrorCode.PolicyDenied, e.Code);
    }

    [Fact]
    public void AStaticVmsLimitIsNotCountedAndAnUnreadableFlagIsRefused()
    {
        var stat = Row(
            "Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", 512UL), ("DynamicMemoryEnabled", false), ("Limit", 1048576UL));
        Assert.Equal(512, ImportLogic.Interpret(PlanId, "vm", [stat, Cpu()], []).MemoryMb);

        var odd = Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", 512UL), ("DynamicMemoryEnabled", "yes"));
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => ImportLogic.Interpret(PlanId, "vm", [odd, Cpu()], [])).Code);

        var noLimit = Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", 512UL), ("DynamicMemoryEnabled", true));
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => ImportLogic.Interpret(PlanId, "vm", [noLimit, Cpu()], [])).Code);
    }

    // ---- 4. Two switch creations at once ---------------------------------------------------------------------------------------

    /// <summary>Counts how many <c>CreateSwitch</c> calls are inside the backend at once.</summary>
    public class OverlapProxy : DispatchProxy
    {
        internal IHyperVBackend Inner { get; set; } = null!;

        internal int Now;

        internal int Peak;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var creating = targetMethod!.Name == nameof(IHyperVBackend.CreateSwitch);
            if (creating)
            {
                var now = Interlocked.Increment(ref Now);
                int seen;
                while (now > (seen = Volatile.Read(ref Peak)) && Interlocked.CompareExchange(ref Peak, now, seen) != seen)
                {
                }

                Thread.Sleep(80);
            }

            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
            finally
            {
                if (creating)
                {
                    Interlocked.Decrement(ref Now);
                }
            }
        }
    }

    [Fact]
    public async Task TwoSwitchCreationsNeverRunInsideTheBackendAtTheSameTime()
    {
        var backend = DispatchProxy.Create<IHyperVBackend, OverlapProxy>();
        var proxy = (OverlapProxy)(object)backend;
        proxy.Inner = new InMemoryBackend([]);
        var policy = Policy.Parse("read,provision", null, switches: "private,internal");

        var tasks = Enumerable.Range(0, 4)
            .Select(i => Task.Run(() => NetworkOperations.CreateSwitch(policy, backend, new CreateSwitchRequest("sw" + i, "private"))))
            .ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(1, proxy.Peak);
    }

    // ---- 5. Merging two entries that both allow a TPM must not drop it ----------------------------------------------------------

    [Fact]
    public void MergingTwoPoliciesThatBothAllowATpmKeepsItAndOneThatDoesNotRemovesIt()
    {
        var yes = Policy.Parse("read,provision", null, "allow_tpm=1");
        var no = Policy.Parse("read,provision", null);
        Assert.True(PolicyMerge.Intersect(yes, yes).Limits.AllowTpm);
        Assert.False(PolicyMerge.Intersect(yes, no).Limits.AllowTpm);
        Assert.False(PolicyMerge.Intersect(no, yes).Limits.AllowTpm);
    }
}
