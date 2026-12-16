using System.Text.Json.Serialization;

namespace HyperWard.Core;

/// <summary>Power state of a VM, as reported by Hyper-V.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<VmState>))]
public enum VmState
{
    /// <summary>The state could not be mapped.</summary>
    Unknown,
    /// <summary>The VM is running.</summary>
    Running,
    /// <summary>The VM is powered off.</summary>
    Off,
    /// <summary>The VM's memory state is saved to disk.</summary>
    Saved,
    /// <summary>The VM is paused.</summary>
    Paused,
    /// <summary>The VM is starting, stopping, saving or in another transition.</summary>
    Transitioning,
}

/// <summary>A summary of one VM, matching the columns in Hyper-V Manager's VM list.</summary>
/// <param name="Id">The VM's GUID. Policy checks always use this, never the name.</param>
/// <param name="Name">The VM's display name.</param>
/// <param name="State">Power state.</param>
/// <param name="Generation">VM generation (1 or 2).</param>
/// <param name="MemoryAssignedMb">Memory currently assigned, in megabytes.</param>
/// <param name="UptimeSeconds">Seconds since the VM last started, or 0 when off.</param>
public sealed record VmInfo(
    Guid Id,
    string Name,
    VmState State,
    int Generation,
    long MemoryAssignedMb,
    long UptimeSeconds);

/// <summary>
/// A request to create a VM. Unknown JSON fields are refused, because a field that is silently ignored
/// is a VM created without what the caller asked for.
/// </summary>
/// <param name="Name">The VM's display name: 1 to 100 characters, no control characters.</param>
/// <param name="Generation">1 or 2.</param>
/// <param name="MemoryMb">Startup memory in megabytes.</param>
/// <param name="ProcessorCount">Virtual processors.</param>
/// <param name="SecureBoot">Secure boot on or off; generation 2 only. Null leaves Hyper-V's default.</param>
/// <param name="SecureBootTemplate">A secure boot template word; generation 2 only. Null leaves Hyper-V's default.</param>
/// <param name="Tpm">True to give the VM a virtual TPM with a local key protector; generation 2 only, and only when the policy sets <c>allow_tpm</c>. Null or false leaves the VM without one.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateVmRequest(
    string Name,
    int Generation = 2,
    long MemoryMb = 2048,
    int ProcessorCount = 2,
    bool? SecureBoot = null,
    string? SecureBootTemplate = null,
    bool? Tpm = null);

/// <summary>A VM's settings, read back from the host.</summary>
/// <param name="Id">The VM's GUID.</param>
/// <param name="Name">The VM's display name.</param>
/// <param name="State">Power state.</param>
/// <param name="Generation">1 or 2.</param>
/// <param name="MemoryMb">Startup memory in megabytes.</param>
/// <param name="ProcessorCount">Virtual processors.</param>
/// <param name="SecureBoot">Secure boot, or null on generation 1 (which has none).</param>
/// <param name="SecureBootTemplate">The secure boot template word, or null when unknown or not applicable.</param>
/// <param name="Tpm">Whether the VM has a virtual TPM enabled, or null on generation 1 (which has none) or when the host did not say.</param>
/// <param name="EnhancedSessionTransport">"vmbus" or "hvsocket", or null if the host does not report it.</param>
/// <param name="NetworkBootProtocol">"ipv4" or "ipv6": the VM-wide preferred protocol for network boot (<c>NetworkBootPreferredProtocol</c>), or null on generation 1 or when the host did not say.</param>
/// <param name="BootOrder">Generation 1 only: the four device names of the BIOS <c>BootOrder</c> in order (floppy, cd, ide, pxe, scsi; a code Microsoft reserves is shown as <c>codeN</c>). Null on generation 2 (whose boot entries live in firmware NVRAM and are not read here) or when the host did not say.</param>
public sealed record VmSettings(
    Guid Id,
    string Name,
    VmState State,
    int Generation,
    long MemoryMb,
    int ProcessorCount,
    bool? SecureBoot,
    string? SecureBootTemplate,
    string? EnhancedSessionTransport,
    bool? Tpm = null,
    string? NetworkBootProtocol = null,
    IReadOnlyList<string>? BootOrder = null);

