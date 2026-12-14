using System.Text.RegularExpressions;
using HyperWard.Core;
using NativeCim;

namespace HyperWard.Wmi;

/// <summary>
/// The decisions the WMI backend makes about a VM's disks, taken out of the methods that call Hyper-V so they run on plain
/// <see cref="CimInstance"/> rows (what a query returns) without Hyper-V. Written to be tested; the Hyper-V calls around it are not run.
/// </summary>
public static class StorageLogic
{
    /// <summary>Subtype of a synthetic disk drive setting.</summary>
    public const string DriveSubType = "Microsoft:Hyper-V:Synthetic Disk Drive";

    /// <summary>Subtype of a virtual hard disk setting.</summary>
    public const string DiskSubType = "Microsoft:Hyper-V:Virtual Hard Disk";

    /// <summary>Subtype of a synthetic DVD drive setting (Microsoft's ResourcePools sample and openvmm; no reference page spells it).</summary>
    public const string DvdDriveSubType = "Microsoft:Hyper-V:Synthetic DVD Drive";

    /// <summary>Subtype of the ISO in a DVD drive (named on the Msvm_StorageAllocationSettingData page).</summary>
    public const string DvdMediaSubType = "Microsoft:Hyper-V:Virtual CD/DVD Disk";

    /// <summary>ResourceType of a DVD drive.</summary>
    public const ushort ResourceTypeDvdDrive = 16;

    /// <summary>Msvm_ResourceAllocationSettingData.ResourceType of an IDE controller.</summary>
    public const ushort ResourceTypeIde = 5;

    /// <summary>ResourceType of a Parallel SCSI HBA.</summary>
    public const ushort ResourceTypeScsi = 6;

    /// <summary>ResourceType of a disk drive.</summary>
    public const ushort ResourceTypeDrive = 17;

    /// <summary>ResourceType of a logical disk.</summary>
    public const ushort ResourceTypeLogicalDisk = 31;

    /// <summary>Unverified slot counts: 2 devices on an IDE controller, 64 on a SCSI controller (the in-memory backend's choice).</summary>
    public static int SlotsOn(string controller) => controller == "ide" ? 2 : 64;

