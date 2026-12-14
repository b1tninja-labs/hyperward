using HyperWard.Core;
using NativeCim;
using NativeCim.Interop;

namespace HyperWard.Wmi;

/// <summary>
/// Provisioning: creating a VM and reading its settings back. docs/provision-design.md marks which
/// parts of this sequence were verified against Microsoft's pages and which are still to be settled
/// on a real host. Nothing here has run against Hyper-V yet.
/// </summary>
public sealed partial class WmiBackend
{
    /// <inheritdoc />
    public VmInfo CreateVm(CreateVmRequest request)
    {
        // The template ids are the host's and are not on Microsoft's page, so a word with no pinned id is refused here,
        // before anything is created.
        var templateId = request.SecureBootTemplate is { } word ? _templates.IdOf(word) : (Guid?)null;

        // Best effort and racy: two callers could both pass. It stops an agent making a twin of its own VM, which would
        // make every later by-name call ambiguous.
        if (ListVms().Any(v => string.Equals(v.Name, request.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new HyperWardException(ErrorCode.AlreadyExists, $"A VM named '{request.Name}' already exists.");
        }

        return Run((app, session) =>
        {
            var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualSystemManagementService");
            try
            {
                if (services.Count == 0)
                {
                    throw new HyperWardException(
                        ErrorCode.AccessDenied,
                        "Msvm_VirtualSystemManagementService is not visible. Run elevated or as a member of Hyper-V Administrators.");
                }

                // Whatever DefineSystem made before a failure (a job that timed out, a lookup that found two rows) is removed:
                // only VMs with this name that did not exist before, so another VM is never touched.
                var namedBefore = VmIdsNamed(session, request.Name);
                Guid vmId;
                try
                {
                    vmId = DefineVm(app, session, services[0], request);
                }
                catch (Exception defineFailure)
                {
                    throw AfterCleanup(
                        defineFailure,
                        () =>
                        {
                            foreach (var stray in VmIdsNamed(session, request.Name).Except(namedBefore))
                            {
                                DestroyVm(app, session, services[0], stray);
                            }
                        });
                }

                try
                {
                    ConfigureNewVm(app, session, services[0], vmId, request, templateId);
                }
                catch (Exception ex)
                {
                    // A half-defined VM is worse than none. Remove it, and say so if that fails too.
                    try
                    {
                        DestroyVm(app, session, services[0], vmId);
                    }
                    catch (Exception cleanup)
                    {
                        throw new HyperWardException(
                            ex is HyperWardException h ? h.Code : ErrorCode.BackendFailure,
                            $"{ex.Message} The VM {vmId:D} was created and could not be removed: {cleanup.Message}");
                    }

                    throw;
                }

                return new VmInfo(vmId, request.Name, VmState.Off, request.Generation, 0, 0);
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

    /// <inheritdoc />
    public VmSettings GetVmSettings(Guid vmId) => WithVm(vmId, (_, session, vm, _) =>
    {
        var system = vm.Snapshot();
        var name = system["ElementName"] as string ?? string.Empty;
        var state = VmMapper.MapState(Convert.ToUInt16(system["EnabledState"] ?? (ushort)0));

        using var realized = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
        var vssd = realized.Snapshot();
        var generation = VmMapper.ParseGeneration(vssd["VirtualSystemSubType"] as string);

        using var memory = FindRealizedSettings(session, "Msvm_MemorySettingData", vmId, exact: false);
        using var processor = FindRealizedSettings(session, "Msvm_ProcessorSettingData", vmId, exact: false);

        // Secure boot is a generation 2 property; on generation 1 it does not exist, so report none rather than false.
        bool? secureBoot = generation == 2 && vssd["SecureBootEnabled"] is bool enabled ? enabled : null;
        string? transport = vssd["EnhancedSessionTransportType"] is { } t
            ? Convert.ToUInt16(t) switch { 0 => "vmbus", 1 => "hvsocket", _ => null }
            : null;
        return new VmSettings(
            vmId,
            name,
            state,
            generation,
            Convert.ToInt64(memory.Snapshot()["VirtualQuantity"] ?? 0L),
            Convert.ToInt32(processor.Snapshot()["VirtualQuantity"] ?? 0),
            secureBoot,
            generation == 2 ? _templates.WordOf(vssd["SecureBootTemplateId"] as string) : null,
            transport,
            generation == 2 ? ReadTpmEnabled(session, vmId) : null,
            generation == 2 && vssd["NetworkBootPreferredProtocol"] is { } protocol ? NetworkBootProtocolWord(Convert.ToUInt16(protocol)) : null,
            generation == 1 ? ReadBootOrder(vssd["BootOrder"]) : null);
    });

    /// <summary>The BootOrder array as device words, or null if the host gave no array. Public only so its reading can be tested without Hyper-V.</summary>
    public static IReadOnlyList<string>? ReadBootOrder(object? value) =>
        value is System.Collections.IEnumerable codes and not string
            ? [.. codes.Cast<object>().Select(code => BootDevices.NameOf(Convert.ToUInt16(code)))]
            : null;

    /// <summary>
    /// The VM's name as the host reports it, or null when no VM has that id. Read over WMI so that a caller which has only a
    /// GUID (the key protector provisioner) does not have to be given the name: the id is a parsed Guid in "D" format, so it
    /// cannot carry query syntax.
    /// </summary>
    internal static string? VmNameOf(Guid vmId) => Run((_, session) =>
    {
        var found = session.QueryInstances(
            Ns, $"SELECT ElementName FROM Msvm_ComputerSystem WHERE Name = '{vmId:D}' AND Caption = 'Virtual Machine'");
        return found.Count == 1 ? found[0]["ElementName"] as string : null;
    });

    private static List<Guid> VmIdsNamed(MiSession session, string name) =>
        [.. session.QueryInstances(Ns, $"SELECT Name FROM Msvm_ComputerSystem WHERE ElementName = '{WqlString(name)}' AND Caption = 'Virtual Machine'")
            .Select(i => Guid.TryParse(i["Name"] as string, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)];

    /// <summary>Runs the cleanup for a failure and returns the exception to throw: the original, or one that says the cleanup failed too.</summary>
    private static Exception AfterCleanup(Exception failure, Action cleanup)
    {
        try
        {
            cleanup();
            return failure;
        }
        catch (Exception cleanupFailure)
        {
            return new HyperWardException(
                failure is HyperWardException h ? h.Code : ErrorCode.BackendFailure,
                $"{failure.Message} What it left behind could not be removed: {cleanupFailure.Message}");
        }
    }

    private static Guid DefineVm(MiApplication app, MiSession session, MiInstance service, CreateVmRequest request)
    {
        using var settings = app.NewInstance("Msvm_VirtualSystemSettingData");
        settings.AddString("ElementName", request.Name);

        // Unverified: Microsoft lists VirtualSystemSubType as read-only, but the spike defined a generation 2 VM with it.
        settings.AddString("VirtualSystemSubType", $"Microsoft:Hyper-V:SubType:{request.Generation}");
        using var parameters = app.NewParameterSet();
        parameters.AddString("SystemSettings", settings.ToCimXml(app));
        var output = session.Invoke(Ns, service, "DefineSystem", parameters);

        // A synchronous DefineSystem returns the VM; a job's result is only reachable by looking the VM up afterwards.
        var direct = (output["ResultingSystem"] as CimInstance)?["Name"] as string;
        WaitForMethod(session, output, "create_vm", MethodFamily.Management);
        if (Guid.TryParse(direct, out var id))
        {
            return id;
        }

        var found = session.QueryInstances(
            Ns, $"SELECT Name FROM Msvm_ComputerSystem WHERE ElementName = '{WqlString(request.Name)}' AND Caption = 'Virtual Machine'");
        return found.Count == 1 && Guid.TryParse(found[0]["Name"] as string, out var byName)
            ? byName
            : throw new HyperWardException(ErrorCode.BackendFailure, "The VM was defined but could not be found afterwards.");
    }

    /// <summary>
    /// Turns dynamic memory off. A host may define a VM with it on and a maximum of 1 TB (one did, 2026-12-12), and the memory
    /// limit is only a limit if the size asked for is all the VM can have. Sent as its own change, naming only the setting and
    /// this property; call it before reading the setting to change its size, or the old value is written back.
    /// </summary>
    private static void MakeMemoryStatic(MiApplication app, MiSession session, MiInstance service, Guid vmId)
    {
        using var memory = FindRealizedSettings(session, "Msvm_MemorySettingData", vmId, exact: false);
        var current = memory.Snapshot();
        if (current["DynamicMemoryEnabled"] is not true)
        {
            return;
        }

        using var change = app.NewInstance("Msvm_MemorySettingData");
        change.AddString("InstanceID", (string)current["InstanceID"]!);
        change.AddBoolean("DynamicMemoryEnabled", false);
        using var parameters = app.NewParameterSet();
        parameters.AddStringArray("ResourceSettings", [change.ToCimXml(app)]);
        WaitForMethod(session, session.Invoke(Ns, service, "ModifyResourceSettings", parameters), "turn off dynamic memory", MethodFamily.Management);
    }

    private void ConfigureNewVm(MiApplication app, MiSession session, MiInstance service, Guid vmId, CreateVmRequest request, Guid? templateId)
    {
        // Memory first, as the spike did: ModifyResourceSettings with the memory setting's VirtualQuantity (megabytes).
        MakeMemoryStatic(app, session, service, vmId);
        using (var memory = FindRealizedSettings(session, "Msvm_MemorySettingData", vmId, exact: false))
        using (var parameters = app.NewParameterSet())
        {
            memory.SetUInt64("VirtualQuantity", (ulong)request.MemoryMb);
            parameters.AddStringArray("ResourceSettings", [memory.ToCimXml(app)]);
            WaitForMethod(session, session.Invoke(Ns, service, "ModifyResourceSettings", parameters), "set memory", MethodFamily.Management);
        }

        // Processors: the same method on the processor setting. Unverified, but the same shape as memory.
        using (var processor = FindRealizedSettings(session, "Msvm_ProcessorSettingData", vmId, exact: false))
        using (var parameters = app.NewParameterSet())
        {
            processor.SetUInt64("VirtualQuantity", (ulong)request.ProcessorCount);
            parameters.AddStringArray("ResourceSettings", [processor.ToCimXml(app)]);
            WaitForMethod(session, session.Invoke(Ns, service, "ModifyResourceSettings", parameters), "set processors", MethodFamily.Management);
        }

        if (request.SecureBoot is not null || templateId is not null)
        {
            // Only the setting's identity and the properties to change. Unverified: that omitted properties stay as they are.
            using var realized = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
            using var change = app.NewInstance("Msvm_VirtualSystemSettingData");
            using var parameters = app.NewParameterSet();
            change.AddString("InstanceID", (string)realized.Snapshot()["InstanceID"]!);
            if (request.SecureBoot is { } secureBoot)
            {
                change.AddBoolean("SecureBootEnabled", secureBoot);
            }

            if (templateId is { } template)
            {
                change.AddString("SecureBootTemplateId", template.ToString("D"));
            }

            parameters.AddString("SystemSettings", change.ToCimXml(app));
            WaitForMethod(session, session.Invoke(Ns, service, "ModifySystemSettings", parameters), "set secure boot", MethodFamily.Management);
        }

        if (templateId is { } pinned)
        {
            RequireTemplateApplied(session, vmId, pinned);
        }

        // Last, so a failure above has not already made a key protector. A failure here removes the VM like any other.
        if (request.Tpm is true)
        {
            EnableTpm(app, session, vmId);
        }
    }

    private static void DestroyVm(MiApplication app, MiSession session, MiInstance service, Guid vmId)
    {
        var vms = session.QueryOwned(Ns, $"SELECT * FROM Msvm_ComputerSystem WHERE Name = '{vmId:D}'");
        try
        {
            if (vms.Count == 0)
            {
                return;
            }

            using var parameters = app.NewParameterSet();
            parameters.AddReference("AffectedSystem", vms[0]);
            WaitForMethod(session, session.Invoke(Ns, service, "DestroySystem", parameters), "remove the new VM", MethodFamily.Management);
        }
        finally
        {
            foreach (var v in vms)
            {
                v.Dispose();
            }
        }
    }

    /// <summary>
    /// An owned copy of the VM's realized setting of a class. The realized settings' InstanceIDs start with
    /// "Microsoft:" and the VM's GUID; the system setting is exactly that, and the device settings continue with a backslash.
    /// </summary>
    private static MiInstance FindRealizedSettings(MiSession session, string className, Guid vmId, bool exact)
    {
        var prefix = $"Microsoft:{vmId:D}";
        MiInstance? match = null;
        foreach (var candidate in session.QueryOwned(Ns, $"SELECT * FROM {className}"))
        {
            var id = candidate.Snapshot()["InstanceID"] as string;
            var fits = id is not null
                && (exact ? string.Equals(id, prefix, StringComparison.OrdinalIgnoreCase)
                          : id.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase));
            if (match is null && fits)
            {
                match = candidate;
            }
            else
            {
                candidate.Dispose();
            }
        }

        return match ?? throw new HyperWardException(ErrorCode.BackendFailure, $"No {className} for VM {vmId:D}.");
    }
}