/// <summary>
/// A change to an existing VM. Only the fields given change. This is an allow-list: unknown JSON fields are refused, so
/// nothing that opens a debug channel, un-filters SCSI or changes what the host does at boot can be set through it.
/// </summary>
/// <param name="MemoryMb">Startup memory in megabytes. The VM must be off.</param>
/// <param name="Processors">Virtual processors. The VM must be off.</param>
/// <param name="SecureBoot">Secure boot on or off; generation 2 only. The VM must be off.</param>
/// <param name="SecureBootTemplate">A secure boot template word; generation 2 only. The VM must be off. The real backend needs the host's template ids pinned (<c>HYPERWARD_SECURE_BOOT_TEMPLATES</c>).</param>
/// <param name="EnhancedSessionTransport">"vmbus" or "hvsocket". Whether it can change while the VM runs is unverified.</param>
/// <param name="Tpm">True to enable a virtual TPM with a local key protector; generation 2 only, the VM must be off, and the policy must set <c>allow_tpm</c>. False is refused: turning a TPM off strands whatever the guest sealed to it.</param>
/// <param name="NetworkBootProtocol">"ipv4" or "ipv6"; generation 2 only (Microsoft's generation page gives IPv4 and IPv6 network boot to generation 2 and says nothing of it for generation 1, where PXE is IPv4). The VM must be off (a hyperward rule: no page states when it may change).</param>
/// <param name="BootOrder">Generation 1 only: the devices to boot from first, from floppy, cd, ide, pxe (or its alias network) and scsi, at most four and none twice. The devices not named keep their current relative order after the named ones, so the host is always given the four unique values Microsoft requires. The VM must be off. A generation 2 request is refused with NOT_IMPLEMENTED: how <c>BootSourceOrder</c> is written is not confirmed.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record VmPatch(
    long? MemoryMb = null,
    int? Processors = null,
    bool? SecureBoot = null,
    string? SecureBootTemplate = null,
    string? EnhancedSessionTransport = null,
    bool? Tpm = null,
    string? NetworkBootProtocol = null,
    IReadOnlyList<string>? BootOrder = null);

/// <summary>The host's settings that hyperward reads.</summary>
/// <param name="EnhancedSessionMode">Whether the host permits enhanced sessions.</param>
/// <param name="DefaultVhdPath">Where Hyper-V puts new virtual disks by default, or null if the host did not say. Not writable here.</param>
public sealed record HostSettings(bool EnhancedSessionMode, string? DefaultVhdPath);

/// <summary>A change to the host. Only enhanced session mode can be changed here; the default paths cannot, because moving them would sidestep the path policy.</summary>
/// <param name="EnhancedSessionMode">Permit or forbid enhanced sessions on this host.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HostPatch(bool? EnhancedSessionMode = null);

/// <summary>Exports a powered-off or saved VM to a new directory. Unknown JSON fields are refused.</summary>
/// <param name="Directory">Where to export to: inside the policy's directories and not yet existing.</param>
/// <param name="CopyStorage">Copy the VM's disks into the export. When false only the definition is written.</param>
/// <param name="IncludeCheckpoints">Include the VM's checkpoints. Off by default: they enlarge the export and carry old state.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExportRequest(string Directory, bool CopyStorage = true, bool IncludeCheckpoints = false);

/// <summary>What an export wrote.</summary>
/// <param name="VmId">The exported VM.</param>
/// <param name="Directory">The directory the export was written to.</param>
/// <param name="CopiedStorage">Whether the VM's disks were copied into it.</param>
/// <param name="IncludedCheckpoints">Whether the VM's checkpoints were included.</param>
/// <param name="DefinitionPath">
/// The definition file written under <see cref="Directory"/>, which <see cref="ImportRequest.DefinitionPath"/> takes. Null when it
/// could not be told for certain which file that is; it is never a guess.
/// </param>
public sealed record ExportInfo(Guid VmId, string Directory, bool CopiedStorage, bool IncludedCheckpoints, string? DefinitionPath = null);

/// <summary>
/// Imports a VM from an exported definition. There is no option to keep the old identity: an imported VM always gets a new
/// id, so it can never land inside a VM scope that names the old one. Unknown JSON fields are refused.
/// </summary>
/// <param name="DefinitionPath">The .vmcx, .xml or .exp definition file, inside the policy's directories.</param>
/// <param name="SnapshotFolder">Where the export's checkpoint files are, inside the policy's directories, or null.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ImportRequest(string DefinitionPath, string? SnapshotFolder = null);

