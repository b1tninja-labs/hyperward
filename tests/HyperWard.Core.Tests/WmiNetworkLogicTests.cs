using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;
using static HyperWard.Core.Tests.WmiStorageLogicTests;

namespace HyperWard.Core.Tests;

/// <summary>The adapter logic of the WMI backend on hand-made Msvm_SyntheticEthernetPortSettingData and Msvm_EthernetPortAllocationSettingData rows.</summary>
public class WmiNetworkLogicTests
{
    private static readonly Guid VmId = Guid.Parse("6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77");
    private static readonly Guid Sw = Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb");
    private static readonly string P1 = $"Microsoft:{VmId:D}\\{Guid.Parse("11111111-1111-1111-1111-111111111111"):D}";
    private static readonly string P2 = $"Microsoft:{VmId:D}\\{Guid.Parse("22222222-2222-2222-2222-222222222222"):D}";

    private static CimInstance Port(string? id, string name = "Network Adapter", string? address = null) =>
        Row("Msvm_SyntheticEthernetPortSettingData", ("InstanceID", id), ("ElementName", name), ("Address", address));

    private static string SwitchPath(Guid id, string name = "Name") =>
        $"\\\\HOST\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.CreationClassName=\"Msvm_VirtualEthernetSwitch\",{name}=\"{id:D}\"";

    private static CimInstance Conn(string? parentPortId, params string?[]? host) =>
        Row(
            "Msvm_EthernetPortAllocationSettingData",
            ("InstanceID", "conn-" + parentPortId),
            ("Parent", parentPortId is null ? null : PathOf("Msvm_SyntheticEthernetPortSettingData", parentPortId)),
            ("HostResource", host));

    // ---- guest addresses ----

    [Fact]
    public void GuestConfigurationQuery_WalksTheSettingDataComponentFromThePort() =>
        Assert.Equal(
            $"ASSOCIATORS OF {{Msvm_SyntheticEthernetPortSettingData.InstanceID=\"{P1.Replace("\\", "\\\\")}\"}} "
            + "WHERE AssocClass = Msvm_SettingDataComponent ResultClass = Msvm_GuestNetworkAdapterConfiguration",
            NetworkLogic.GuestConfigurationQuery(Port(P1), P1));

    [Fact]
    public void ReportedAddresses_JoinsTheRowsAndSkipsWhatIsNotThere() =>
        Assert.Equal(
            ["10.0.0.1", "junk", "10.0.0.2"],
            NetworkLogic.ReportedAddresses(
            [
                Row("Msvm_GuestNetworkAdapterConfiguration", ("IPAddresses", new string?[] { "10.0.0.1", null, "junk" })),
                Row("Msvm_GuestNetworkAdapterConfiguration", ("IPAddresses", null)),
                Row("Msvm_GuestNetworkAdapterConfiguration"),
                Row("Msvm_GuestNetworkAdapterConfiguration", ("IPAddresses", new string?[] { "10.0.0.2" })),
            ]));

    // ---- SwitchIdOf ----

    [Fact]
    public void SwitchIdOf_ReadsTheNameKeyOfTheSwitchPath() =>
        Assert.Equal(Sw, NetworkLogic.SwitchIdOf(Conn(P1, SwitchPath(Sw))));

    [Fact]
    public void SwitchIdOf_IsCaseInsensitive_AndAcceptsUpperCaseHex() =>
        Assert.Equal(Sw, NetworkLogic.SwitchIdOf(Conn(P1, SwitchPath(Sw).ToUpperInvariant().Replace("MSVM_VIRTUALETHERNETSWITCH", "msvm_virtualethernetswitch"))));

    public static TheoryData<string?[]?> NoSwitchHosts => new()
    {
        null,
        new string?[0],
        new string?[] { null },
        new string?[] { "" },
        new string?[] { "\\.\root\virtualization\v2:Msvm_ExternalEthernetPort.DeviceID=\"Microsoft:abc\"" },
        new string?[] { "\\.\root\virtualization\v2:Msvm_VirtualEthernetSwitch.Name=\"not-a-guid\"" },
        new string?[] { "\\.\root\virtualization\v2:Msvm_VirtualEthernetSwitch.Name=\"aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb" },
    };

    [Theory]
    [MemberData(nameof(NoSwitchHosts))]
    public void SwitchIdOf_NoSwitch_IsNull(string?[]? host) =>
        Assert.Null(NetworkLogic.SwitchIdOf(Row("c", ("HostResource", host))));

    [Fact]
    public void SwitchIdOf_OnlyHostResourceZeroCounts() =>
        Assert.Null(NetworkLogic.SwitchIdOf(Conn(P1, "", SwitchPath(Sw))));

