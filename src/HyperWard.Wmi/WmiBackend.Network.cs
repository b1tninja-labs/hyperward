using System.Security;
using HyperWard.Core;
using NativeCim;
using NativeCim.Interop;
using static HyperWard.Wmi.NetworkLogic;
using static HyperWard.Wmi.StorageLogic;

namespace HyperWard.Wmi;

/// <summary>
/// Virtual switches and adapters. Adapters and private and internal switches passed on a host (2026-12-12,
/// docs/real-host-verification.md); external switches and legacy adapters have not run. The account that
/// wrote it is not in Hyper-V Administrators. Listing, making and deleting a switch are written from Microsoft's class and
/// method pages. Listing, adding and first-time connecting an adapter follow Microsoft's "Adding a network adapter" and
/// "Connecting a VM network adapter to a switch" samples (docs/research/wmi-disks-and-adapters.md), but with the embedded
/// settings written by hand instead of cloned from the pool's default. Removing an adapter, and changing or removing its
/// connection (remove the connection setting, then add a new one), use RemoveResourceSettings, whose array of references is
/// sent with nativecim's AddReferenceArray (written, not run, like the rest). Switch type comes from the switch's own port
/// settings (see <see cref="SwitchLogic.TypeOf"/>). A legacy
/// (emulated) adapter, for a generation 1 VM, is added with Msvm_EmulatedEthernetPortSettingData and connected exactly like a
/// synthetic one; its ResourceSubType string was settled on a real host (see EmulatedPortSubType).
/// </summary>
public sealed partial class WmiBackend
{

    /// <inheritdoc />
    public IReadOnlyList<SwitchInfo> ListSwitches() => Run((app, session) =>
    {
        var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualEthernetSwitchManagementService");
        try
        {
            if (services.Count == 0)
            {
                throw new HyperWardException(
                    ErrorCode.AccessDenied,
                    "Msvm_VirtualEthernetSwitchManagementService is not visible. Run elevated or as a member of Hyper-V Administrators.");
            }

            var found = session.QueryInstances(Ns, "SELECT Name, ElementName FROM Msvm_VirtualEthernetSwitch");
            var ports = session.QueryInstances(Ns, "SELECT InstanceID, HostResource FROM Msvm_EthernetPortAllocationSettingData");
            var switches = new List<(Guid Id, string Name)>();
            foreach (var s in found)
            {
                if (Guid.TryParse(s["Name"] as string, out var id))
                {
                    switches.Add((id, s["ElementName"] as string ?? string.Empty));
                }
            }

            var ids = switches.Select(s => s.Id).ToList();
            return switches.Select(s => new SwitchInfo(s.Id, s.Name, SwitchLogic.TypeOf(s.Id, ports, ids))).ToList();
        }
        finally
        {
            foreach (var s in services)
            {
                s.Dispose();
            }
        }
    });