    /// <summary>Whether a storage setting is a synthetic disk drive.</summary>
    public static bool IsDrive(CimInstance s) => string.Equals(s["ResourceSubType"] as string, DriveSubType, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a setting is a synthetic DVD drive. A DVD drive takes a slot like a disk drive does, so choosing a free slot
    /// counts it.
    /// </summary>
    public static bool IsDvdDrive(CimInstance s) => string.Equals(s["ResourceSubType"] as string, DvdDriveSubType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a storage setting is the ISO in a DVD drive.</summary>
    public static bool IsDvdMedia(CimInstance s) => string.Equals(s["ResourceSubType"] as string, DvdMediaSubType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a storage setting is a virtual hard disk.</summary>
    public static bool IsDisk(CimInstance s) => string.Equals(s["ResourceSubType"] as string, DiskSubType, StringComparison.OrdinalIgnoreCase);

    /// <summary>"ide" or "scsi" for a controller setting, or null for any other resource type or none.</summary>
    public static string? ControllerName(CimInstance controller) => controller["ResourceType"] is { } type
        ? Convert.ToUInt16(type) switch { ResourceTypeIde => "ide", ResourceTypeScsi => "scsi", _ => null }
        : null;

    /// <summary>The InstanceID inside an object path such as a Parent value, unescaped, or null.</summary>
    public static string? InstanceIdOf(string? path)
    {
        var match = path is null ? null : Regex.Match(path, "InstanceID=\"((?:[^\"\\\\]|\\\\.)*)\"");
        return match is { Success: true } ? Regex.Replace(match.Groups[1].Value, @"\\(.)", "$1") : null;
    }

    /// <summary>Case-insensitive id equality that never matches a null.</summary>
    public static bool SameId(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Refuses a VM that is not Off, with the sentence the in-memory backend uses.</summary>
    public static void RequireOff(VmState state, string what)
    {
        if (state != VmState.Off)
        {
            throw new HyperWardException(ErrorCode.InvalidState, $"{what} a VM that is Off, and this one is {state}.");
        }
    }

    /// <summary>The slot of a drive: AddressOnParent parsed, or null.</summary>
    public static int? SlotOf(CimInstance drive) => int.TryParse(drive["AddressOnParent"] as string, out var n) ? n : null;

    /// <summary>
    /// Joins a VM's storage settings (disks) with its resource settings (controllers and drives) into disks. A disk with no HostResource
    /// path or no InstanceID is skipped; a disk whose drive or controller is missing is listed with a null controller or slot.
    /// </summary>
    public static List<DiskInfo> MapDisks(IReadOnlyList<CimInstance> storage, IReadOnlyList<CimInstance> controllers, Guid vmId)
    {
        var list = new List<DiskInfo>();
        foreach (var disk in storage.Where(IsDisk))
        {
            var id = disk["InstanceID"] as string;
            var path = (disk["HostResource"] as string?[])?.FirstOrDefault();
            if (id is null || string.IsNullOrEmpty(path))
            {
                continue;
            }

            var drive = DriveOf([.. controllers, .. storage], disk);
            var controller = drive is null
                ? null
                : controllers.FirstOrDefault(c => SameId(c["InstanceID"] as string, InstanceIdOf(drive["Parent"] as string)));
            var kind = controller is null ? null : ControllerName(controller);
            var slot = drive is null ? null : SlotOf(drive);

            // Unverified: that Access reads 1 (Readable) for a disk attached read-only.
            var readOnly = disk["Access"] is { } access && Convert.ToUInt16(access) == 1;
            list.Add(new DiskInfo(id, vmId, path, null, null, kind, slot, readOnly));
        }

        return list;
    }

    /// <summary>
    /// The drive a disk sits in (its Parent), or null. A drive is a Msvm_ResourceAllocationSettingData even when it is added as
    /// a storage setting, and the disk in it is a Msvm_StorageAllocationSettingData (seen on a host, 2026-12-06), so callers pass
    /// both lists.
    /// </summary>
    public static CimInstance? DriveOf(IEnumerable<CimInstance> settings, CimInstance disk) =>
        settings.FirstOrDefault(d => IsDrive(d) && SameId(d["InstanceID"] as string, InstanceIdOf(disk["Parent"] as string)));

    /// <summary>
    /// What sits on a controller, or on one slot of it, in the order it has to be removed: the media in the drives, then the drives.
    /// Hyper-V refuses to remove a controller that still has a drive.
    /// </summary>
    public static List<CimInstance> ContentsOf(CimInstance controller, IReadOnlyList<CimInstance> resources, IReadOnlyList<CimInstance> storage, int? slot = null)
    {
        var drives = resources.Concat(storage)
            .Where(d => (IsDrive(d) || IsDvdDrive(d))
                && SameId(controller["InstanceID"] as string, InstanceIdOf(d["Parent"] as string))
                && (slot is null || SlotOf(d) == slot))
            .ToList();
        var media = storage.Where(s => drives.Any(d => SameId(d["InstanceID"] as string, InstanceIdOf(s["Parent"] as string))));
        return [.. media, .. drives];
    }

    /// <summary>What an attach will do: the controller kind, the controller to use (null means a SCSI controller has to be made) and the slot.</summary>
    /// <param name="Kind">"ide" or "scsi".</param>
    /// <param name="Controller">The existing controller setting, or null when a new SCSI controller is needed.</param>
    /// <param name="Location">The slot on it.</param>
    public sealed record AttachPlan(string Kind, CimInstance? Controller, int Location);

    /// <summary>
    /// The checks and choices AttachDisk makes before it changes anything, in the order it makes them: the VM is Off, read-only
    /// is refused, the controller name is valid (default ide for generation 1, scsi otherwise), the path is not already attached to
    /// this VM, an explicit slot is in range, then a controller and slot are chosen. An explicit slot is looked for on the first
    /// controller only.
    /// </summary>
    public static AttachPlan PlanAttach(
        VmState state, int generation, AttachDiskRequest request, IReadOnlyList<DiskInfo> attached, IReadOnlyList<CimInstance> storage, IReadOnlyList<CimInstance> controllerSettings)
    {
        RequireOff(state, "Disks are attached only to");
        if (request.ReadOnly)
        {
            throw new HyperWardException(
                ErrorCode.NotImplemented,
                "Attaching read-only is not implemented: Microsoft documents Access as a read-only property of the storage setting and no page says how a disk is added read-only.");
        }

        var kind = request.Controller ?? (generation == 1 ? "ide" : "scsi");
        if (kind is not ("ide" or "scsi"))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "The controller is \"scsi\" or \"ide\".");
        }

        if (attached.Any(d => string.Equals(d.Path, request.Path, StringComparison.OrdinalIgnoreCase)))
        {
            throw new HyperWardException(ErrorCode.InvalidState, $"{request.Path} is already attached to this VM.");
        }

        return ChooseSlot(kind, request.Location, storage, controllerSettings);
    }

    /// <summary>The slot rules shared by a disk drive and a DVD drive: an explicit slot is in range, then a controller and a slot are chosen.</summary>
    private static AttachPlan ChooseSlot(string kind, int? requested, IReadOnlyList<CimInstance> storage, IReadOnlyList<CimInstance> controllerSettings)
    {
        var slots = SlotsOn(kind);
        if (requested is { } wanted && (wanted < 0 || wanted >= slots))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"A {kind} controller has slots 0 to {slots - 1}.");
        }

        // Choose a controller and a slot before anything is made. An explicit slot is looked for on the first controller only.
        var type = kind == "ide" ? ResourceTypeIde : ResourceTypeScsi;
        var drives = controllerSettings.Concat(storage).Where(s => IsDrive(s) || IsDvdDrive(s)).ToList();
        var controllers = controllerSettings
            .Where(c => c["ResourceType"] is { } t && Convert.ToUInt16(t) == type)
            .OrderBy(c => int.TryParse(c["Address"] as string, out var a) ? a : int.MaxValue)
            .ToList();
        CimInstance? controller = null;
        var location = requested ?? 0;
        foreach (var candidate in requested is null ? controllers : controllers.Take(1))
        {
            var taken = drives
                .Where(d => SameId(candidate["InstanceID"] as string, InstanceIdOf(d["Parent"] as string)))
                .Select(d => int.TryParse(d["AddressOnParent"] as string, out var a) ? a : -1)
                .ToHashSet();
            var free = requested ?? Enumerable.Range(0, slots).FirstOrDefault(i => !taken.Contains(i), -1);
            if (free >= 0 && !taken.Contains(free))
            {
                controller = candidate;
                location = free;
                break;
            }

            if (requested is not null)
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"Slot {free} on {kind} is taken.");
            }
        }

        if (controller is null && controllers.Count > 0)
        {
            throw new HyperWardException(ErrorCode.InvalidState, $"Every slot on the VM's {kind} controllers is taken.");
        }

        if (controller is null && kind == "ide")
        {
            throw new HyperWardException(ErrorCode.InvalidState, "The VM has no IDE controller, and adding one is not offered.");
        }

        return new AttachPlan(kind, controller, location);
    }

    /// <summary>The checks and choices AddDvdDrive makes, in order: the VM is Off, the controller name is valid, the slot.</summary>
    public static AttachPlan PlanAddDvd(
        VmState state, int generation, AddDvdDriveRequest request, IReadOnlyList<CimInstance> storage, IReadOnlyList<CimInstance> controllerSettings)
    {
        RequireOff(state, "DVD drives are added only to");
        var kind = request.Controller ?? (generation == 1 ? "ide" : "scsi");
        if (kind is not ("ide" or "scsi"))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "The controller is \"scsi\" or \"ide\".");
        }

        return ChooseSlot(kind, request.Location, storage, controllerSettings);
    }

    /// <summary>A DVD drive setting, the ISO setting in it (null when empty) and what the list says about it.</summary>
    public sealed record DvdPlan(CimInstance Drive, CimInstance? Media, DvdDriveInfo Info);

    /// <summary>Joins a VM's settings into DVD drives. A drive with no InstanceID is skipped.</summary>
    public static List<DvdDriveInfo> MapDvdDrives(IReadOnlyList<CimInstance> storage, IReadOnlyList<CimInstance> controllers, Guid vmId)
    {
        var list = new List<DvdDriveInfo>();
        foreach (var drive in storage.Where(IsDvdDrive))
        {
            if (drive["InstanceID"] is not string id)
            {
                continue;
            }

            var controller = controllers.FirstOrDefault(c => SameId(c["InstanceID"] as string, InstanceIdOf(drive["Parent"] as string)));
            var path = (MediaOf(storage, drive)?["HostResource"] as string?[])?.FirstOrDefault();
            list.Add(new DvdDriveInfo(id, vmId, controller is null ? null : ControllerName(controller), SlotOf(drive), string.IsNullOrEmpty(path) ? null : path));
        }

        return list;
    }

    /// <summary>The ISO setting whose Parent is the drive, or null.</summary>
    public static CimInstance? MediaOf(IEnumerable<CimInstance> storage, CimInstance drive) =>
        storage.FirstOrDefault(m => IsDvdMedia(m) && SameId(drive["InstanceID"] as string, InstanceIdOf(m["Parent"] as string)));

    /// <summary>The checks every change to an existing DVD drive makes, in order: the drive exists on the VM (NotFound), then the VM is Off.</summary>
    public static DvdPlan PlanDvd(
        VmState state, Guid vmId, string driveId, IReadOnlyList<CimInstance> storage, IReadOnlyList<CimInstance> controllers, string what)
    {
        var info = MapDvdDrives(storage, controllers, vmId).FirstOrDefault(d => SameId(d.Id, driveId))
            ?? throw new HyperWardException(ErrorCode.NotFound, $"VM {vmId} has no DVD drive {driveId}.");
        RequireOff(state, what);
        var drive = storage.First(s => IsDvdDrive(s) && SameId(s["InstanceID"] as string, info.Id));
        return new DvdPlan(drive, MediaOf(storage, drive), info);
    }

    /// <summary>What a detach will remove: the disk setting, its drive (null when the disk has none) and the listed disk.</summary>
    public sealed record DetachPlan(CimInstance Disk, CimInstance? Drive, DiskInfo Info);

    /// <summary>The checks DetachDisk makes, in order: the disk exists on the VM (NotFound), then the VM is Off.</summary>
    public static DetachPlan PlanDetach(VmState state, Guid vmId, string diskId, IReadOnlyList<CimInstance> storage, IReadOnlyList<CimInstance> controllers)
    {
        var info = MapDisks(storage, controllers, vmId).FirstOrDefault(d => SameId(d.Id, diskId))
            ?? throw new HyperWardException(ErrorCode.NotFound, $"VM {vmId} has no disk {diskId}.");
        RequireOff(state, "Disks are detached only from");
        var disk = storage.First(s => IsDisk(s) && SameId(s["InstanceID"] as string, info.Id));
        return new DetachPlan(disk, DriveOf([.. controllers, .. storage], disk), info);
    }
}
