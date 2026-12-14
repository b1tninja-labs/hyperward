using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;
using static HyperWard.Core.Tests.WmiStorageLogicTests;

namespace HyperWard.Core.Tests;

/// <summary>
/// The same disk and adapter scenarios run against <see cref="InMemoryBackend"/> and against a model of the WMI backend: a store of
/// hand-made CIM rows that is changed the way Hyper-V would change it, with every decision taken by the extracted
/// <see cref="StorageLogic"/> and <see cref="NetworkLogic"/>. Each step reports its error code (or Ok); the two runs must agree step by
/// step and in what they list at the end. Where the two backends differ on purpose the difference is a named test below, not a scenario.
/// </summary>
public class WmiParityTests
{
    private static readonly Guid VmId = Guid.Parse("6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77");

    public interface IOps
    {
        Guid Switch(int index);

        string Attach(string path, string? controller = null, int? location = null);

        string DetachAt(string controller, int location);

        string DetachUnknown();

        string Power(PowerAction action);

        string AddNic(Guid? sw);

        string AddLegacyNic(Guid? sw);

        string ConnectNic(int nic, Guid? sw);

        string RemoveNic(int nic);

        string Snapshot();
    }

    private static string Code(Action a)
    {
        try
        {
            a();
            return "Ok";
        }
        catch (HyperWardException ex)
        {
            return ex.Code.ToString();
        }
    }

    private sealed class MemoryOps : IOps
    {
        private readonly InMemoryBackend _b;
        private readonly List<Guid> _switches = [];

        public MemoryOps(int generation, VmState state)
        {
            _b = new InMemoryBackend([new VmInfo(VmId, "vm", state, generation, 0, 0)]);
            _switches.Add(_b.CreateSwitch(new CreateSwitchRequest("s0")).Id);
            _switches.Add(_b.CreateSwitch(new CreateSwitchRequest("s1")).Id);
        }

        public Guid Switch(int index) => _switches[index];

        public string Attach(string path, string? controller, int? location) =>
            Code(() => _b.AttachDisk(VmId, new AttachDiskRequest(path, Controller: controller, Location: location)));

        public string DetachAt(string controller, int location) =>
            _b.ListDisks(VmId).SingleOrDefault(d => d.Controller == controller && d.Location == location) is { } disk
                ? Code(() => _b.DetachDisk(VmId, disk.Id!))
                : "NoDisk";

        public string DetachUnknown() => Code(() => _b.DetachDisk(VmId, "nope"));

        public string Power(PowerAction action) => Code(() => _b.SetPower(VmId, action));

        public string AddNic(Guid? sw) => Code(() => _b.AddNic(VmId, new AddNicRequest(SwitchId: sw)));

        public string AddLegacyNic(Guid? sw) => Code(() => _b.AddNic(VmId, new AddNicRequest(SwitchId: sw, AdapterKind: "legacy")));

        public string ConnectNic(int nic, Guid? sw) => Code(() => _b.ConnectNic(VmId, NicId(nic), sw));

        public string RemoveNic(int nic) => Code(() => _b.RemoveNic(VmId, NicId(nic)));

        private string NicId(int nic)
        {
            var nics = _b.ListNics(VmId);
            return nic < nics.Count ? nics[nic].Id : "no-such-nic";
        }

        public string Snapshot() =>
            string.Join(
                ";",
                _b.ListDisks(VmId).OrderBy(d => d.Controller).ThenBy(d => d.Location).Select(d => $"{d.Path}@{d.Controller}{d.Location}")
                    .Concat(_b.ListNics(VmId).Select((n, i) => $"nic{i}:{n.Kind}->{(n.SwitchId is { } s ? _switches.IndexOf(s).ToString() : "-")}")));
    }