/// <summary>A planned VM made from a definition but not yet real. It is either realized or discarded, never left.</summary>
/// <param name="PlanId">An opaque handle the backend understands.</param>
/// <param name="Name">The VM's name in the definition.</param>
/// <param name="StoragePaths">Every file path the definition would attach, which the caller checks against the path policy.</param>
/// <param name="MemoryMb">The memory the definition asks for, checked against the policy's cap; null if the backend cannot tell.</param>
/// <param name="Processors">The processors the definition asks for, checked against the cap; null if the backend cannot tell.</param>
/// <param name="SwitchIds">Every switch the definition would connect an adapter to, checked against the switch policy; null if the backend cannot tell.</param>
/// <param name="HasTpm">True when the definition carries a virtual TPM (a key protector); the policy must set <c>allow_tpm</c> for it to be realized.</param>
/// <param name="Reported">True only when the backend read the whole definition and filled in every field. A plan without it, or with a null memory, processors or switch list, is refused, not passed.</param>
public sealed record ImportPlan(
    string PlanId,
    string Name,
    IReadOnlyList<string> StoragePaths,
    long? MemoryMb = null,
    int? Processors = null,
    IReadOnlyList<Guid>? SwitchIds = null,
    bool Reported = false,
    bool HasTpm = false);

/// <summary>A new virtual disk file. Unknown JSON fields are refused.</summary>
/// <param name="Path">Where to make it: a .vhdx path inside the policy's directories, not yet existing.</param>
/// <param name="SizeGb">Its size in gigabytes. For a differencing disk it must be 0: the size is the parent's.</param>
/// <param name="Kind">"dynamic" (grows as used), "fixed" (takes the whole size now; needs a disk_gb cap in the policy) or "differencing" (stores only changes against <c>ParentPath</c>).</param>
/// <param name="ParentPath">The existing .vhdx a differencing disk is a child of, inside the policy's directories. Required for "differencing" and refused for any other kind.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateVhdRequest(string Path, long SizeGb, string Kind = "dynamic", string? ParentPath = null);

/// <summary>A disk to make as part of attaching it, so a caller scoped to one VM can add a disk to it.</summary>
/// <param name="SizeGb">Its size in gigabytes.</param>
/// <param name="Kind">"dynamic" or "fixed".</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NewDisk(long SizeGb, string Kind = "dynamic");

/// <summary>Attaches a virtual disk to a powered-off VM, making it first when <c>Create</c> is given.</summary>
/// <param name="Path">The .vhdx file, inside the policy's directories. It must exist unless <c>Create</c> is given, and must not exist if it is.</param>
/// <param name="Create">Make the file first.</param>
/// <param name="Controller">"scsi" or "ide". Null picks scsi for generation 2 and ide for generation 1.</param>
/// <param name="Location">The slot on the controller. Null takes the first free one.</param>
/// <param name="ReadOnly">Attach it read-only.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AttachDiskRequest(
    string Path,
    NewDisk? Create = null,
    string? Controller = null,
    int? Location = null,
    bool ReadOnly = false);

/// <summary>A virtual disk, either a file just made or one attached to a VM.</summary>
/// <param name="Id">For an attached disk, its identifier on the VM (an opaque string that contains backslashes); null for a bare file.</param>
/// <param name="VmId">The VM it is attached to, or null for a bare file.</param>
/// <param name="Path">The file.</param>
/// <param name="SizeGb">Its size in gigabytes, or null if the host did not say.</param>
/// <param name="Kind">"dynamic", "fixed", or null if the host did not say.</param>
/// <param name="Controller">"scsi" or "ide" for an attached disk.</param>
/// <param name="Location">The slot on the controller.</param>
/// <param name="ReadOnly">Whether it is attached read-only.</param>
public sealed record DiskInfo(
    string? Id,
    Guid? VmId,
    string Path,
    long? SizeGb,
    string? Kind,
    string? Controller,
    int? Location,
    bool ReadOnly);

/// <summary>A virtual DVD drive to add, empty. Unknown JSON fields are refused.</summary>
/// <param name="Controller">"scsi" or "ide". Null picks scsi for generation 2 and ide for generation 1.</param>
/// <param name="Location">The slot on the controller. Null takes the first free one.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AddDvdDriveRequest(string? Controller = null, int? Location = null);

/// <summary>The ISO to put into a DVD drive. Unknown JSON fields are refused.</summary>
/// <param name="Path">An existing .iso file inside the policy's directories. The guest can read all of it.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InsertIsoRequest(string Path);

