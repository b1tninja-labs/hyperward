using HyperWard.Core;
using NativeCim;
using static HyperWard.Wmi.StorageLogic;

namespace HyperWard.Wmi;

/// <summary>
/// Virtual DVD drives. Passed on a host (2026-12-12). A drive is a
/// Msvm_ResourceAllocationSettingData (type 16) on a controller; the ISO in it is a Msvm_StorageAllocationSettingData (type 31,
/// "Virtual CD/DVD Disk") whose Parent is the drive and whose HostResource is the file. Inserting adds that setting and ejecting
/// removes it. The settings are written by hand, not cloned from the pool's default as Microsoft's code does. Sources and what
/// is unconfirmed are in docs/wmi-desk-verification.md.
/// </summary>
public sealed partial class WmiBackend
{
    /// <inheritdoc />
    public IReadOnlyList<DvdDriveInfo> ListDvdDrives(Guid vmId) => WithVm(vmId, (_, session, _, _) =>
        MapDvdDrives(StorageSettings(session, vmId), RelatedSettings(session, vmId, "Msvm_ResourceAllocationSettingData"), vmId));

    /// <inheritdoc />
    public DvdDriveInfo AddDvdDrive(Guid vmId, AddDvdDriveRequest request) => WithVm(vmId, (app, session, vm, service) =>
    {
        using var vssd = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
        var generation = VmMapper.ParseGeneration(vssd.Snapshot()["VirtualSystemSubType"] as string);
        var (kind, controller, location) = PlanAddDvd(
            VmStateOf(vm), generation, request, StorageSettings(session, vmId), RelatedSettings(session, vmId, "Msvm_ResourceAllocationSettingData"));
        var scsiSubType = controller is null ? RequireScsiControllerSubType(session) : null;
        CimInstance? added = null;
        RunWithUndo(undo =>
        {
            controller ??= AddScsiController(app, session, service, vssd, vmId, scsiSubType!, undo);
            var before = SettingIds(session, vmId, "Msvm_ResourceAllocationSettingData", IsDvdDrive);
            AddResource(app, session, service, vssd, ResourceXml(
                "Msvm_ResourceAllocationSettingData",
                ("ResourceType", "uint16", ResourceTypeDvdDrive.ToString()),
                ("ResourceSubType", "string", DvdDriveSubType),
                ("Parent", "string", SettingPath(controller)),
                ("AddressOnParent", "string", location.ToString())),
                "add dvd drive");
            added = NewSetting(session, vmId, "Msvm_ResourceAllocationSettingData", IsDvdDrive, before);
        });
        return new DvdDriveInfo(added!["InstanceID"] as string ?? string.Empty, vmId, kind, location, null);
    });

    /// <inheritdoc />
    public DvdDriveInfo InsertDvd(Guid vmId, string driveId, string isoPath) => WithVm(vmId, (app, session, vm, service) =>
    {
        using var vssd = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
        var plan = PlanDvdOf(session, vm, vmId, driveId, "A DVD is inserted only into");
        if (plan.Media is not null)
        {
            throw new HyperWardException(ErrorCode.InvalidState, "The drive is not empty; eject what is in it first.");
        }

        AddResource(app, session, service, vssd, ResourceXml(
            "Msvm_StorageAllocationSettingData",
            ("ResourceType", "uint16", ResourceTypeLogicalDisk.ToString()),
            ("ResourceSubType", "string", DvdMediaSubType),
            ("Parent", "string", SettingPath(plan.Drive)),
            ("HostResource", "string[]", isoPath)),
            "insert dvd");
        return plan.Info with { IsoPath = isoPath };
    });

    /// <inheritdoc />
    public DvdDriveInfo EjectDvd(Guid vmId, string driveId) => WithVm(vmId, (app, session, vm, service) =>
    {
        var plan = PlanDvdOf(session, vm, vmId, driveId, "A DVD is ejected only from");
        if (plan.Media is null)
        {
            throw new HyperWardException(ErrorCode.InvalidState, "The drive is already empty.");
        }

        RemoveResources(app, session, service, [plan.Media], "eject_dvd");
        return plan.Info with { IsoPath = null };
    });

    /// <inheritdoc />
    public void RemoveDvdDrive(Guid vmId, string driveId) => WithVm<int>(vmId, (app, session, vm, service) =>
    {
        var plan = PlanDvdOf(session, vm, vmId, driveId, "DVD drives are removed only from");

        // The ISO first, then the drive, in two calls, as a disk detach does and for the same reason.
        if (plan.Media is not null)
        {
            RemoveResources(app, session, service, [plan.Media], "eject_dvd");
        }

        RemoveResources(app, session, service, [plan.Drive], "remove_dvd_drive");
        return 0;
    });

    private static DvdPlan PlanDvdOf(MiSession session, MiInstance vm, Guid vmId, string driveId, string what) =>
        PlanDvd(VmStateOf(vm), vmId, driveId, StorageSettings(session, vmId), RelatedSettings(session, vmId, "Msvm_ResourceAllocationSettingData"), what);
}
