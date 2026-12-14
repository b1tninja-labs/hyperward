using System.Security;
using System.Text.RegularExpressions;
using HyperWard.Core;
using NativeCim;

namespace HyperWard.Wmi;

/// <summary>
/// The decisions the WMI backend makes when it creates an internal or an external virtual switch, on plain
/// <see cref="CimInstance"/> rows so they run without Hyper-V. External switches have not run on a host. The model comes from Microsoft's pages:
/// DefineSystem on Msvm_VirtualEthernetSwitchManagementService takes the switch's ports as embedded
/// Msvm_EthernetPortAllocationSettingData instances in ResourceSettings, and only the first element of a port's
/// HostResource is used ("Msvm_EthernetPortAllocationSettingData class", "DefineSystem method of the
/// Msvm_VirtualEthernetSwitchManagementService class"). Which host resource makes which type comes from Microsoft's
/// "Querying networking objects" sample: a port whose HostResource names an Msvm_ComputerSystem is the internal connection,
/// one that names an Msvm_ExternalEthernetPort is the external connection. The sample that creates those switches
/// (Windows-classic-samples, Hyper-V Networking, CreateSwitch.cs) builds an internal switch as one port to the host's
/// Msvm_ComputerSystem and an "external only" switch as one port to the named Msvm_ExternalEthernetPort, found by Name.
/// This backend creates exactly those two shapes. It does not create the shared (management OS) external switch, which is
/// two ports and a copied MAC address.
/// </summary>
public static class SwitchLogic
{
    /// <summary>The resource subtype this backend gives a switch port, the same as it gives a VM's connection setting.</summary>
    public const string PortSubType = "Microsoft:Hyper-V:Ethernet Connection";

    /// <summary>The class a port's HostResource names for the host (the internal connection).</summary>
    public const string HostClass = "Msvm_ComputerSystem";

    /// <summary>The class a port's HostResource names for a physical adapter (the external connection).</summary>
    public const string ExternalPortClass = "Msvm_ExternalEthernetPort";

    /// <summary>
    /// The class name of a WMI object path (<c>\\host\root\virtualization\v2:Class.Key="x"</c>), or an empty string for text
    /// that is not a path.
    /// </summary>
    public static string ClassOfPath(string? path)
    {
        var match = path is null ? null : Regex.Match(path, @"^[^:]*:([A-Za-z_][A-Za-z0-9_]*)\.");
        return match is { Success: true } ? match.Groups[1].Value : string.Empty;
    }

    /// <summary>The first element of a port setting's HostResource, the only one Hyper-V uses.</summary>
    public static string? HostResourceOf(CimInstance portSetting) => (portSetting["HostResource"] as string?[])?.FirstOrDefault();

    /// <summary>"internal" or "external" for a port setting whose HostResource names the host or a physical adapter, else null (a VM's connection, or an unconnected port).</summary>
    public static string? KindOfPort(CimInstance portSetting) => ClassOfPath(HostResourceOf(portSetting)) switch
    {
        var c when string.Equals(c, HostClass, StringComparison.OrdinalIgnoreCase) => "internal",
        var c when string.Equals(c, ExternalPortClass, StringComparison.OrdinalIgnoreCase) => "external",
        _ => null,
    };

    /// <summary>The path of the hosting computer system, built the way this backend builds the paths of VMs (CreationClassName and Name).</summary>
    public static string HostPath(CimInstance host) => ObjectPath(HostClass, ("CreationClassName", HostClass), ("Name", host["Name"] as string));

    /// <summary>
    /// The path of a physical adapter from its logical-device keys (CreationClassName, DeviceID, SystemCreationClassName,
    /// SystemName). Unverified: Microsoft's page marks InstanceID as the key of Msvm_ExternalEthernetPort, so if Hyper-V rejects
    /// this form the read-back below never sees the port and the creation is undone.
    /// </summary>
    public static string ExternalPortPath(CimInstance port) => ObjectPath(
        ExternalPortClass,
        ("CreationClassName", ExternalPortClass),
        ("DeviceID", port["DeviceID"] as string),
        ("SystemCreationClassName", port["SystemCreationClassName"] as string ?? HostClass),
        ("SystemName", port["SystemName"] as string));

    /// <summary>
    /// A switch's type from the port settings of the whole host: "external", "internal", "private", or null when it cannot be
    /// told. A switch's own ports are the ones whose InstanceID is <c>Microsoft:{switch id}\{port id}</c>; their HostResource
    /// names the host or a physical adapter, not the switch. A port that does name a switch there is a VM's connection and says
    /// nothing about the switch's type. Null is the safe answer (policy cannot allow an unknown type), so "private" is only
    /// given when every host or adapter port on the machine belongs to a known switch.
    /// </summary>
    public static string? TypeOf(Guid switchId, IReadOnlyCollection<CimInstance> portSettings, IReadOnlyCollection<Guid> switchIds)
    {
        var own = portSettings.Where(p => BelongsTo(p, switchId)).Select(KindOfPort).ToList();
        if (own.Contains("external"))
        {
            return "external";
        }

        if (own.Count > 0)
        {
            return own.Contains(null) ? null : "internal";
        }

        var unplaced = portSettings.Any(p => KindOfPort(p) is not null && !switchIds.Any(id => BelongsTo(p, id)));
        return unplaced ? null : "private";
    }