/// <summary>A virtual DVD drive of a VM.</summary>
/// <param name="Id">Its identifier on the VM (an opaque string that contains backslashes).</param>
/// <param name="VmId">The VM.</param>
/// <param name="Controller">"scsi" or "ide", or null if the host did not say.</param>
/// <param name="Location">The slot on the controller, or null.</param>
/// <param name="IsoPath">The file in the drive, or null when it is empty.</param>
public sealed record DvdDriveInfo(string Id, Guid VmId, string? Controller, int? Location, string? IsoPath);

/// <summary>A new virtual switch. Unknown JSON fields are refused.</summary>
/// <param name="Name">The switch's name, 1 to 100 characters.</param>
/// <param name="Type">"private" (guests only, no host adapter), "internal" (guests and the host) or "external" (guests and one physical adapter).</param>
/// <param name="Adapter">External only: the physical adapter to bind, by its Msvm_ExternalEthernetPort Name. Required for "external", refused for the other types, and the switch policy must list it.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateSwitchRequest(string Name, string Type = "private", string? Adapter = null);

/// <summary>A virtual switch.</summary>
/// <param name="Id">The switch's id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Type">"private", "internal" or "external", or null if the host did not say. A switch of unknown type matches no type word in the switch policy.</param>
public sealed record SwitchInfo(Guid Id, string Name, string? Type);

/// <summary>Adds a network adapter to a powered-off VM.</summary>
/// <param name="Name">The adapter's name. Null leaves Hyper-V's default.</param>
/// <param name="SwitchId">The switch to connect it to. Null leaves it disconnected.</param>
/// <param name="AdapterKind">"synthetic" (the default when null) or "legacy" (an emulated adapter, which only a generation 1 VM has and which a generation 1 VM needs to boot from the network). See <see cref="NicKinds"/>.</param>
/// <param name="MacAddress">A static MAC address for the adapter (12 hex digits, or six pairs separated by <c>:</c> or <c>-</c>; see <see cref="MacAddresses"/>). Null leaves a dynamic one.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AddNicRequest(string? Name = null, Guid? SwitchId = null, string? AdapterKind = null, string? MacAddress = null);

/// <summary>Strict checking of a MAC address a caller asks for.</summary>
public static class MacAddresses
{
    /// <summary>
    /// Returns the address as 12 upper-case hex digits. Accepts 12 hex digits, or six pairs separated all by <c>:</c> or all by <c>-</c>.
    /// Refuses anything else, an all-zero address, and a group (multicast) address, whose first octet has its low bit set.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (text is null)
        {
            throw Bad("A MAC address is required.");
        }

        string digits;
        if (text.Length == 12)
        {
            digits = text;
        }
        else if (text.Length == 17 && (text[2] == ':' || text[2] == '-'))
        {
            var separator = text[2];
            var builder = new System.Text.StringBuilder(12);
            for (var i = 0; i < 17; i++)
            {
                if (i % 3 == 2)
                {
                    if (text[i] != separator)
                    {
                        throw Bad("A MAC address separates its six pairs with one kind of separator, all ':' or all '-'.");
                    }
                }
                else
                {
                    builder.Append(text[i]);
                }
            }

            digits = builder.ToString();
        }
        else
        {
            throw Bad("A MAC address is 12 hex digits, or six pairs of hex digits separated by ':' or '-'.");
        }

        foreach (var c in digits)
        {
            if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
            {
                throw Bad("A MAC address has only hex digits (0 to 9, a to f).");
            }
        }

        digits = digits.ToUpperInvariant();
        if (digits.All(c => c == '0'))
        {
            throw Bad("A MAC address of all zeros is not a usable address.");
        }

        if ((Convert.ToInt32(digits[..2], 16) & 1) != 0)
        {
            throw Bad("A MAC address whose first octet is odd is a multicast address, not an adapter's.");
        }

        return digits;
    }

    private static HyperWardException Bad(string message) => new(ErrorCode.InvalidArgument, message);
}

/// <summary>The kinds of VM network adapter the add-adapter operation can make, and the rules about them.</summary>
public static class NicKinds
{
    /// <summary>The ordinary adapter (Msvm_SyntheticEthernetPortSettingData). Any generation.</summary>
    public const string Synthetic = "synthetic";

    /// <summary>The emulated adapter (Msvm_EmulatedEthernetPortSettingData). Microsoft: not available to generation 2 VMs.</summary>
    public const string Legacy = "legacy";

