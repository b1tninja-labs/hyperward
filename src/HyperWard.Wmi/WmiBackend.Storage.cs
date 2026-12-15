using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using HyperWard.Core;
using NativeCim;
using static HyperWard.Wmi.StorageLogic;

namespace HyperWard.Wmi;

/// <summary>
/// Virtual disks. Making a file and attaching one ran on a host on 2026-12-06 (docs/real-host-verification.md). Every claim it rests on is marked verified or open in docs/research/wmi-disks-and-adapters.md.
/// Making a file is written from Microsoft's CreateVirtualHardDisk page. Listing reads the VM's Msvm_StorageAllocationSettingData
/// and controller settings; attaching follows Microsoft's "Attaching a VHD to a VM using the Hyper-V WMI v2 namespace" sample
/// (add a synthetic disk drive on a controller, then a virtual hard disk on the drive) but writes the embedded settings by
/// hand instead of cloning the pool's default. A drive is a Msvm_ResourceAllocationSettingData and the disk in it a
/// Msvm_StorageAllocationSettingData. Detaching removes the disk setting and then its drive with
/// RemoveResourceSettings, whose array of references is sent with nativecim's AddReferenceArray.
/// </summary>
public sealed partial class WmiBackend
{
    /// <inheritdoc />
    public DiskInfo CreateVhd(CreateVhdRequest request) => Run((app, session) => CreateVhdFile(app, session, request));