    /// <summary>A VM whose rows live in lists and are changed the way Hyper-V changes them; every decision is the extracted logic's.</summary>
    private sealed class ModelOps : IOps
    {
        private readonly int _generation;
        private VmState _state;
        private readonly List<Guid> _switches = [Guid.NewGuid(), Guid.NewGuid()];
        private readonly List<CimInstance> _storage = [];
        private readonly List<CimInstance> _controllers = [];
        private readonly List<CimInstance> _ports = [];
        private readonly List<CimInstance> _conns = [];
        private int _serial;

        public ModelOps(int generation, VmState state)
        {
            _generation = generation;
            _state = state;
            if (generation == 1)
            {
                // A generation 1 VM has two IDE controllers; a generation 2 VM starts with no SCSI controller.
                _controllers.Add(Controller($"Microsoft:{VmId:D}\\ide0", 5, 0));
                _controllers.Add(Controller($"Microsoft:{VmId:D}\\ide1", 5, 1));
            }
        }

        public Guid Switch(int index) => _switches[index];

        private string NextId(string what) => $"Microsoft:{VmId:D}\\{what}{_serial++}";

        public string Attach(string path, string? controller, int? location) => Code(() =>
        {
            var request = new AttachDiskRequest(path, Controller: controller, Location: location);
            var plan = StorageLogic.PlanAttach(_state, _generation, request, StorageLogic.MapDisks(_storage, _controllers, VmId), _storage, _controllers);
            var host = plan.Controller;
            if (host is null)
            {
                host = Controller(NextId("scsi"), StorageLogic.ResourceTypeScsi, _controllers.Count(c => StorageLogic.ControllerName(c) == "scsi"));
                _controllers.Add(host);
            }

            var drive = Drive(NextId("drive"), (string)host["InstanceID"]!, plan.Location.ToString());
            _storage.Add(drive);
            _storage.Add(Disk(NextId("disk"), (string)drive["InstanceID"]!, [path]));
        });

        public string DetachAt(string controller, int location) =>
            StorageLogic.MapDisks(_storage, _controllers, VmId).SingleOrDefault(d => d.Controller == controller && d.Location == location) is { } disk
                ? Code(() => Detach(disk.Id!))
                : "NoDisk";

        public string DetachUnknown() => Code(() => Detach("nope"));

        private void Detach(string id)
        {
            var plan = StorageLogic.PlanDetach(_state, VmId, id, _storage, _controllers);
            _storage.Remove(plan.Disk);
            if (plan.Drive is not null)
            {
                _storage.Remove(plan.Drive);
            }
        }

        public string Power(PowerAction action) => Code(() =>
            _state = (action, _state) switch
            {
                (PowerAction.Start, VmState.Off or VmState.Saved) => VmState.Running,
                (PowerAction.TurnOff, VmState.Running or VmState.Paused) => VmState.Off,
                (PowerAction.Save, VmState.Running) => VmState.Saved,
                (PowerAction.Pause, VmState.Running) => VmState.Paused,
                _ => throw new HyperWardException(ErrorCode.InvalidState, "power"),
            });

        public string AddNic(Guid? sw) => AddKind(sw, "synthetic");

        public string AddLegacyNic(Guid? sw) => AddKind(sw, "legacy");

        private string AddKind(Guid? sw, string kind) => Code(() =>
        {
            NetworkLogic.PlanAdd(_state, sw, _switches.Contains, kind, _generation);
            var port = Row(NetworkLogic.PortClassOf(kind), ("InstanceID", NextId("nic")), ("ElementName", "Network Adapter"));
            _ports.Add(port);
            if (sw is { } id)
            {
                _conns.Add(MakeConnection(port, id));
            }
        });

        private static CimInstance MakeConnection(CimInstance port, Guid sw)
        {
            var portId = (string)port["InstanceID"]!;
            return MakeConnection(port.ClassName, portId, sw);
        }

