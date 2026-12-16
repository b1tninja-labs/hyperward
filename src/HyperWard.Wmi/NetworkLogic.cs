using System.Globalization;
using System.Text.RegularExpressions;
using HyperWard.Core;
using NativeCim;

namespace HyperWard.Wmi;

/// <summary>
/// The decisions the WMI backend makes about a VM's adapters, on plain <see cref="CimInstance"/> rows so they run without Hyper-V.
/// </summary>
public static class NetworkLogic
{
    /// <summary>The connection setting whose Parent is the port, or null.</summary>
    public static CimInstance? ConnectionOf(IEnumerable<CimInstance> connections, string portId) =>
        connections.FirstOrDefault(c => StorageLogic.SameId(StorageLogic.InstanceIdOf(c["Parent"] as string), portId));

    /// <summary>
    /// The switch a connection names in HostResource[0], or null for none (or for a host or physical adapter). A path lists its
    /// keys as CreationClassName then Name, so Name is not the first key: the pattern accepts any keys before it. (The pattern
    /// this replaced, <c>[^"]*Name=</c>, could not step over the quoted CreationClassName value, so it never matched a real path.)
    /// </summary>
    public static Guid? SwitchIdOf(CimInstance connection)
    {
        var path = (connection["HostResource"] as string?[])?.FirstOrDefault();
        var match = path is null ? null : SwitchPathPattern.Match(path);
        return match is { Success: true } && Guid.TryParse(match.Groups[1].Value, out var id) ? id : null;
    }

    /// <summary>
    /// The switch the adapter is actually on: <see cref="SwitchIdOf"/>, or null when the connection setting is disabled
    /// (EnabledState 3), which Hyper-V shows as not connected even though HostResource still names a switch.
    /// </summary>
    public static Guid? ConnectedSwitchOf(CimInstance connection) =>
        connection["EnabledState"] is { } state && Convert.ToInt32(state, CultureInfo.InvariantCulture) == 3 ? null : SwitchIdOf(connection);