    /// <summary>Every kind, in the order the error text lists them.</summary>
    public static readonly IReadOnlyList<string> All = [Synthetic, Legacy];

    /// <summary>Null means synthetic; otherwise the word, in lower case, must be one of <see cref="All"/>.</summary>
    public static string Normalize(string? kind)
    {
        if (kind is null)
        {
            return Synthetic;
        }

        var word = kind.ToLowerInvariant();
        return All.Contains(word)
            ? word
            : throw new HyperWardException(ErrorCode.InvalidArgument, $"An adapter kind is one of {string.Join(", ", All)}.");
    }

    /// <summary>A legacy adapter needs a generation 1 VM; an unknown generation (0) is refused too, since it cannot be shown to be 1.</summary>
    public static void RequireSupported(string kind, int generation)
    {
        if (kind == Legacy && generation != 1)
        {
            throw new HyperWardException(
                ErrorCode.InvalidArgument,
                generation == 2
                    ? "A generation 2 VM has no legacy adapter; use a synthetic adapter, which it can also network boot from."
                    : "A legacy adapter is added only to a VM known to be generation 1, and this VM's generation is not known.");
        }
    }
}

/// <summary>A VM's network adapter.</summary>
/// <param name="Id">Its identifier on the VM (an opaque string that contains backslashes).</param>
/// <param name="VmId">The VM.</param>
/// <param name="Name">Its name.</param>
/// <param name="SwitchId">The switch it is connected to, or null if disconnected.</param>
/// <param name="MacAddress">Its MAC address, or null if none is assigned yet.</param>
/// <param name="Kind">"synthetic" or "legacy" (see <see cref="NicKinds"/>). An older library does not report it, and means synthetic.</param>
public sealed record NicInfo(string Id, Guid VmId, string Name, Guid? SwitchId, string? MacAddress, string Kind = NicKinds.Synthetic)
{
    /// <summary>
    /// The IP addresses the guest reports for this adapter, filtered by <see cref="GuestAddresses.Filter"/>. Guest-controlled:
    /// untrusted. Only <c>list_vm_nics</c> fills it; empty when the VM is not running, the guest reports nothing, the reply of
    /// an older library has no such member, or the host could not be asked.
    /// </summary>
    public IReadOnlyList<string> IpAddresses { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The adapter's port security and VLAN settings, read only. Only <c>list_vm_nics</c> fills it; null when the backend could not
    /// read them or the reply of an older library has no such member (unreported, which is not the same as the defaults).
    /// </summary>
    public PortFeatures? PortFeatures { get; init; }
}

/// <summary>
/// An adapter's port feature settings as read from the host: the port security flags and the VLAN mode. Absent feature settings
/// read as the defaults (all flags false, VLAN mode "untagged").
/// </summary>
/// <param name="AllowMacSpoofing">Whether the port lets the VM use a source MAC address that is not its own.</param>
/// <param name="EnableDhcpGuard">Whether DHCP offers from this port are dropped.</param>
/// <param name="EnableRouterGuard">Whether router advertisements from this port are dropped.</param>
/// <param name="VlanMode">"untagged" (no VLAN setting), "access", "trunk", "private", or "unknown" for a mode this library does not know.</param>
/// <param name="AccessVlanId">The access VLAN id in access mode, else null.</param>
/// <param name="NativeVlanId">The native VLAN id in trunk mode, else null.</param>
public sealed record PortFeatures(
    bool AllowMacSpoofing = false,
    bool EnableDhcpGuard = false,
    bool EnableRouterGuard = false,
    string VlanMode = PortFeatures.Untagged,
    int? AccessVlanId = null,
    int? NativeVlanId = null)
{
    /// <summary>No VLAN setting on the port.</summary>
    public const string Untagged = "untagged";
}

/// <summary>Safety tiers. A caller is granted tiers by policy; read-only is the default.</summary>
public enum Tier
{
    /// <summary>Inventory and status. No changes.</summary>
    Read,
    /// <summary>Start, stop, save, pause, checkpoint, revert.</summary>
    Operate,
    /// <summary>Create VMs, change settings, switches and disks.</summary>
    Provision,
    /// <summary>Run commands or open terminals inside guests.</summary>
    GuestExec,
    /// <summary>Delete VMs, checkpoints or disks, or move VMs.</summary>
    Destructive,
}

/// <summary>A checkpoint of a VM.</summary>
/// <param name="Id">The checkpoint's GUID. Always used instead of the name, which need not be unique.</param>
/// <param name="VmId">The VM it belongs to.</param>
/// <param name="Name">The checkpoint's display name.</param>
/// <param name="CreatedUnix">When it was taken, in seconds since 1970-01-01 UTC.</param>
/// <param name="ParentId">The checkpoint it was taken after, or null for the first one.</param>
public sealed record CheckpointInfo(Guid Id, Guid VmId, string Name, long CreatedUnix, Guid? ParentId);

/// <summary>A power operation on a VM. All of them need the operate tier.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PowerAction>))]
public enum PowerAction
{
    /// <summary>Starts an off or saved VM.</summary>
    Start,
    /// <summary>Asks the guest to shut down through its integration services. Fails if the guest does not respond.</summary>
    Shutdown,
    /// <summary>Powers the VM off at once, like pulling the plug.</summary>
    TurnOff,
    /// <summary>Saves the VM's memory to disk and stops it.</summary>
    Save,
    /// <summary>Pauses a running VM in memory.</summary>
    Pause,
    /// <summary>Resumes a paused VM.</summary>
    Resume,
    /// <summary>Resets a running VM, like the reset button.</summary>
    Reset,
}

/// <summary>The stable text names of power actions, for the broker, the C ABI and Python.</summary>
public static class PowerActionNames
{
    /// <summary>The names, for error messages.</summary>
    public const string Known = "start, shutdown, turn_off, save, pause, resume, reset";

