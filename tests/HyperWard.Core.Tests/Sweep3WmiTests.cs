using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;
using static HyperWard.Core.Tests.WmiStorageLogicTests;

namespace HyperWard.Core.Tests;

/// <summary>Third mutation sweep: import interpretation, switch creation logic and template pins (docs/mutation-sweep.md).</summary>
public sealed class Sweep3WmiTests
{
    private const string PlanId = "6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77";
    private const string DeviceId = "Microsoft:2B5F0A18-33EE-4C0B-8E9C-6A5B2D4F7A11\\8D0E";

    private static CimInstance Memory(object mb) => Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", mb));

    private static CimInstance Cpu(object n) => Row("Msvm_ProcessorSettingData", ("InstanceID", "p"), ("VirtualQuantity", n));

    private static CimInstance Adapter(string name, string deviceId = DeviceId) =>
        Row("Msvm_ExternalEthernetPort", ("Name", name), ("DeviceID", deviceId), ("SystemCreationClassName", "Msvm_ComputerSystem"), ("SystemName", "HOST1"));

    private static CimInstance PortTo(string? path, string id = "p") =>
        Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", id), ("HostResource", new string?[] { path }));

    [Fact]
    public void ASwitchTypeComesFromItsOwnPortsNotFromWhoIsConnectedToIt()
    {
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        const string host = "\\\\.\\root\\virtualization\\v2:Msvm_ComputerSystem.Name=\"x\"";
        const string nic = "\\\\.\\root\\virtualization\\v2:Msvm_ExternalEthernetPort.DeviceID=\"y\"";
        var vm = PortTo($"\\\\.\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.Name=\"{id}\"", $"Microsoft:{Guid.NewGuid()}\\{Guid.NewGuid()}\\C");
        CimInstance Own(string? path, Guid owner) => PortTo(path, $"Microsoft:{owner.ToString().ToUpperInvariant()}\\{Guid.NewGuid()}");
        string? Type(params CimInstance[] ports) => SwitchLogic.TypeOf(id, ports, [id, other]);

        Assert.Equal("private", Type());
        Assert.Equal("private", Type(vm, Own(host, other)));
        Assert.Equal("internal", Type(vm, Own(host, id)));
        Assert.Equal("external", Type(Own(nic, id)));
        Assert.Equal("external", Type(Own(host, id), Own(nic, id)));
        Assert.Null(Type(Own(null, id)));

        // An adapter port nobody can place might be this switch's, so it is not called private.
        Assert.Null(Type(Own(nic, Guid.NewGuid())));
    }

    [Fact]
    public void ADisabledConnectionIsNotReportedAsConnected()
    {
        var id = Guid.NewGuid();
        var path = $"\\\\HOST\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.CreationClassName=\"Msvm_VirtualEthernetSwitch\",Name=\"{id}\"";
        CimInstance Connection(ushort state) => Row("Msvm_EthernetPortAllocationSettingData", ("HostResource", new string?[] { path }), ("EnabledState", state));

        Assert.Equal(id, NetworkLogic.ConnectedSwitchOf(Connection(2)));
        Assert.Null(NetworkLogic.ConnectedSwitchOf(Connection(3)));
        Assert.Equal(id, NetworkLogic.SwitchIdOf(Connection(3)));
    }

    [Fact]
    public void TheLengthPrefixOnAThumbnailIsRemovedAndNothingElseIs()
    {
        // 2 by 1 pixels as Hyper-V sends it: the count of all eight bytes, then the pixels.
        byte[] prefixed = [0, 0, 0, 8, 1, 2, 3, 4];
        byte[] bare = [1, 2, 3, 4];
        byte[] wrongCount = [0, 0, 0, 9, 1, 2, 3, 4];

        Assert.Equal(bare, WmiBackend.PixelsOf(prefixed, 2, 1));
        Assert.Same(bare, WmiBackend.PixelsOf(bare, 2, 1));
        Assert.Same(wrongCount, WmiBackend.PixelsOf(wrongCount, 2, 1));
    }

    // ---- ImportLogic ----

    [Fact]
    public void MemoryFoundOnlyInASnapshotDoesNotMakeThePlanReported()
    {
        var plan = ImportLogic.Interpret(PlanId, "vm", [Cpu(2UL)], [Memory(1024UL)]);
        Assert.False(plan.Reported);
        Assert.Equal(1024, plan.MemoryMb);
        var other = ImportLogic.Interpret(PlanId, "vm", [Memory(1024UL)], [Cpu(2UL)]);
        Assert.False(other.Reported);
        Assert.True(ImportLogic.Interpret(PlanId, "vm", [Memory(1024UL), Cpu(2UL)], []).Reported);
    }