    [Fact]
    public void SwitchIdOf_MatchesOnTheNameKey_EvenIfAnotherKeyComesLast()
    {
        // The pattern is "[^\"]*Name=\"<guid>\"": it finds Name= wherever it sits after the class.
        var path = $"\\\\.\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.Name=\"{Sw:D}\",CreationClassName=\"Msvm_VirtualEthernetSwitch\"";
        Assert.Equal(Sw, NetworkLogic.SwitchIdOf(Conn(P1, path)));
    }

    [Fact]
    public void SwitchIdOf_BraceFormGuid_IsNotAMatch() =>
        Assert.Null(NetworkLogic.SwitchIdOf(Conn(P1, $"Msvm_VirtualEthernetSwitch.Name=\"{{{Sw:D}}}\"")));

    // ---- MapNics / MAC ----

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("00155D010203", "00155D010203")]
    [InlineData("00-15-5D-01-02-03", "00-15-5D-01-02-03")]
    [InlineData("00:15:5d:01:02:03", "00:15:5d:01:02:03")]
    public void MacOf_PassesThroughWhateverHyperVReports(string? address, string? expected) =>
        Assert.Equal(expected, NetworkLogic.MacOf(Port(P1, address: address)));

    [Fact]
    public void MacOf_NonStringAddress_IsNull() =>
        Assert.Null(NetworkLogic.MacOf(Row("p", ("Address", 12345UL))));

    [Fact]
    public void MapNics_JoinsPortsToTheirConnections()
    {
        var ports = new[] { Port(P1, "eth0", "00155D010203"), Port(P2, "eth1") };
        var conns = new[] { Conn(P2, SwitchPath(Sw)) };
        Assert.Equal(
            [
                new NicInfo(P1, VmId, "eth0", null, "00155D010203"),
                new NicInfo(P2, VmId, "eth1", Sw, null),
            ],
            NetworkLogic.MapNics(ports, conns, VmId));
    }

    [Fact]
    public void MapNics_PortWithoutInstanceId_IsSkipped_AndMissingNameIsEmpty()
    {
        var nameless = Row("Msvm_SyntheticEthernetPortSettingData", ("InstanceID", P1));
        var nics = NetworkLogic.MapNics([Port(null), nameless], [], VmId);
        Assert.Equal(new NicInfo(P1, VmId, "", null, null), Assert.Single(nics));
    }

    [Fact]
    public void MapNics_ConnectionToAHostAdapter_ListsTheNicAsUnconnected()
    {
        var conns = new[] { Conn(P1, "\\\\.\\root\\virtualization\\v2:Msvm_ExternalEthernetPort.DeviceID=\"x\"") };
        Assert.Null(Assert.Single(NetworkLogic.MapNics([Port(P1)], conns, VmId)).SwitchId);
    }

    [Fact]
    public void MapNics_ConnectionForAnotherPort_DoesNotApply() =>
        Assert.Null(Assert.Single(NetworkLogic.MapNics([Port(P1)], [Conn(P2, SwitchPath(Sw))], VmId)).SwitchId);

    [Fact]
    public void MapNics_FirstConnectionWins_WhenTwoNameTheSamePort()
    {
        var other = Guid.NewGuid();
        var nic = Assert.Single(NetworkLogic.MapNics([Port(P1)], [Conn(P1, SwitchPath(Sw)), Conn(P1, SwitchPath(other))], VmId));
        Assert.Equal(Sw, nic.SwitchId);
    }

    [Fact]
    public void ConnectionOf_MatchesParentIgnoringCase_AndUnescapesBackslashes() =>
        Assert.NotNull(NetworkLogic.ConnectionOf([Conn(P1.ToUpperInvariant(), SwitchPath(Sw))], P1.ToLowerInvariant()));

    // ---- plans ----

    private static readonly Func<Guid, bool> SwitchExists = id => id == Sw;

    private static ErrorCode Fails(Action a) => Assert.Throws<HyperWardException>(a).Code;

    [Fact]
    public void PlanAdd_RunningVm_IsInvalidState_BeforeTheSwitchIsLookedUp() =>
        Assert.Equal(ErrorCode.InvalidState, Fails(() => NetworkLogic.PlanAdd(VmState.Running, Guid.NewGuid(), SwitchExists)));

    [Fact]
    public void PlanAdd_UnknownSwitch_IsNotFound() =>
        Assert.Equal(ErrorCode.NotFound, Fails(() => NetworkLogic.PlanAdd(VmState.Off, Guid.NewGuid(), SwitchExists)));

    [Fact]
    public void PlanAdd_NoSwitch_DoesNotAskTheHost() =>
        NetworkLogic.PlanAdd(VmState.Off, null, _ => throw new InvalidOperationException("asked"));

    [Fact]
    public void PlanConnect_ChecksRunInOrder_PortThenStateThenSwitch()
    {
        var ports = new[] { Port(P1) };
        Assert.Equal(ErrorCode.NotFound, Fails(() => NetworkLogic.PlanConnect(VmState.Running, VmId, "ghost", Guid.NewGuid(), ports, [], SwitchExists)));
        Assert.Equal(ErrorCode.InvalidState, Fails(() => NetworkLogic.PlanConnect(VmState.Running, VmId, P1, Guid.NewGuid(), ports, [], SwitchExists)));
        Assert.Equal(ErrorCode.NotFound, Fails(() => NetworkLogic.PlanConnect(VmState.Off, VmId, P1, Guid.NewGuid(), ports, [], SwitchExists)));
    }

    [Fact]
    public void PlanConnect_NoChange_WhenAlreadyOnThatSwitch_OrAlreadyDisconnected()
    {
        var ports = new[] { Port(P1), Port(P2) };
        var conns = new[] { Conn(P1, SwitchPath(Sw)) };
        Assert.True(NetworkLogic.PlanConnect(VmState.Off, VmId, P1, Sw, ports, conns, SwitchExists).NoChange);
        Assert.True(NetworkLogic.PlanConnect(VmState.Off, VmId, P2, null, ports, conns, SwitchExists).NoChange);
    }

    [Fact]
    public void PlanConnect_Change_ReturnsTheExistingConnectionToReplace()
    {
        var conn = Conn(P1, SwitchPath(Guid.NewGuid()));
        var plan = NetworkLogic.PlanConnect(VmState.Off, VmId, P1, Sw, [Port(P1)], [conn], SwitchExists);
        Assert.False(plan.NoChange);
        Assert.Same(conn, plan.Connection);
    }

    [Fact]
    public void PlanConnect_ConnectionToAHostAdapter_CountsAsDisconnected_SoDisconnectIsANoOp() =>
        Assert.True(NetworkLogic.PlanConnect(VmState.Off, VmId, P1, null, [Port(P1)], [Conn(P1, "Msvm_ExternalEthernetPort.DeviceID=\"x\"")], SwitchExists).NoChange);

    [Fact]
    public void PlanRemove_ChecksRunInOrder_PortThenState()
    {
        Assert.Equal(ErrorCode.NotFound, Fails(() => NetworkLogic.PlanRemove(VmState.Running, VmId, "ghost", [Port(P1)], [])));
        Assert.Equal(ErrorCode.InvalidState, Fails(() => NetworkLogic.PlanRemove(VmState.Running, VmId, P1, [Port(P1)], [])));
    }

    [Fact]
    public void PlanRemove_ReturnsThePortAndItsConnection()
    {
        var conn = Conn(P1, SwitchPath(Sw));
        var plan = NetworkLogic.PlanRemove(VmState.Off, VmId, P1, [Port(P1)], [conn]);
        Assert.Equal(P1, plan.Port["InstanceID"]);
        Assert.Same(conn, plan.Connection);
    }

    // ---- Adapter kinds ----

    private static CimInstance LegacyPort(string id, string name = "Legacy Network Adapter") =>
        Row("Msvm_EmulatedEthernetPortSettingData", ("InstanceID", id), ("ElementName", name));

    [Fact]
    public void KindOf_IsTheClassOfThePortSetting()
    {
        Assert.Equal("legacy", NetworkLogic.KindOf(LegacyPort(P1)));
        Assert.Equal("legacy", NetworkLogic.KindOf(Row("msvm_emulatedethernetportsettingdata", ("InstanceID", P1))));
        Assert.Equal("synthetic", NetworkLogic.KindOf(Port(P1)));
        Assert.Equal("synthetic", NetworkLogic.KindOf(Row("Something_Else")));
    }

    [Fact]
    public void PortClassOf_NamesTheClassAddResourceSettingsIsGiven()
    {
        Assert.Equal("Msvm_EmulatedEthernetPortSettingData", NetworkLogic.PortClassOf("legacy"));
        Assert.Equal("Msvm_SyntheticEthernetPortSettingData", NetworkLogic.PortClassOf("synthetic"));
    }

    [Fact]
    public void MapNics_ShowsTheKind_AndAConnectedLegacyAdapterJoinsItsConnection()
    {
        var nics = NetworkLogic.MapNics([Port(P1, "eth0"), LegacyPort(P2)], [Conn(P2, SwitchPath(Sw))], VmId);
        Assert.Equal(
            [new NicInfo(P1, VmId, "eth0", null, null, "synthetic"), new NicInfo(P2, VmId, "Legacy Network Adapter", Sw, null, "legacy")],
            nics);
    }

    [Theory]
    [InlineData(1, "legacy", VmState.Off, null)]
    [InlineData(2, "legacy", VmState.Off, ErrorCode.InvalidArgument)]
    [InlineData(0, "legacy", VmState.Off, ErrorCode.InvalidArgument)]
    [InlineData(2, "legacy", VmState.Running, ErrorCode.InvalidArgument)]
    [InlineData(1, "legacy", VmState.Running, ErrorCode.InvalidState)]
    [InlineData(1, "synthetic", VmState.Off, null)]
    [InlineData(2, "synthetic", VmState.Off, null)]
    [InlineData(0, "synthetic", VmState.Off, null)]
    [InlineData(2, "synthetic", VmState.Running, ErrorCode.InvalidState)]
    public void PlanAdd_ChecksTheKindAgainstTheGenerationBeforeTheState(int generation, string kind, VmState state, ErrorCode? refused)
    {
        void Run() => NetworkLogic.PlanAdd(state, null, _ => true, kind, generation);
        if (refused is { } code)
        {
            Assert.Equal(code, Assert.Throws<HyperWardException>(Run).Code);
        }
        else
        {
            Run();
        }
    }

    [Fact]
    public void PlanAdd_ALegacyAdapterOnAMissingSwitch_IsNotFound() =>
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => NetworkLogic.PlanAdd(VmState.Off, Guid.NewGuid(), _ => false, "legacy", 1)).Code);

    [Fact]
    public void RequireKind_RefusesASettingOfTheOtherClass()
    {
        NetworkLogic.RequireKind(LegacyPort(P1), "legacy");
        NetworkLogic.RequireKind(Port(P1), "synthetic");
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => NetworkLogic.RequireKind(Port(P1), "legacy")).Code);
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => NetworkLogic.RequireKind(LegacyPort(P1), "synthetic")).Code);
    }

    [Fact]
    public void PlanConnectAndPlanRemove_FindALegacyPortLikeAnyOther()
    {
        var ports = new[] { LegacyPort(P1) };
        var plan = NetworkLogic.PlanConnect(VmState.Off, VmId, P1, Sw, ports, [], _ => true);
        Assert.Same(ports[0], plan.Port);
        Assert.False(plan.NoChange);
        var conn = Conn(P1, SwitchPath(Sw));
        Assert.Same(conn, NetworkLogic.PlanRemove(VmState.Off, VmId, P1, ports, [conn]).Connection);
        NetworkLogic.RequireConnectedTo([conn], P1, Sw);
    }

    // ---- Port features (read only) ----

    [Fact]
    public void FeatureQuery_WalksTheEthernetPortSettingDataComponentFromTheConnection()
    {
        var conn = Conn(P1, SwitchPath(Sw));
        Assert.Equal(
            $"ASSOCIATORS OF {{Msvm_EthernetPortAllocationSettingData.InstanceID=\"{P1.Replace("\\", "\\\\")}\"}} "
            + "WHERE AssocClass = Msvm_EthernetPortSettingDataComponent ResultClass = Msvm_EthernetSwitchPortSecuritySettingData",
            NetworkLogic.FeatureQuery(conn, P1, NetworkLogic.SecurityFeatureClass));
    }

    [Fact]
    public void MapPortFeatures_NoRowsIsTheDefaults() =>
        Assert.Equal(new PortFeatures(), NetworkLogic.MapPortFeatures([], []));

    [Fact]
    public void MapPortFeatures_ReadsTheSecurityFlagsAndTheVlanMode()
    {
        var security = Row("Msvm_EthernetSwitchPortSecuritySettingData", ("AllowMacSpoofing", true), ("EnableDhcpGuard", false), ("EnableRouterGuard", true));
        var access = Row("Msvm_EthernetSwitchPortVlanSettingData", ("OperationMode", (uint)1), ("AccessVlanId", (ushort)20), ("NativeVlanId", (ushort)7));
        Assert.Equal(new PortFeatures(true, false, true, "access", 20, null), NetworkLogic.MapPortFeatures([security], [access]));

        var trunk = Row("Msvm_EthernetSwitchPortVlanSettingData", ("OperationMode", (uint)2), ("AccessVlanId", (ushort)20), ("NativeVlanId", (ushort)7));
        Assert.Equal(new PortFeatures(false, false, false, "trunk", null, 7), NetworkLogic.MapPortFeatures([], [trunk]));
        Assert.Equal("private", NetworkLogic.MapPortFeatures([], [Row("Msvm_EthernetSwitchPortVlanSettingData", ("OperationMode", (uint)3))]).VlanMode);
        Assert.Equal("unknown", NetworkLogic.MapPortFeatures([], [Row("Msvm_EthernetSwitchPortVlanSettingData", ("OperationMode", (uint)9))]).VlanMode);
    }
}