    // The whole text must be a path to a switch: the class comes first (after an optional \\host\namespace: prefix) and every key is
    // a quoted value with no quote inside. Finding "Msvm_VirtualEthernetSwitch." and Name= anywhere in the text would also accept a path
    // to something else (a physical adapter) that only carries those words in a key value.
    private static readonly Regex SwitchPathPattern = new(
        "^(?:\\\\\\\\[^\\\\\":]+\\\\[A-Za-z0-9_\\\\]+:)?Msvm_VirtualEthernetSwitch\\.(?:[A-Za-z_][A-Za-z0-9_]*=\"[^\"]*\",)*Name=\"([0-9A-Fa-f-]{36})\"(?:,[A-Za-z_][A-Za-z0-9_]*=\"[^\"]*\")*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The class of an emulated (legacy) adapter's setting. Microsoft: "Represents the configured state of an emulated Ethernet adapter".</summary>
    public const string EmulatedPortClass = "Msvm_EmulatedEthernetPortSettingData";

    /// <summary>The class of an ordinary adapter's setting.</summary>
    public const string SyntheticPortClass = "Msvm_SyntheticEthernetPortSettingData";

    /// <summary>The kind of adapter a port setting is, from its class: the emulated class is legacy, anything else synthetic.</summary>
    public static string KindOf(CimInstance port) =>
        string.Equals(port.ClassName, EmulatedPortClass, StringComparison.OrdinalIgnoreCase) ? NicKinds.Legacy : NicKinds.Synthetic;

    /// <summary>The setting class AddResourceSettings is given for an adapter kind.</summary>
    public static string PortClassOf(string kind) => kind == NicKinds.Legacy ? EmulatedPortClass : SyntheticPortClass;

    /// <summary>A port's MAC address as Hyper-V reports it in Address (passed through unchanged), or null when empty.</summary>
    public static string? MacOf(CimInstance port) => port["Address"] is string { Length: > 0 } mac ? mac : null;

    /// <summary>
    /// The query for the guest's configuration of one adapter: Msvm_SettingDataComponent joins a synthetic or emulated port
    /// setting (GroupComponent) to an Msvm_GuestNetworkAdapterConfiguration (PartComponent). The InstanceID holds a backslash,
    /// which a key value in an object path escapes.
    /// </summary>
    public static string GuestConfigurationQuery(CimInstance port, string id) =>
        $"ASSOCIATORS OF {{{port.ClassName}.InstanceID=\"{id.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"}} "
        + "WHERE AssocClass = Msvm_SettingDataComponent ResultClass = Msvm_GuestNetworkAdapterConfiguration";

    /// <summary>The IPAddresses of the guest configuration rows, as the guest reported them: unfiltered (see <see cref="GuestAddresses"/>).</summary>
    public static List<string> ReportedAddresses(IEnumerable<CimInstance> configurations) =>
        [.. configurations.SelectMany(c => c["IPAddresses"] as string?[] ?? []).OfType<string>()];

    /// <summary>The class of a port's security feature setting (property names as recorded in docs/pxe-lab-topologies.md).</summary>
    public const string SecurityFeatureClass = "Msvm_EthernetSwitchPortSecuritySettingData";

    /// <summary>The class of a port's VLAN feature setting.</summary>
    public const string VlanFeatureClass = "Msvm_EthernetSwitchPortVlanSettingData";

    /// <summary>
    /// The query for one kind of feature setting of an adapter's connection setting (Msvm_EthernetPortAllocationSettingData):
    /// Msvm_EthernetPortSettingDataComponent joins it to the Msvm_EthernetSwitchPortFeatureSettingData classes (Microsoft's
    /// networking sample). Each concrete class is queried by name because nothing read says ResultClass includes subclasses.
    /// </summary>
    public static string FeatureQuery(CimInstance connection, string connectionId, string featureClass) =>
        $"ASSOCIATORS OF {{{connection.ClassName}.InstanceID=\"{connectionId.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"}} "
        + $"WHERE AssocClass = Msvm_EthernetPortSettingDataComponent ResultClass = {featureClass}";

    /// <summary>
    /// The port features from the security rows and VLAN rows found (none is the default). OperationMode: 1 Access, 2 Trunk,
    /// 3 Private, as recorded in docs/pxe-lab-topologies.md; any other value reads "unknown".
    /// </summary>
    public static PortFeatures MapPortFeatures(IReadOnlyList<CimInstance> security, IReadOnlyList<CimInstance> vlan)
    {
        var sec = security.FirstOrDefault();
        var v = vlan.FirstOrDefault();
        var mode = v is null ? PortFeatures.Untagged : ModeOf(v["OperationMode"]);
        return new PortFeatures(
            AsBool(sec?["AllowMacSpoofing"]),
            AsBool(sec?["EnableDhcpGuard"]),
            AsBool(sec?["EnableRouterGuard"]),
            mode,
            mode == "access" ? AsInt(v?["AccessVlanId"]) : null,
            mode == "trunk" ? AsInt(v?["NativeVlanId"]) : null);
    }

    private static string ModeOf(object? value) => AsInt(value) switch
    {
        1 => "access",
        2 => "trunk",
        3 => "private",
        _ => "unknown",
    };

    private static bool AsBool(object? value) => value is true;

    private static int? AsInt(object? value) => value switch
    {
        null => null,
        IConvertible c => Convert.ToInt32(c, CultureInfo.InvariantCulture),
        _ => null,
    };

    /// <summary>One adapter as listed.</summary>
    public static NicInfo MapNic(CimInstance port, string id, Guid vmId, IEnumerable<CimInstance> connections)
    {
        var connection = ConnectionOf(connections, id);
        return new NicInfo(
            id, vmId, port["ElementName"] as string ?? string.Empty, connection is null ? null : ConnectedSwitchOf(connection), MacOf(port), KindOf(port));
    }

    /// <summary>The VM's adapters; a port with no InstanceID is skipped.</summary>
    public static List<NicInfo> MapNics(IEnumerable<CimInstance> ports, IReadOnlyList<CimInstance> connections, Guid vmId)
    {
        var list = new List<NicInfo>();
        foreach (var port in ports)
        {
            if (port["InstanceID"] is string id)
            {
                list.Add(MapNic(port, id, vmId, connections));
            }
        }

        return list;
    }

    /// <summary>The port with this id, or NotFound.</summary>
    public static CimInstance RequirePort(IEnumerable<CimInstance> ports, Guid vmId, string nicId) =>
        ports.FirstOrDefault(p => StorageLogic.SameId(p["InstanceID"] as string, nicId))
        ?? throw new HyperWardException(ErrorCode.NotFound, $"VM {vmId} has no adapter {nicId}.");

    /// <summary>NotFound for a switch the host does not have.</summary>
    public static void RequireSwitchExists(bool exists, Guid switchId)
    {
        if (!exists)
        {
            throw new HyperWardException(ErrorCode.NotFound, $"No switch {switchId}. list_vswitches shows the switches that exist.");
        }
    }

    /// <summary>
    /// The checks AddNic makes before it changes anything, in order: the kind is allowed on this generation (legacy needs generation 1),
    /// the VM is Off, then a named switch exists. A caller that names no kind gets synthetic and no generation check.
    /// </summary>
    public static void PlanAdd(VmState state, Guid? switchId, Func<Guid, bool> switchExists, string kind = NicKinds.Synthetic, int generation = 0)
    {
        NicKinds.RequireSupported(kind, generation);
        StorageLogic.RequireOff(state, "Adapters are added only to");
        if (switchId is { } wanted)
        {
            RequireSwitchExists(switchExists(wanted), wanted);
        }
    }

    /// <summary>What a connect will do: the port, its current connection setting (or null) and whether nothing has to change.</summary>
    public sealed record ConnectPlan(CimInstance Port, CimInstance? Connection, bool NoChange);

    /// <summary>The checks ConnectNic makes, in order: the adapter exists, the VM is Off, the target switch exists; then whether it already points there.</summary>
    public static ConnectPlan PlanConnect(
        VmState state, Guid vmId, string nicId, Guid? switchId, IReadOnlyList<CimInstance> ports, IReadOnlyList<CimInstance> connections, Func<Guid, bool> switchExists)
    {
        var port = RequirePort(ports, vmId, nicId);
        StorageLogic.RequireOff(state, "Adapters are connected only on");
        if (switchId is { } target)
        {
            RequireSwitchExists(switchExists(target), target);
        }

        var connection = ConnectionOf(connections, nicId);
        var current = connection is null ? null : ConnectedSwitchOf(connection);
        return new ConnectPlan(port, connection, current == switchId);
    }

    /// <summary>
    /// The read-back after a connection setting was added: the port must now have exactly one connection setting, and its
    /// HostResource[0] must name the switch that was asked for. A path Hyper-V stored in a form that does not parse, or one that names
    /// another switch, is refused rather than reported as connected. The pages do not settle which key properties a switch path
    /// carries (Msvm_VirtualEthernetSwitch lists InstanceID as Key, the code writes CreationClassName and Name), so this check is
    /// what stops an adapter being reported as on a switch it is not on.
    /// </summary>
    public static void RequireConnectedTo(IEnumerable<CimInstance> connections, string portId, Guid switchId)
    {
        var mine = connections.Where(c => StorageLogic.SameId(StorageLogic.InstanceIdOf(c["Parent"] as string), portId)).ToList();
        var named = mine.Count == 1 ? ConnectedSwitchOf(mine[0]) : null;
        if (named != switchId)
        {
            throw new HyperWardException(
                ErrorCode.BackendFailure,
                $"Read-back after connecting adapter {portId} found {mine.Count} connection setting(s) and the switch they name is "
                + (named is { } n ? n.ToString("D") : "not readable") + $", where exactly one naming {switchId:D} was expected.");
        }
    }

    /// <summary>
    /// The read-back after an adapter was added: the new setting must be of the class that was asked for. A provider that answered
    /// a legacy request with a synthetic adapter (or the reverse) would otherwise be reported as the kind that was requested.
    /// </summary>
    public static void RequireKind(CimInstance port, string kind)
    {
        if (KindOf(port) != kind)
        {
            throw new HyperWardException(
                ErrorCode.BackendFailure,
                $"Read-back after adding a {kind} adapter found a {port.ClassName} setting ({KindOf(port)}), where {PortClassOf(kind)} was expected.");
        }
    }

    /// <summary>What a removal will remove: the port and its connection setting (or null).</summary>
    public sealed record RemovePlan(CimInstance Port, CimInstance? Connection);

    /// <summary>The checks RemoveNic makes, in order: the adapter exists, then the VM is Off.</summary>
    public static RemovePlan PlanRemove(VmState state, Guid vmId, string nicId, IReadOnlyList<CimInstance> ports, IReadOnlyList<CimInstance> connections)
    {
        var port = RequirePort(ports, vmId, nicId);
        StorageLogic.RequireOff(state, "Adapters are removed only from");
        return new RemovePlan(port, ConnectionOf(connections, nicId));
    }
}