    private static bool BelongsTo(CimInstance portSetting, Guid switchId) =>
        (portSetting["InstanceID"] as string)?.StartsWith($"Microsoft:{switchId:D}\\", StringComparison.OrdinalIgnoreCase) == true;

    private static string ObjectPath(string className, params (string Key, string? Value)[] keys)
    {
        if (keys.Any(k => string.IsNullOrEmpty(k.Value)))
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"A {className} row is missing a key ({string.Join(", ", keys.Where(k => string.IsNullOrEmpty(k.Value)).Select(k => k.Key))}), so no path to it can be built.");
        }

        var text = string.Join(",", keys.Select(k => $"{k.Key}=\"{k.Value!.Replace("\\", "\\\\").Replace("\"", "\\\"")}\""));
        return $"\\\\.\\root\\virtualization\\v2:{className}.{text}";
    }

    /// <summary>
    /// The one physical adapter the request names, matched on Name as Microsoft's sample does, ignoring case. NotFound for none,
    /// and a refusal for more than one, because binding the wrong adapter is the failure this check exists to prevent.
    /// </summary>
    public static CimInstance FindAdapter(IEnumerable<CimInstance> adapters, string name)
    {
        var matches = adapters.Where(a => string.Equals(a["Name"] as string, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new HyperWardException(ErrorCode.NotFound, $"No physical adapter '{name}' on this host (an Msvm_ExternalEthernetPort with that Name)."),
            _ => throw new HyperWardException(ErrorCode.InvalidArgument, $"{matches.Count} physical adapters are named '{name}'; refusing to guess."),
        };
    }

    /// <summary>Refuses an adapter that an existing switch's port already names, because a physical adapter backs one external switch.</summary>
    public static void RequireAdapterFree(CimInstance adapter, IEnumerable<CimInstance> existingPortSettings)
    {
        var id = adapter["DeviceID"] as string;
        if (!string.IsNullOrEmpty(id) && existingPortSettings.Any(p => KindOfPort(p) == "external" && PathNames(HostResourceOf(p), id)))
        {
            throw new HyperWardException(ErrorCode.InvalidState, $"Physical adapter '{adapter["Name"]}' is already bound to a virtual switch.");
        }
    }

    /// <summary>
    /// Whether a host resource path names this device id; path escaping of backslashes is undone first. The id must be a whole quoted
    /// value: device ids are not promised to be one width, so an id that only begins another adapter's id is not that adapter.
    /// </summary>
    private static bool PathNames(string? path, string deviceId) =>
        deviceId.Length > 0 && path is not null && path.Replace("\\\\", "\\").Contains("\"" + deviceId + "\"", StringComparison.OrdinalIgnoreCase);

    /// <summary>One embedded Msvm_EthernetPortAllocationSettingData for DefineSystem's ResourceSettings: type 33, the port subtype, a name and the host resource.</summary>
    public static string PortXml(string elementName, string hostResourcePath) =>
        "<INSTANCE CLASSNAME=\"Msvm_EthernetPortAllocationSettingData\">"
        + "<PROPERTY NAME=\"ResourceType\" TYPE=\"uint16\"><VALUE>33</VALUE></PROPERTY>"
        + $"<PROPERTY NAME=\"ResourceSubType\" TYPE=\"string\"><VALUE>{SecurityElement.Escape(PortSubType)}</VALUE></PROPERTY>"
        + $"<PROPERTY NAME=\"ElementName\" TYPE=\"string\"><VALUE>{SecurityElement.Escape(elementName)}</VALUE></PROPERTY>"
        + $"<PROPERTY.ARRAY NAME=\"HostResource\" TYPE=\"string\"><VALUE.ARRAY><VALUE>{SecurityElement.Escape(hostResourcePath)}</VALUE></VALUE.ARRAY></PROPERTY.ARRAY>"
        + "</INSTANCE>";

    /// <summary>
    /// The read-back check after DefineSystem. <paramref name="added"/> are the port settings that were not there before the
    /// call and name the host or a physical adapter. Private: none. Internal: exactly one, naming the host. External: exactly
    /// one, naming this adapter. Anything else means Hyper-V made something other than what was asked, and the caller undoes it.
    /// </summary>
    public static void VerifyCreated(string type, CimInstance? adapter, IReadOnlyList<CimInstance> added)
    {
        var kinds = added.Select(KindOfPort).ToList();
        switch (type)
        {
            case "private" when added.Count == 0:
                return;
            case "internal" when kinds is ["internal"]:
                return;
            case "external" when kinds is ["external"] && adapter is not null && PathNames(HostResourceOf(added[0]), adapter["DeviceID"] as string ?? "\0"):
                return;
            default:
                throw new HyperWardException(
                    ErrorCode.BackendFailure,
                    $"Read-back of the new {type} switch found port connections [{string.Join(", ", kinds.Select(k => k ?? "none"))}] where the request needed "
                    + (type switch { "private" => "none", "internal" => "one to the host", _ => "one to the named adapter" }) + ".");
        }
    }
}