        private static CimInstance MakeConnection(string portClass, string portId, Guid sw) =>
            Row(
                "Msvm_EthernetPortAllocationSettingData",
                ("InstanceID", portId + "\\conn"),
                ("Parent", PathOf(portClass, portId)),
                ("HostResource", new string?[] { $"\\\\.\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.CreationClassName=\"Msvm_VirtualEthernetSwitch\",Name=\"{sw:D}\"" }));

        public string ConnectNic(int nic, Guid? sw) => Code(() =>
        {
            var plan = NetworkLogic.PlanConnect(_state, VmId, NicId(nic), sw, _ports, _conns, _switches.Contains);
            if (plan.NoChange)
            {
                return;
            }

            if (plan.Connection is not null)
            {
                _conns.Remove(plan.Connection);
            }

            if (sw is { } id)
            {
                _conns.Add(MakeConnection(plan.Port, id));
            }
        });

        public string RemoveNic(int nic) => Code(() =>
        {
            var plan = NetworkLogic.PlanRemove(_state, VmId, NicId(nic), _ports, _conns);
            if (plan.Connection is not null)
            {
                _conns.Remove(plan.Connection);
            }

            _ports.Remove(plan.Port);
        });

        private string NicId(int nic) => nic < _ports.Count ? (string)_ports[nic]["InstanceID"]! : "no-such-nic";

        public string Snapshot() =>
            string.Join(
                ";",
                StorageLogic.MapDisks(_storage, _controllers, VmId).OrderBy(d => d.Controller).ThenBy(d => d.Location).Select(d => $"{d.Path}@{d.Controller}{d.Location}")
                    .Concat(NetworkLogic.MapNics(_ports, _conns, VmId).Select((n, i) => $"nic{i}:{n.Kind}->{(n.SwitchId is { } s ? _switches.IndexOf(s).ToString() : "-")}")));
    }

    public sealed record Scenario(string Name, int Generation, VmState State, Func<IOps, List<string>> Steps)
    {
        public override string ToString() => $"{Name} (gen {Generation}, {State})";
    }

    private static Func<IOps, List<string>> Script(params Func<IOps, string>[] steps) => o => [.. steps.Select(s => s(o))];