    [Fact]
    public void EmptyHostResourcesAreNeitherPathsNorConnections()
    {
        var disk = Row("Msvm_StorageAllocationSettingData", ("InstanceID", "d"), ("HostResource", new[] { "", @"C:\vm\a.vhdx" }));
        var nic = Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "n"), ("HostResource", new[] { "" }));
        var plan = ImportLogic.Interpret(PlanId, "vm", [Memory(512UL), Cpu(1UL), disk, nic], []);
        Assert.Equal([@"C:\vm\a.vhdx"], plan.StoragePaths);
        Assert.Empty(plan.SwitchIds!);
    }

    [Fact]
    public void ClassNamesAreComparedWithoutRegardToCaseAndTheSystemSettingsRowItselfIsSkipped()
    {
        var plan = ImportLogic.Interpret(PlanId, "vm", [Row("MSVM_MEMORYSETTINGDATA", ("VirtualQuantity", 256UL)), Row("msvm_processorsettingdata", ("VirtualQuantity", 3UL))], []);
        Assert.Equal((256L, 3, true), (plan.MemoryMb, plan.Processors, plan.Reported));

        var system = Row("Msvm_VirtualSystemSettingData", ("InstanceID", "s"), ("HostResource", new[] { @"C:\vm\x.vhdx" }), ("Connection", new[] { @"\\.\pipe\x" }));
        var withSystem = ImportLogic.Interpret(PlanId, "vm", [system, Memory(512UL), Cpu(1UL)], []);
        Assert.Empty(withSystem.StoragePaths);
    }

    [Fact]
    public void ARefusedClassIsRefusedWhateverItsCase()
    {
        foreach (var name in new[] { "msvm_pciexpresssettingdata", "MSVM_FIBRECHANNELPORT", "Msvm_gpuSetting" })
        {
            var ex = Assert.Throws<HyperWardException>(() => ImportLogic.Interpret(PlanId, "vm", [Memory(512UL), Cpu(1UL), Row(name, ("InstanceID", "x"))], []));
            Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        }
    }

    [Fact]
    public void ACountTooBigForAnIntegerIsSaturatedAndOneTooBigForALongIsUnreadable()
    {
        Assert.Equal(int.MaxValue, ImportLogic.Interpret(PlanId, "vm", [Memory(512UL), Cpu(5_000_000_000UL)], []).Processors);
        var ex = Assert.Throws<HyperWardException>(() => ImportLogic.Interpret(PlanId, "vm", [Memory(ulong.MaxValue), Cpu(1UL)], []));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
    }

    [Fact]
    public void ThePlanIdMustBeExactlyAGuidWithNothingBeforeOrAfterIt()
    {
        Assert.True(ImportLogic.IsPlanId(PlanId));
        Assert.True(ImportLogic.IsPlanId(PlanId.ToUpperInvariant()));
        Assert.False(ImportLogic.IsPlanId("x" + PlanId));
        Assert.False(ImportLogic.IsPlanId(PlanId + "x"));
        Assert.False(ImportLogic.IsPlanId(PlanId + "\n"));
        Assert.False(ImportLogic.IsPlanId(PlanId[..^1]));
        Assert.False(ImportLogic.IsPlanId("' OR Name LIKE '%"));
        Assert.False(ImportLogic.IsPlanId(null));
    }

    [Fact]
    public void ARealizeOrDiscardOfAPlanThisProcessNeverMadeIsNotFoundOrANoOp()
    {
        var backend = new WmiBackend();
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => backend.RealizeImport(PlanId)).Code);
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => backend.RealizeImport("not a plan")).Code);
        backend.DiscardImport(PlanId);
        backend.DiscardImport("not a plan");
    }

    [Fact]
    public void ThePlannedSystemIsTheOutputReferenceThenTheJobsThenTheOneNewName()
    {
        var other = "11111111-2222-3333-4444-555555555555";
        Assert.Equal(PlanId, WmiBackend.FirstPlanId(PlanId, other, [other]));
        Assert.Equal(other, WmiBackend.FirstPlanId("junk", other, [PlanId]));
        Assert.Equal(other, WmiBackend.FirstPlanId(null, other, []));
        Assert.Equal(PlanId, WmiBackend.FirstPlanId(null, null, [PlanId]));
        Assert.Equal(PlanId, WmiBackend.FirstPlanId(null, null, ["junk", PlanId]));
        Assert.Null(WmiBackend.FirstPlanId(null, null, [PlanId, other]));
        Assert.Null(WmiBackend.FirstPlanId(null, null, ["junk"]));
        Assert.Null(WmiBackend.FirstPlanId(null, null, []));
    }

    // ---- SwitchLogic ----

    [Fact]
    public void AClassIsReadOnlyWhenAColonAndADotFollowIt()
    {
        Assert.Equal(string.Empty, SwitchLogic.ClassOfPath("\\\\h\\root\\virtualization\\v2:Msvm_ComputerSystem"));
        Assert.Equal("Msvm_ComputerSystem", SwitchLogic.ClassOfPath("\\\\h\\root\\virtualization\\v2:Msvm_ComputerSystem.Name=\"x\""));
        Assert.Equal(string.Empty, SwitchLogic.ClassOfPath("\\\\h\\root\\virtualization\\v2:9Msvm.Name=\"x\""));
    }

    [Fact]
    public void ThePortKindIsReadWithoutRegardToCaseAndFromTheFirstHostResourceOnly()
    {
        Assert.Equal("internal", SwitchLogic.KindOfPort(PortTo("\\\\.\\root\\virtualization\\v2:msvm_computersystem.Name=\"x\"")));
        Assert.Equal("external", SwitchLogic.KindOfPort(PortTo("\\\\.\\root\\virtualization\\v2:MSVM_EXTERNALETHERNETPORT.DeviceID=\"x\"")));
        var two = Row(
            "Msvm_EthernetPortAllocationSettingData",
            ("HostResource", new string?[] { "\\\\.\\root\\virtualization\\v2:Msvm_ComputerSystem.Name=\"x\"", "\\\\.\\root\\virtualization\\v2:Msvm_ExternalEthernetPort.DeviceID=\"y\"" }));
        Assert.Equal("internal", SwitchLogic.KindOfPort(two));
        Assert.Equal("\\\\.\\root\\virtualization\\v2:Msvm_ComputerSystem.Name=\"x\"", SwitchLogic.HostResourceOf(two));
    }

    [Fact]
    public void PathsAreBuiltInTheV2NamespaceWithQuotesAndBackslashesEscaped()
    {
        var path = SwitchLogic.ExternalPortPath(Adapter("Ethernet", "dev\"ice\\1"));
        Assert.StartsWith("\\\\.\\root\\virtualization\\v2:Msvm_ExternalEthernetPort.", path, StringComparison.Ordinal);
        Assert.Contains("DeviceID=\"dev\\\"ice\\\\1\"", path, StringComparison.Ordinal);
        Assert.StartsWith("\\\\.\\root\\virtualization\\v2:Msvm_ComputerSystem.", SwitchLogic.HostPath(Row("Msvm_ComputerSystem", ("Name", "HOST1"))), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAdapterWithNoSystemClassNameDefaultsToTheHostClass()
    {
        var port = Row("Msvm_ExternalEthernetPort", ("Name", "E"), ("DeviceID", "d"), ("SystemName", "HOST1"));
        Assert.Contains("SystemCreationClassName=\"Msvm_ComputerSystem\"", SwitchLogic.ExternalPortPath(port), StringComparison.Ordinal);
    }

    [Fact]
    public void ABoundAdapterIsRecognisedByItsPathWithoutRegardToCaseAndAPortOfAnotherKindDoesNotBindIt()
    {
        var adapter = Adapter("Ethernet");
        var path = SwitchLogic.ExternalPortPath(adapter);
        var lowered = path.Replace(DeviceId.Replace("\\", "\\\\"), DeviceId.ToLowerInvariant().Replace("\\", "\\\\"), StringComparison.Ordinal);
        Assert.NotEqual(path, lowered);
        Assert.Equal(ErrorCode.InvalidState, Assert.Throws<HyperWardException>(() => SwitchLogic.RequireAdapterFree(adapter, [PortTo(lowered)])).Code);

        // A VM's connection to a switch whose own name happens to contain the device id is not a binding of the adapter.
        var vmPort = PortTo("\\\\.\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.Name=\"" + DeviceId + "\"");
        SwitchLogic.RequireAdapterFree(adapter, [vmPort]);
        // And an internal port is not one either.
        SwitchLogic.RequireAdapterFree(adapter, [PortTo("\\\\.\\root\\virtualization\\v2:Msvm_ComputerSystem.Name=\"" + DeviceId + "\"")]);
    }

    [Fact]
    public void AnAdapterNameIsMatchedWithoutRegardToCaseAndTheRefusalsKeepTheirCodes()
    {
        var one = Adapter("Ethernet 2");
        Assert.Same(one, SwitchLogic.FindAdapter([one, Adapter("Other")], "ETHERNET 2"));
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => SwitchLogic.FindAdapter([one], "nothing")).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => SwitchLogic.FindAdapter([one, Adapter("ethernet 2")], "Ethernet 2")).Code);
    }

    [Fact]
    public void TheReadBackOfEachSwitchTypeAcceptsExactlyTheShapeAskedFor()
    {
        var adapter = Adapter("Ethernet");
        var host = PortTo("\\\\.\\root\\virtualization\\v2:Msvm_ComputerSystem.Name=\"x\"");
        var external = PortTo(SwitchLogic.ExternalPortPath(adapter));

        SwitchLogic.VerifyCreated("private", null, []);
        SwitchLogic.VerifyCreated("internal", null, [host]);
        SwitchLogic.VerifyCreated("external", adapter, [external]);
        foreach (var bad in new Action[]
        {
            () => SwitchLogic.VerifyCreated("private", null, [host]),
            () => SwitchLogic.VerifyCreated("private", null, [host, host]),
            () => SwitchLogic.VerifyCreated("internal", null, []),
            () => SwitchLogic.VerifyCreated("internal", null, [host, host]),
            () => SwitchLogic.VerifyCreated("internal", null, [external]),
            () => SwitchLogic.VerifyCreated("external", adapter, []),
            () => SwitchLogic.VerifyCreated("external", adapter, [external, external]),
            () => SwitchLogic.VerifyCreated("external", adapter, [host]),
            () => SwitchLogic.VerifyCreated("external", adapter, [PortTo(SwitchLogic.ExternalPortPath(Adapter("Other", "Microsoft:OTHER\\1")))]),
            () => SwitchLogic.VerifyCreated("external", null, [external]),
            () => SwitchLogic.VerifyCreated("shared", null, []),
        })
        {
            Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(bad).Code);
        }

        // An adapter with no device id cannot be matched to any port.
        var nameless = Row("Msvm_ExternalEthernetPort", ("Name", "E"), ("SystemName", "H"));
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated("external", nameless, [external])).Code);
    }

    [Fact]
    public void ThePortXmlCarriesTheTypeSubtypeAndEscapedNames()
    {
        var xml = SwitchLogic.PortXml("a<b&\"c", "path<&>");
        Assert.Contains("<VALUE>33</VALUE>", xml, StringComparison.Ordinal);
        Assert.Contains("<VALUE>Microsoft:Hyper-V:Ethernet Connection</VALUE>", xml, StringComparison.Ordinal);
        Assert.Contains("<VALUE>a&lt;b&amp;&quot;c</VALUE>", xml, StringComparison.Ordinal);
        Assert.Contains("<VALUE>path&lt;&amp;&gt;</VALUE>", xml, StringComparison.Ordinal);
        Assert.Equal("Microsoft:Hyper-V:Ethernet Connection", SwitchLogic.PortSubType);
    }

    // ---- The pinned secure boot template ids ----

    [Fact]
    public void PinnedTemplatesAreParsedStrictly()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var both = SecureBootTemplateMap.Parse($" microsoft-windows = {a} ; microsoft-uefi-ca={b},");
        Assert.Equal(a, both["microsoft-windows"]);
        Assert.Equal(b, both["microsoft-uefi-ca"]);
        Assert.Equal(b, SecureBootTemplateMap.Parse($"microsoft-windows={a},microsoft-uefi-ca={b}")["microsoft-uefi-ca"]);
        Assert.Empty(SecureBootTemplateMap.Parse(" \t "));
        Assert.Empty(SecureBootTemplateMap.Parse(null));
        foreach (var bad in new[]
        {
            $"microsoft-windows={a};microsoft-windows={b}", $"unknown={a}", $"microsoft-windows={Guid.Empty}", "microsoft-windows=nope", "microsoft-windows",
            $"Microsoft-Windows={a}", $"microsoft-windows={a};=", $"microsoft-windows={a}={b}",
        })
        {
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => SecureBootTemplateMap.Parse(bad)).Code);
        }
    }

    [Fact]
    public void AnUnpinnedTemplateIsNotImplementedAndAMalformedPinOnlyBreaksAskingForOne()
    {
        var id = Guid.NewGuid();
        var map = new SecureBootTemplateMap($"microsoft-windows={id}");
        Assert.Equal(id, map.IdOf("microsoft-windows"));
        Assert.Equal(ErrorCode.NotImplemented, Assert.Throws<HyperWardException>(() => map.IdOf("microsoft-uefi-ca")).Code);
        Assert.Equal("microsoft-windows", map.WordOf(id.ToString()));
        Assert.Null(map.WordOf(Guid.NewGuid().ToString()));
        Assert.Null(map.WordOf("junk"));
        Assert.Null(map.WordOf(null));

        var broken = new SecureBootTemplateMap("nonsense");
        Assert.Null(broken.WordOf(id.ToString()));
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => broken.IdOf("microsoft-windows")).Code);
    }
}