    private static DiskInfo CreateVhdFile(MiApplication app, MiSession session, CreateVhdRequest request)
    {
        var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_ImageManagementService");
        try
        {
            if (services.Count == 0)
            {
                throw new HyperWardException(
                    ErrorCode.AccessDenied,
                    "Msvm_ImageManagementService is not visible. Run elevated or as a member of Hyper-V Administrators.");
            }

            // The embedded instance is written as CIM-XML by hand because a new instance carries no schema, so a
            // uint64 such as MaxInternalSize cannot be added to it. Type 3 is dynamic and 2 fixed; Format 3 is VHDX
            // (Microsoft's Msvm_VirtualHardDiskSettingData page). Unverified: that Hyper-V accepts this exact form.
            // (the XML for each kind is built by DiskSettingXml, in WmiBackend.Differencing.cs)
            var xml = DiskSettingXml(request);
            using var parameters = app.NewParameterSet();
            parameters.AddString("VirtualDiskSettingData", xml);
            WaitForMethod(session, session.Invoke(Ns, services[0], "CreateVirtualHardDisk", parameters), "create_vhd", FamilyOf("CreateVirtualHardDisk"), watch: app);
            return new DiskInfo(null, null, request.Path, request.Kind == "differencing" ? null : request.SizeGb, request.Kind, null, null, false);
        }
        finally
        {
            foreach (var s in services)
            {
                s.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<DiskInfo> ListDisks(Guid vmId) => WithVm(vmId, (_, session, _, _) => ReadDisks(session, vmId));

    /// <summary>
    /// The VM's attached virtual hard disks. A disk is a Msvm_StorageAllocationSettingData of subtype Virtual Hard Disk whose
    /// Parent is a synthetic disk drive (a Msvm_ResourceAllocationSettingData), whose Parent is a controller (type 5 IDE or 6 SCSI) and whose AddressOnParent is the slot.
    /// Size and kind are not read: they live in the file (GetVirtualHardDiskSettingData), not in these settings.
    /// </summary>
    private static List<DiskInfo> ReadDisks(MiSession session, Guid vmId) =>
        MapDisks(StorageSettings(session, vmId), RelatedSettings(session, vmId, "Msvm_ResourceAllocationSettingData"), vmId);

    /// <summary>
    /// Drives and what is in them. Microsoft's code reads drive settings as Msvm_ResourceAllocationSettingData and the disk or ISO
    /// in a drive as Msvm_StorageAllocationSettingData (openvmm's hyperv.psm1), so both classes are read and told apart by subtype.
    /// </summary>
    private static List<CimInstance> StorageSettings(MiSession session, Guid vmId) =>
        [.. RelatedSettings(session, vmId, "Msvm_StorageAllocationSettingData"), .. RelatedSettings(session, vmId, "Msvm_ResourceAllocationSettingData")];

    /// <inheritdoc />
    public DiskInfo AttachDisk(Guid vmId, AttachDiskRequest request) => WithVm(vmId, (app, session, vm, service) =>
    {
        using var vssd = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
        var generation = VmMapper.ParseGeneration(vssd.Snapshot()["VirtualSystemSubType"] as string);
        var plan = PlanAttach(
            VmStateOf(vm),
            generation,
            request,
            ReadDisks(session, vmId),
            StorageSettings(session, vmId),
            RelatedSettings(session, vmId, "Msvm_ResourceAllocationSettingData"));
        var (kind, controller, location) = plan;
        var scsiSubType = controller is null ? RequireScsiControllerSubType(session) : null;

        // Everything this call adds is undone, newest first, if a later step fails: the file it created, the controller and the
        // drive it added, and nothing else. A timeout is left alone, because the job may still finish and the caller should look
        // before trying again.
        RunWithUndo(undo =>
        {
            if (request.Create is { } create)
            {
                CreateVhdFile(app, session, new CreateVhdRequest(request.Path, create.SizeGb, create.Kind));
                undo.Add(($"the new file {request.Path}", () => File.Delete(request.Path)));
            }

            controller ??= AddScsiController(app, session, service, vssd, vmId, scsiSubType!, undo);

            var driveBefore = SettingIds(session, vmId, "Msvm_ResourceAllocationSettingData", IsDrive);
            AddResource(app, session, service, vssd, ResourceXml(
                "Msvm_ResourceAllocationSettingData",
                ("ResourceType", "uint16", ResourceTypeDrive.ToString()),
                ("ResourceSubType", "string", DriveSubType),
                ("Parent", "string", SettingPath(controller)),
                ("AddressOnParent", "string", location.ToString())),
                "add disk drive");

            // Recorded before the read-back, so a drive that was added but not read back is still removed, and before the controller.
            // The slot was free when the attach was planned, so what is in it now came from this call.
            var usedController = controller;
            undo.Add(($"the new disk drive at {kind} slot {location}", () => RemoveContents(app, session, service, vmId, usedController, location)));
            var drive = NewSetting(session, vmId, "Msvm_ResourceAllocationSettingData", IsDrive, driveBefore);

            AddResource(app, session, service, vssd, ResourceXml(
                "Msvm_StorageAllocationSettingData",
                ("ResourceType", "uint16", ResourceTypeLogicalDisk.ToString()),
                ("ResourceSubType", "string", DiskSubType),
                ("Parent", "string", SettingPath(drive)),
                ("HostResource", "string[]", request.Path)),
                "attach disk");
        });

        // The disk is attached from here on. Nothing below undoes it, and failing to read it back is not a failed attach.
        var info = ReadDiskByPath(session, vmId, request.Path)
            ?? new DiskInfo(null, vmId, request.Path, null, null, kind, location, false);
        return info with { SizeGb = request.Create?.SizeGb, Kind = request.Create?.Kind };
    });

    /// <summary>Removes what sits on a controller, or on one slot of it, one call each, media before drives.</summary>
    private static void RemoveContents(MiApplication app, MiSession session, MiInstance service, Guid vmId, CimInstance controller, int? slot)
    {
        var contents = ContentsOf(
            controller,
            RelatedSettings(session, vmId, "Msvm_ResourceAllocationSettingData"),
            RelatedSettings(session, vmId, "Msvm_StorageAllocationSettingData"),
            slot);
        foreach (var setting in contents)
        {
            RemoveResources(app, session, service, [setting], "remove what the failed attach added");
        }
    }

    private static DiskInfo? ReadDiskByPath(MiSession session, Guid vmId, string path)
    {
        try
        {
            return ReadDisks(session, vmId).FirstOrDefault(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Public only so that the undo can be tested. Runs the body, and if it throws, undoes what it recorded (see <see cref="UndoAdds"/>); a timeout is left alone.</summary>
    public static void RunWithUndo(Action<List<(string What, Action Run)>> body)
    {
        var undo = new List<(string What, Action Run)>();
        try
        {
            body(undo);
        }
        catch (Exception failure) when (failure is not HyperWardException { Code: ErrorCode.Timeout })
        {
            throw UndoAdds(failure, undo);
        }
    }

    /// <summary>Public only so that the undo can be tested with fake steps. Runs the undo steps newest first and returns the exception to throw: the original, with a note for any step that could not be undone.</summary>
    public static HyperWardException UndoAdds(Exception failure, List<(string What, Action Run)> undo)
    {
        var left = new List<string>();
        for (var i = undo.Count - 1; i >= 0; i--)
        {
            try
            {
                undo[i].Run();
            }
            catch (Exception ex)
            {
                left.Add($"{undo[i].What} ({ex.Message.TrimEnd('.')})");
            }
        }

        var code = failure is HyperWardException h ? h.Code : ErrorCode.BackendFailure;
        var note = left.Count == 0 ? string.Empty : $" Could not be removed again, and has to be removed by hand: {string.Join("; ", left)}.";
        return new HyperWardException(code, failure.Message + note);
    }

    /// <inheritdoc />
    public void DetachDisk(Guid vmId, string diskId) => WithVm<int>(vmId, (app, session, vm, service) =>
    {
        var (disk, drive, info) = PlanDetach(
            VmStateOf(vm),
            vmId,
            diskId,
            StorageSettings(session, vmId),
            RelatedSettings(session, vmId, "Msvm_ResourceAllocationSettingData"));

        // The disk first, then the drive it sat in, so that the slot is free again for the next attach (the slot is the drive's
        // AddressOnParent). Two calls, not one with both: no page says whether removing a drive also removes its disk, or in what
        // order Hyper-V works through an array. Unverified: the whole sequence.
        RemoveResources(app, session, service, [disk], "detach_disk");
        if (drive is not null)
        {
            try
            {
                RemoveResources(app, session, service, [drive], "remove the disk drive");
            }
            catch (HyperWardException ex)
            {
                throw new HyperWardException(
                    ex.Code, $"{ex.Message} The disk was detached; its empty drive stays at {info.Controller} slot {info.Location} and has to be removed by hand.");
            }
        }

        return 0;
    });

    /// <summary>Adds a SCSI controller to a VM that has none and records how to take it away again.</summary>
    private static CimInstance AddScsiController(
        MiApplication app, MiSession session, MiInstance service, MiInstance vssd, Guid vmId, string subType, List<(string What, Action Run)> undo)
    {
        var before = SettingIds(session, vmId, "Msvm_ResourceAllocationSettingData", c => ControllerName(c) == "scsi");
        AddResource(app, session, service, vssd, ResourceXml(
            "Msvm_ResourceAllocationSettingData",
            ("ResourceType", "uint16", ResourceTypeScsi.ToString()),
            ("ResourceSubType", "string", subType),
            ("VirtualSystemIdentifiers", "string[]", Guid.NewGuid().ToString("B").ToUpperInvariant())),
            "add scsi controller");
        var added = NewSetting(session, vmId, "Msvm_ResourceAllocationSettingData", c => ControllerName(c) == "scsi", before);
        undo.Add(("the new SCSI controller", () =>
        {
            // Whatever is still on the new controller goes first: Hyper-V refuses to remove a controller that holds a drive.
            RemoveContents(app, session, service, vmId, added, null);
            RemoveResources(app, session, service, [added], "remove the new scsi controller");
        }));
        return added;
    }

    /// <summary>
    /// The subtype of the SCSI controller pool. Microsoft says each resource type has exactly one primordial pool, and type 6 is
    /// Parallel SCSI HBA, so the subtype is read from the host instead of typed in: no Microsoft page spells it out.
    /// </summary>
    private static string RequireScsiControllerSubType(MiSession session)
    {
        var pools = session.QueryInstances(Ns, $"SELECT ResourceSubType FROM Msvm_ResourcePool WHERE ResourceType = {ResourceTypeScsi} AND Primordial = TRUE");
        return pools.Count == 1 && pools[0]["ResourceSubType"] is string { Length: > 0 } subType
            ? subType
            : throw new HyperWardException(
                ErrorCode.NotImplemented,
                $"The VM has no SCSI controller, and the host did not report exactly one resource pool of type {ResourceTypeScsi} to add one from.");
    }

    // ---- Shared by the disk and adapter code ----

    private static VmState VmStateOf(MiInstance vm) => VmMapper.MapState(Convert.ToUInt16(vm.Snapshot()["EnabledState"] ?? (ushort)0));

    /// <summary>
    /// The settings of a class that belong to the VM's realized system setting, reached by association (Microsoft's samples
    /// do this with GetRelated on the Msvm_VirtualSystemSettingData).
    /// </summary>
    private static List<CimInstance> RelatedSettings(MiSession session, Guid vmId, string resultClass)
    {
        try
        {
            return
            [.. session.QueryInstances(
                Ns,
                $"ASSOCIATORS OF {{Msvm_VirtualSystemSettingData.InstanceID=\"Microsoft:{vmId:D}\"}} WHERE ResultClass = {resultClass}")];
        }
        catch (MiException) when (!HasRealizedSettings(session, vmId))
        {
            // Real host 2026-12-15: Saved VMs left by earlier runs (hw-guest, hw-tpmprobe) have a Msvm_ComputerSystem but no realized
            // Msvm_VirtualSystemSettingData, and the provider answers the association query with "Generic failure" (MI_Result 1).
            // Say what is wrong instead of reporting an opaque query failure; an empty list would claim the VM has no such settings.
            throw new HyperWardException(
                ErrorCode.InvalidState,
                $"VM {vmId:D} has no realized settings (an orphaned or damaged saved VM), so its {resultClass} cannot be read.");
        }
    }

    private static bool HasRealizedSettings(MiSession session, Guid vmId) =>
        // Listed and compared here, as FindRealizedSettings does, rather than filtered by a WHERE on InstanceID.
        session.QueryInstances(Ns, "SELECT * FROM Msvm_VirtualSystemSettingData")
            .Any(s => string.Equals(s["InstanceID"] as string, $"Microsoft:{vmId:D}", StringComparison.OrdinalIgnoreCase));

    private static HashSet<string> SettingIds(MiSession session, Guid vmId, string resultClass, Func<CimInstance, bool> filter) =>
        RelatedSettings(session, vmId, resultClass)
            .Where(filter)
            .Select(s => s["InstanceID"] as string ?? string.Empty)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The one setting of the class that was not there before. AddResourceSettings' output reference is not relied on.</summary>
    private static CimInstance NewSetting(MiSession session, Guid vmId, string resultClass, Func<CimInstance, bool> filter, HashSet<string> before)
    {
        var added = RelatedSettings(session, vmId, resultClass)
            .Where(filter)
            .Where(s => !before.Contains(s["InstanceID"] as string ?? string.Empty))
            .ToList();
        return added.Count == 1
            ? added[0]
            : throw new HyperWardException(
                ErrorCode.BackendFailure,
                $"AddResourceSettings reported success, but {added.Count} new {resultClass} settings are associated with the VM, where one was expected.");
    }

    /// <summary>Msvm_VirtualSystemManagementService.AddResourceSettings with one embedded resource setting.</summary>
    private static void AddResource(MiApplication app, MiSession session, MiInstance service, MiInstance vssd, string xml, string what)
    {
        using var parameters = app.NewParameterSet();
        parameters.AddReference("AffectedConfiguration", vssd);
        parameters.AddStringArray("ResourceSettings", [xml]);
        WaitForMethod(session, session.Invoke(Ns, service, "AddResourceSettings", parameters), what, MethodFamily.Management);
    }

    /// <summary>
    /// Msvm_VirtualSystemManagementService.RemoveResourceSettings: the ResourceSettings parameter is an array of references
    /// (Microsoft's page), sent with nativecim's AddReferenceArray. Each reference is the setting looked up again by InstanceID,
    /// the way the services and VMs passed to AddReference elsewhere in this backend are queried. Verified on a host 2026-12-12
    /// (docs/real-host-verification.md: steps S2.08, S3.11 and X10): Hyper-V accepts a queried instance as a reference element,
    /// for the settings of a VM that is off. Every caller sends one element; a longer array has not been sent.
    /// </summary>
    private static void RemoveResources(MiApplication app, MiSession session, MiInstance service, IReadOnlyList<CimInstance> settings, string what)
    {
        var targets = new List<MiInstance>();
        try
        {
            foreach (var setting in settings)
            {
                var found = session.QueryOwned(
                    Ns, $"SELECT * FROM {setting.ClassName} WHERE InstanceID = '{WqlString(setting["InstanceID"] as string ?? string.Empty)}'");
                targets.AddRange(found);
                if (found.Count != 1)
                {
                    throw new HyperWardException(
                        ErrorCode.BackendFailure, $"{what}: {found.Count} {setting.ClassName} settings match {setting["InstanceID"]}, where one was expected.");
                }
            }

            using var parameters = app.NewParameterSet();
            parameters.AddReferenceArray("ResourceSettings", targets);
            WaitForMethod(session, session.Invoke(Ns, service, "RemoveResourceSettings", parameters), what, MethodFamily.Management);
        }
        finally
        {
            foreach (var t in targets)
            {
                t.Dispose();
            }
        }
    }

    /// <summary>
    /// A CIM-XML embedded instance, written by hand because a new nativecim instance carries no schema. A property whose type is
    /// "string[]" is written as a one-element array. Unverified: that Hyper-V accepts these few properties without the rest of
    /// the pool's default setting that Microsoft's samples clone.
    /// </summary>
    private static string ResourceXml(string className, params (string Name, string Type, string Value)[] properties)
    {
        var xml = new StringBuilder($"<INSTANCE CLASSNAME=\"{className}\">");
        foreach (var (name, type, value) in properties)
        {
            var escaped = SecurityElement.Escape(value);
            xml.Append(type == "string[]"
                ? $"<PROPERTY.ARRAY NAME=\"{name}\" TYPE=\"string\"><VALUE.ARRAY><VALUE>{escaped}</VALUE></VALUE.ARRAY></PROPERTY.ARRAY>"
                : $"<PROPERTY NAME=\"{name}\" TYPE=\"{type}\"><VALUE>{escaped}</VALUE></PROPERTY>");
        }

        return xml.Append("</INSTANCE>").ToString();
    }

    /// <summary>The object path of a setting, in the form Microsoft's samples get from a ManagementObject: host, namespace, class, key.</summary>
    private static string SettingPath(CimInstance setting) =>
        CimPath(setting.ClassName, "InstanceID=" + QuoteKey(setting["InstanceID"] as string ?? string.Empty));

    private static string CimPath(string className, string keys) => $"\\\\.\\{Ns.Replace('/', '\\')}:{className}.{keys}";

    /// <summary>A WMI path key value: quoted, with backslash and quote escaped by a backslash.</summary>
    private static string QuoteKey(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