    private static IEnumerable<Scenario> Build()
    {
        Scenario S(string name, int gen, VmState state, params Func<IOps, string>[] steps) => new(name, gen, state, Script(steps));

        foreach (var gen in new[] { 1, 2 })
        {
            foreach (var state in new[] { VmState.Off, VmState.Running, VmState.Paused, VmState.Saved })
            {
                yield return S("attach, again, detach", gen, state,
                    o => o.Attach("a"), o => o.Attach("a"), o => o.Attach("b"),
                    o => o.DetachAt(gen == 1 ? "ide" : "scsi", 0), o => o.DetachUnknown(), o => o.Attach("a"));
                yield return S("nics", gen, state,
                    o => o.AddNic(null), o => o.AddNic(o.Switch(0)), o => o.AddNic(Guid.NewGuid()),
                    o => o.ConnectNic(0, o.Switch(1)), o => o.ConnectNic(0, o.Switch(1)), o => o.ConnectNic(1, null),
                    o => o.ConnectNic(1, Guid.NewGuid()), o => o.ConnectNic(7, null), o => o.RemoveNic(0), o => o.RemoveNic(9), o => o.RemoveNic(0));
                yield return S("legacy nics", gen, state,
                    o => o.AddLegacyNic(null), o => o.AddLegacyNic(o.Switch(0)), o => o.AddLegacyNic(Guid.NewGuid()), o => o.AddNic(null),
                    o => o.ConnectNic(0, o.Switch(1)), o => o.ConnectNic(1, null), o => o.ConnectNic(1, o.Switch(0)), o => o.RemoveNic(0), o => o.RemoveNic(0));
            }

            yield return S("explicit controller and slot", gen, VmState.Off,
                o => o.Attach("a", "scsi", 5), o => o.Attach("b", "scsi", 5), o => o.Attach("c", "scsi", 6),
                o => o.Attach("d", "scsi", 63));
            // A generation 2 VM has no IDE controller, and the WMI backend does not add one; the in-memory backend does not care.
            if (gen == 1)
            {
                yield return S("explicit ide slot", gen, VmState.Off,
                    o => o.Attach("a", "ide", 1), o => o.Attach("b", "ide", 1), o => o.Attach("c", "ide", 0));
            }

            yield return S("slot reuse after detach", gen, VmState.Off,
                o => o.Attach("a", "scsi"), o => o.Attach("b", "scsi"), o => o.Attach("c", "scsi"), o => o.DetachAt("scsi", 1),
                o => o.Attach("d", "scsi"), o => o.Attach("e", "scsi", 1));
            yield return S("detach needs Off", gen, VmState.Off,
                o => o.Attach("a"), o => o.Power(PowerAction.Start), o => o.DetachAt(gen == 1 ? "ide" : "scsi", 0), o => o.Attach("b"),
                o => o.Power(PowerAction.TurnOff), o => o.DetachAt(gen == 1 ? "ide" : "scsi", 0));
            yield return S("nic lifecycle across power states", gen, VmState.Off,
                o => o.AddNic(o.Switch(0)), o => o.Power(PowerAction.Start), o => o.ConnectNic(0, null), o => o.RemoveNic(0), o => o.AddNic(null),
                o => o.Power(PowerAction.TurnOff), o => o.ConnectNic(0, null), o => o.ConnectNic(0, o.Switch(1)), o => o.RemoveNic(0), o => o.RemoveNic(0));
            yield return S("legacy nic lifecycle across power states", gen, VmState.Off,
                o => o.AddLegacyNic(o.Switch(0)), o => o.Power(PowerAction.Start), o => o.AddLegacyNic(null), o => o.ConnectNic(0, null),
                o => o.Power(PowerAction.TurnOff), o => o.AddLegacyNic(null), o => o.ConnectNic(0, null), o => o.RemoveNic(0), o => o.RemoveNic(0));
            yield return S("nic checks run in order: nic, state, switch", gen, VmState.Running,
                o => o.ConnectNic(0, Guid.NewGuid()), o => o.RemoveNic(0), o => o.AddNic(Guid.NewGuid()));
        }
    }