    /// <summary>The stable name.</summary>
    public static string ToName(PowerAction action) => action switch
    {
        PowerAction.Start => "start",
        PowerAction.Shutdown => "shutdown",
        PowerAction.TurnOff => "turn_off",
        PowerAction.Save => "save",
        PowerAction.Pause => "pause",
        PowerAction.Resume => "resume",
        PowerAction.Reset => "reset",
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    /// <summary>Parses a name, ignoring case, hyphens and underscores.</summary>
    public static bool TryParse(string? text, out PowerAction action)
    {
        switch (text?.Replace("-", string.Empty).Replace("_", string.Empty).ToLowerInvariant())
        {
            case "start": action = PowerAction.Start; return true;
            case "shutdown": action = PowerAction.Shutdown; return true;
            case "turnoff": action = PowerAction.TurnOff; return true;
            case "save": action = PowerAction.Save; return true;
            case "pause": action = PowerAction.Pause; return true;
            case "resume": action = PowerAction.Resume; return true;
            case "reset": action = PowerAction.Reset; return true;
            default: action = default; return false;
        }
    }
}

/// <summary>Stable error codes, shared with the C ABI and the Python binding.</summary>
public enum ErrorCode
{
    /// <summary>Success.</summary>
    Ok = 0,
    /// <summary>An argument was missing or malformed.</summary>
    InvalidArgument = 1,
    /// <summary>The VM or object was not found.</summary>
    NotFound = 2,
    /// <summary>Policy refused the operation.</summary>
    PolicyDenied = 3,
    /// <summary>Hyper-V refused access (for example, not a Hyper-V Administrators member).</summary>
    AccessDenied = 4,
    /// <summary>The backend failed in a way that has no more specific code.</summary>
    BackendFailure = 5,
    /// <summary>The operation is not implemented yet.</summary>
    NotImplemented = 6,
    /// <summary>A wait ran out of time (for example, no guest output yet). Not a failure of the session.</summary>
    Timeout = 7,
    /// <summary>The connection to the guest agent is closed.</summary>
    Disconnected = 8,
    /// <summary>The VM is in a state that does not allow the operation (for example starting a running VM).</summary>
    InvalidState = 9,
    /// <summary>A VM name, disk path, switch name or export directory is already taken.</summary>
    AlreadyExists = 10,
    /// <summary>
    /// The broker needs an operator's approval before it runs this request (<c>approval</c> in the caller's config). Nothing was run.
    /// Raised only by the broker; the in-process library has no approval step.
    /// </summary>
    ApprovalRequired = 11,
    /// <summary>A long job stopped because the caller asked it to.</summary>
    Cancelled = 12,
    /// <summary>An unexpected internal error.</summary>
    Internal = 99,
}

/// <summary>An error with a stable code, safe to pass across the C ABI.</summary>
public class HyperWardException(ErrorCode code, string message) : Exception(message)
{
    /// <summary>The stable error code.</summary>
    public ErrorCode Code { get; } = code;
}