    /// <inheritdoc />
    public SwitchInfo CreateSwitch(CreateSwitchRequest request)
    {
        if (ListSwitches().Any(s => string.Equals(s.Name, request.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new HyperWardException(ErrorCode.AlreadyExists, $"A switch named '{request.Name}' already exists.");
        }

        return Run((app, session) =>
        {
            var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualEthernetSwitchManagementService");
            try
            {
                if (services.Count == 0)
                {
                    throw new HyperWardException(
                        ErrorCode.AccessDenied,
                        "Msvm_VirtualEthernetSwitchManagementService is not visible. Run elevated or as a member of Hyper-V Administrators.");
                }

                // A private switch is a switch with a name and no resource settings, so no host adapter is bound to it.
                // Unverified: that Hyper-V accepts DefineSystem with only ElementName. An internal or external switch also sends
                // one port setting (WmiBackend.Switches.cs) and is read back below.
                var plan = PlanSwitchPorts(session, request);
                var xml = $"<INSTANCE CLASSNAME=\"Msvm_VirtualEthernetSwitchSettingData\"><PROPERTY NAME=\"ElementName\" TYPE=\"string\"><VALUE>{SecurityElement.Escape(request.Name)}</VALUE></PROPERTY></INSTANCE>";
                using var parameters = app.NewParameterSet();
                parameters.AddString("SystemSettings", xml);
                if (plan.PortXml is not null)
                {
                    parameters.AddStringArray("ResourceSettings", [plan.PortXml]);
                }

                var namedBefore = SwitchIdsNamed(session, request.Name);
                try
                {
                    var output = session.Invoke(Ns, services[0], "DefineSystem", parameters);
                    var direct = (output["ResultingSystem"] as CimInstance)?["Name"] as string;
                    WaitForMethod(session, output, "create_vswitch", MethodFamily.Management);
                    if (!Guid.TryParse(direct, out var id))
                    {
                        var found = SwitchIdsNamed(session, request.Name).Except(namedBefore).ToList();
                        id = found.Count == 1
                            ? found[0]
                            : throw new HyperWardException(ErrorCode.BackendFailure, "The switch was defined but could not be found afterwards.");
                    }

                    VerifySwitchPorts(session, request, plan);
                    return new SwitchInfo(id, request.Name, request.Type);
                }
                catch (Exception defineFailure)
                {
                    // Remove only switches with this name that did not exist before, so another switch is never touched.
                    throw AfterCleanup(
                        defineFailure,
                        () =>
                        {
                            foreach (var stray in SwitchIdsNamed(session, request.Name).Except(namedBefore))
                            {
                                var doomed = session.QueryOwned(Ns, $"SELECT * FROM Msvm_VirtualEthernetSwitch WHERE Name = '{stray:D}'");
                                try
                                {
                                    foreach (var d in doomed)
                                    {
                                        using var destroy = app.NewParameterSet();
                                        destroy.AddReference("AffectedSystem", d);
                                        WaitForMethod(session, session.Invoke(Ns, services[0], "DestroySystem", destroy), "remove the new switch", MethodFamily.Management);
                                    }
                                }
                                finally
                                {
                                    foreach (var d in doomed)
                                    {
                                        d.Dispose();
                                    }
                                }
                            }
                        });
                }
            }
            finally
            {
                foreach (var s in services)
                {
                    s.Dispose();
                }
            }
        });
    }

    private static List<Guid> SwitchIdsNamed(MiSession session, string name) =>
        [.. session.QueryInstances(Ns, $"SELECT Name FROM Msvm_VirtualEthernetSwitch WHERE ElementName = '{WqlString(name)}'")
            .Select(i => Guid.TryParse(i["Name"] as string, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)];

    /// <inheritdoc />
    public void DeleteSwitch(Guid switchId) => Run((app, session) =>
    {
        var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualEthernetSwitchManagementService");
        var switches = session.QueryOwned(Ns, $"SELECT * FROM Msvm_VirtualEthernetSwitch WHERE Name = '{switchId:D}'");
        try
        {
            if (services.Count == 0)
            {
                throw new HyperWardException(
                    ErrorCode.AccessDenied,
                    "Msvm_VirtualEthernetSwitchManagementService is not visible. Run elevated or as a member of Hyper-V Administrators.");
            }

            if (switches.Count == 0)
            {
                throw new HyperWardException(ErrorCode.NotFound, $"No switch {switchId}. list_vswitches shows the switches that exist.");
            }

            // Unverified: what Hyper-V does to adapters still connected to the switch.
            using var parameters = app.NewParameterSet();
            parameters.AddReference("AffectedSystem", switches[0]);
            WaitForMethod(session, session.Invoke(Ns, services[0], "DestroySystem", parameters), "delete_vswitch", MethodFamily.Management);
            return 0;
        }
        finally
        {
            foreach (var s in services.Concat(switches))
            {
                s.Dispose();
            }
        }
    });

    private const string PortSubType = "Microsoft:Hyper-V:Synthetic Ethernet Port";

    // The emulated adapter's ResourceSubType. The documentation sources disagreed, and a real host settled it (last two comment lines): the Msvm_EmulatedEthernetPortSettingData page (Microsoft
    // Learn, read 2026-12-05) gives "Microsoft Emulated Ethernet Port" in its MOF and says the property "is always set to" it, while the
    // Msvm_SyntheticEthernetPortSettingData page, read the same day, uses the "Microsoft:Hyper-V:" form that this file already sends for
    // the synthetic adapter (an older copy of that page was reported to carry "Microsoft Synthetic Ethernet Port"). So this value is the
    // class page's own, and may be a stale string: if Hyper-V rejects it, the add fails with a BackendFailure and changes nothing, and
    // the first run on a host settled it (docs/wmi-desk-verification.md, add_vm_nic legacy rows).
    // Settled on a real host 2026-12-14 (verify-written-ops X13, run 8d31a730): hyperward sent "Microsoft Emulated Ethernet Port" and Hyper-V
    // refused it (code 32768, 0x80004005); Add-VMNetworkAdapter -IsLegacy made an adapter whose ResourceSubType is the string below.
    private const string EmulatedPortSubType = "Microsoft:Hyper-V:Emulated Ethernet Port";
    private const string ConnectionSubType = "Microsoft:Hyper-V:Ethernet Connection";

    // Msvm_ResourceAllocationSettingData.ResourceType: 10 Ethernet Adapter, 33 Ethernet connection.
    private const ushort ResourceTypeAdapter = 10;
    private const ushort ResourceTypeConnection = 33;

    /// <inheritdoc />
    public IReadOnlyList<NicInfo> ListNics(Guid vmId) => WithVm(vmId, (_, session, vm, _) =>
    {
        var ports = ReadPorts(session, vmId);
        var connections = RelatedSettings(session, vmId, "Msvm_EthernetPortAllocationSettingData");
        var nics = MapNics(ports, connections, vmId)
            .Select(n => n with { PortFeatures = ReadPortFeatures(session, ConnectionOf(connections, n.Id)) }).ToList();
        // Only a running guest has addresses worth reporting; what the host holds for a stopped one would be stale.
        return VmStateOf(vm) != VmState.Running
            ? nics
            : [.. nics.Select(n => n with { IpAddresses = ReadGuestAddresses(session, ports.First(p => p["InstanceID"] as string == n.Id), n.Id) })];
    });

    // Best effort, like the guest addresses: null (unreported) when the adapter has no connection setting or the host refuses the query.
    private static PortFeatures? ReadPortFeatures(MiSession session, CimInstance? connection)
    {
        if (connection?["InstanceID"] is not string id)
        {
            return null;
        }

        try
        {
            return MapPortFeatures(
                [.. session.QueryInstances(Ns, FeatureQuery(connection, id, SecurityFeatureClass))],
                [.. session.QueryInstances(Ns, FeatureQuery(connection, id, VlanFeatureClass))]);
        }
        catch (MiException)
        {
            return null;
        }
    }

    // Best effort: a failure here (no integration services, or a query this host refuses) must not take the adapter list away.
    private static IReadOnlyList<string> ReadGuestAddresses(MiSession session, CimInstance port, string id)
    {
        try
        {
            return GuestAddresses.Filter(ReportedAddresses(session.QueryInstances(Ns, GuestConfigurationQuery(port, id))));
        }
        catch (MiException)
        {
            return [];
        }
    }

    /// <summary>
    /// The VM's adapter settings: its synthetic ones (Msvm_SyntheticEthernetPortSettingData) and its legacy ones
    /// (Msvm_EmulatedEthernetPortSettingData), each kind queried by its own class because nothing read says an association's
    /// ResultClass includes subclasses. An adapter is connected when an Msvm_EthernetPortAllocationSettingData names it as Parent and
    /// its HostResource[0] is a path to a virtual switch.
    /// </summary>
    private static List<CimInstance> ReadPorts(MiSession session, Guid vmId) =>
    [
        .. RelatedSettings(session, vmId, PortClassOf(NicKinds.Synthetic)),
        .. RelatedSettings(session, vmId, PortClassOf(NicKinds.Legacy)),
    ];

    private static bool SwitchExists(MiSession session, Guid switchId) =>
        session.QueryInstances(Ns, $"SELECT Name FROM Msvm_VirtualEthernetSwitch WHERE Name = '{switchId:D}'").Count != 0;

    /// <summary>Connects a port by adding an Msvm_EthernetPortAllocationSettingData whose Parent is the port and whose HostResource is the switch.</summary>
    private static void AddConnection(MiApplication app, MiSession session, MiInstance service, MiInstance vssd, Guid vmId, CimInstance port, Guid switchId)
    {
        AddConnectionCall(app, session, service, vssd, port, switchId);
        NetworkLogic.RequireConnectedTo(
            RelatedSettings(session, vmId, "Msvm_EthernetPortAllocationSettingData"), port["InstanceID"] as string ?? string.Empty, switchId);
    }

    private static void AddConnectionCall(MiApplication app, MiSession session, MiInstance service, MiInstance vssd, CimInstance port, Guid switchId) =>
        AddResource(app, session, service, vssd, ResourceXml(
            "Msvm_EthernetPortAllocationSettingData",
            ("ResourceType", "uint16", ResourceTypeConnection.ToString()),
            ("ResourceSubType", "string", ConnectionSubType),
            ("Parent", "string", SettingPath(port)),
            // 2 is enabled. Left out, the setting is made disabled (3) and Hyper-V shows the adapter on no switch.
            ("EnabledState", "uint16", "2"),
            ("HostResource", "string[]", CimPath("Msvm_VirtualEthernetSwitch", $"CreationClassName=\"Msvm_VirtualEthernetSwitch\",Name=\"{switchId:D}\""))),
            "connect adapter");

    /// <inheritdoc />
    public NicInfo AddNic(Guid vmId, AddNicRequest request) => WithVm(vmId, (app, session, vm, service) =>
    {
        var kind = NicKinds.Normalize(request.AdapterKind);
        using var vssd = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
        var generation = VmMapper.ParseGeneration(vssd.Snapshot()["VirtualSystemSubType"] as string);
        PlanAdd(VmStateOf(vm), request.SwitchId, id => SwitchExists(session, id), kind, generation);
        var portClass = PortClassOf(kind);
        var before = SettingIds(session, vmId, portClass, _ => true);
        // The emulated class lists no VirtualSystemIdentifiers and no DeviceNamingEnabled (its page), so neither is sent for a legacy
        // adapter. StaticMacAddress is false for both unless a MAC address is asked for: the emulated page's MOF shows TRUE as the class
        // default, so it is sent explicitly. A requested address goes in Address (12 hex digits, no separators; the pages list Address as
        // string and say nothing of its format) with StaticMacAddress true. Unverified: that the provider accepts all of this on a
        // hand-written instance, and the format of Address; the read-back below says if it did not take.
        var mac = request.MacAddress is null ? null : MacAddresses.Normalize(request.MacAddress);
        var isStatic = mac is not null;
        var staticFlag = ("StaticMacAddress", "boolean", isStatic ? "true" : "false");
        (string, string, string)[] common =
        [
            ("ResourceType", "uint16", ResourceTypeAdapter.ToString()),
            ("ResourceSubType", "string", kind == NicKinds.Legacy ? EmulatedPortSubType : PortSubType),
            ("ElementName", "string", request.Name ?? (kind == NicKinds.Legacy ? "Legacy Network Adapter" : "Network Adapter")),
        ];
        var members = new List<(string, string, string)>(common);
        if (kind != NicKinds.Legacy)
        {
            members.Add(("VirtualSystemIdentifiers", "string[]", Guid.NewGuid().ToString("B").ToUpperInvariant()));
        }

        members.Add(staticFlag);
        if (mac is not null)
        {
            members.Add(("Address", "string", mac));
        }

        AddResource(app, session, service, vssd, ResourceXml(portClass, [.. members]), "add adapter");
        var port = NewSetting(session, vmId, portClass, _ => true, before);
        RequireKind(port, kind);

        if (request.SwitchId is { } switchId)
        {
            try
            {
                AddConnection(app, session, service, vssd, vmId, port, switchId);
            }
            catch (HyperWardException ex)
            {
                // Try to take the unconnected adapter out again; if that fails too, say so.
                try
                {
                    RemoveResources(app, session, service, [port], "remove the new adapter");
                }
                catch (HyperWardException)
                {
                    throw new HyperWardException(ex.Code, $"{ex.Message} The adapter itself was added and is not connected; it has to be removed by hand.");
                }

                throw;
            }
        }

        var assigned = port["Address"] as string;
        if (mac is not null && !string.Equals(assigned?.Replace(":", "").Replace("-", ""), mac, StringComparison.OrdinalIgnoreCase))
        {
            throw new HyperWardException(
                ErrorCode.BackendFailure,
                $"The adapter was added but its MAC address reads back as '{assigned}', not the requested {mac}. It has to be fixed or removed by hand.");
        }

        return new NicInfo(
            port["InstanceID"] as string ?? string.Empty, vmId, port["ElementName"] as string ?? string.Empty, request.SwitchId, string.IsNullOrEmpty(assigned) ? null : assigned, kind);
    });

    /// <inheritdoc />
    public void ConnectNic(Guid vmId, string nicId, Guid? switchId) => WithVm(vmId, (app, session, vm, service) =>
    {
        var (port, connection, noChange) = PlanConnect(
            VmStateOf(vm),
            vmId,
            nicId,
            switchId,
            ReadPorts(session, vmId),
            RelatedSettings(session, vmId, "Msvm_EthernetPortAllocationSettingData"),
            id => SwitchExists(session, id));
        if (noChange)
        {
            return 0;
        }

        // An adapter that already has a connection setting cannot be re-pointed with ModifyResourceSettings (Microsoft's page does
        // not list HostResource as writable), so the connection setting is removed and, for a new switch, a fresh one is added.
        // Unverified: the whole sequence. If the add fails, the adapter is left disconnected and the message says so.
        if (connection is not null)
        {
            RemoveResources(app, session, service, [connection], "disconnect adapter");
        }

        if (switchId is { } next)
        {
            using var vssd = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
            try
            {
                AddConnection(app, session, service, vssd, vmId, port, next);
            }
            catch (HyperWardException ex) when (connection is not null)
            {
                throw new HyperWardException(ex.Code, $"{ex.Message} The adapter's old connection was already removed; it is now not connected.");
            }
        }

        return 0;
    });

    /// <inheritdoc />
    public void RemoveNic(Guid vmId, string nicId) => WithVm<int>(vmId, (app, session, vm, service) =>
    {
        // The connection setting first, then the adapter: no page says whether removing the adapter also removes its connection.
        // Two calls, so the answer to that does not matter. Unverified: the whole sequence.
        var (port, connection) = PlanRemove(
            VmStateOf(vm),
            vmId,
            nicId,
            ReadPorts(session, vmId),
            RelatedSettings(session, vmId, "Msvm_EthernetPortAllocationSettingData"));
        if (connection is not null)
        {
            RemoveResources(app, session, service, [connection], "remove the adapter's connection");
        }

        try
        {
            RemoveResources(app, session, service, [port], "remove_nic");
        }
        catch (HyperWardException ex) when (connection is not null)
        {
            throw new HyperWardException(ex.Code, $"{ex.Message} The adapter's connection was already removed; it is now not connected.");
        }

        return 0;
    });
}