    public static TheoryData<Scenario> Scenarios()
    {
        var data = new TheoryData<Scenario>();
        foreach (var s in Build())
        {
            data.Add(s);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void ModelOfTheWmiBackend_AgreesWithInMemoryBackend(Scenario scenario)
    {
        var memory = scenario.Steps(new MemoryOps(scenario.Generation, scenario.State));
        var model = scenario.Steps(new ModelOps(scenario.Generation, scenario.State));
        Assert.Equal(memory, model);
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void ModelOfTheWmiBackend_AgreesWithInMemoryBackend_OnWhatIsLeft(Scenario scenario)
    {
        var memoryOps = new MemoryOps(scenario.Generation, scenario.State);
        var modelOps = new ModelOps(scenario.Generation, scenario.State);
        scenario.Steps(memoryOps);
        scenario.Steps(modelOps);
        Assert.Equal(memoryOps.Snapshot(), modelOps.Snapshot());
    }

    [Fact]
    public void Scenarios_ActuallyExerciseBothOutcomes()
    {
        // Guards the table against drifting into scenarios where every step fails (or none does).
        var results = Build().SelectMany(s => s.Steps(new ModelOps(s.Generation, s.State))).Distinct().Order().ToList();
        Assert.Contains("Ok", results);
        Assert.Contains("InvalidState", results);
        Assert.Contains("NotFound", results);
    }

    // ---- Differences that are on purpose (the in-memory backend is the simpler one) ----

    [Fact]
    public void Difference_ReadOnlyAttach_InMemoryAllowsIt_WmiRefusesWithNotImplemented()
    {
        var memory = new InMemoryBackend([new VmInfo(VmId, "vm", VmState.Off, 2, 0, 0)]);
        Assert.True(memory.AttachDisk(VmId, new AttachDiskRequest("a", ReadOnly: true)).ReadOnly);
        Assert.Equal(
            ErrorCode.NotImplemented,
            Assert.Throws<HyperWardException>(() => StorageLogic.PlanAttach(VmState.Off, 2, new AttachDiskRequest("a", ReadOnly: true), [], [], [])).Code);
    }

    [Fact]
    public void Difference_UnknownControllerName_InMemoryAcceptsIt_WmiRefusesWithInvalidArgument()
    {
        var memory = new InMemoryBackend([new VmInfo(VmId, "vm", VmState.Off, 2, 0, 0)]);
        Assert.Equal("bogus", memory.AttachDisk(VmId, new AttachDiskRequest("a", Controller: "bogus")).Controller);
        Assert.Equal(
            ErrorCode.InvalidArgument,
            Assert.Throws<HyperWardException>(() => StorageLogic.PlanAttach(VmState.Off, 2, new AttachDiskRequest("a", Controller: "bogus"), [], [], [])).Code);
    }

    [Fact]
    public void Difference_AutomaticIdePlacement_InMemoryUsesOneControllerOf64_WmiFillsTwoSlotsThenTheNextController()
    {
        var memory = new InMemoryBackend([new VmInfo(VmId, "vm", VmState.Off, 1, 0, 0)]);
        memory.AttachDisk(VmId, new AttachDiskRequest("a"));
        memory.AttachDisk(VmId, new AttachDiskRequest("b"));
        Assert.Equal(2, memory.AttachDisk(VmId, new AttachDiskRequest("c")).Location);

        var ide0 = WmiStorageLogicTests.Controller("i0", 5, 0);
        var ide1 = WmiStorageLogicTests.Controller("i1", 5, 1);
        var storage = new[] { WmiStorageLogicTests.Drive("d0", "i0", "0"), WmiStorageLogicTests.Drive("d1", "i0", "1") };
        var plan = StorageLogic.PlanAttach(VmState.Off, 1, new AttachDiskRequest("c"), [], storage, [ide0, ide1]);
        Assert.Same(ide1, plan.Controller);
        Assert.Equal(0, plan.Location);
    }

    [Fact]
    public void Difference_IdeSlotCount_InMemoryAllowsSixtyFour_WmiTwoPerController()
    {
        var memory = new InMemoryBackend([new VmInfo(VmId, "vm", VmState.Off, 1, 0, 0)]);
        memory.AttachDisk(VmId, new AttachDiskRequest("a", Controller: "ide", Location: 40));
        Assert.Equal(
            ErrorCode.InvalidArgument,
            Assert.Throws<HyperWardException>(() => StorageLogic.PlanAttach(VmState.Off, 1, new AttachDiskRequest("a", Controller: "ide", Location: 40), [], [], [])).Code);
    }

    [Fact]
    public void Difference_SamePathOnAnotherVm_InMemoryRefusesGlobally_WmiOnlyPerVm()
    {
        var other = Guid.NewGuid();
        var memory = new InMemoryBackend([new VmInfo(VmId, "a", VmState.Off, 2, 0, 0), new VmInfo(other, "b", VmState.Off, 2, 0, 0)]);
        memory.AttachDisk(VmId, new AttachDiskRequest("shared"));
        Assert.Equal(ErrorCode.InvalidState, Assert.Throws<HyperWardException>(() => memory.AttachDisk(other, new AttachDiskRequest("shared"))).Code);

        // The WMI backend sees only this VM's settings, and leaves a path used by another VM to Hyper-V to refuse.
        var plan = StorageLogic.PlanAttach(VmState.Off, 2, new AttachDiskRequest("shared"), [], [], []);
        Assert.Equal("scsi", plan.Kind);
    }
}
