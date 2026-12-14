using HyperWard.Core;
using NativeCim;
using NativeCim.Interop;

namespace HyperWard.Wmi;

/// <summary>
/// Changing a VM's settings and the host's enhanced session mode. Written from Microsoft's method pages and the
/// settings code that creates a VM; none of it has run against Hyper-V. The unverified points are that an omitted property
/// in a ModifySystemSettings instance is left alone, that processors change through ModifyResourceSettings like memory,
/// that ModifyServiceSettings accepts EnhancedSessionModeEnabled, and whether the transport type can change on a running VM.
/// </summary>
public sealed partial class WmiBackend
{
    /// <inheritdoc />
    public VmSettings ModifyVm(Guid vmId, VmPatch patch)
    {
        if (patch.Tpm is false)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A virtual TPM is not turned off here.");
        }

        var templateId = patch.SecureBootTemplate is { } word ? _templates.IdOf(word) : (Guid?)null;
        var bootProtocol = patch.NetworkBootProtocol is { } protocolWord ? NetworkBootProtocolCode(protocolWord) : (ushort?)null;
        var bootOrder = patch.BootOrder is { } orderWords ? BootOrderCodes(orderWords) : null;
        WithVm(vmId, (app, session, vm, service) =>
        {
            var state = VmMapper.MapState(Convert.ToUInt16(vm.Snapshot()["EnabledState"] ?? (ushort)0));
            var needsOff = patch.MemoryMb is not null || patch.Processors is not null || patch.SecureBoot is not null
                || templateId is not null || patch.Tpm is not null || bootProtocol is not null || bootOrder is not null;
            if (needsOff && state != VmState.Off)
            {
                throw new HyperWardException(
                    ErrorCode.InvalidState, $"Memory, processors, secure boot, a secure boot template, a TPM, a network boot protocol and a boot order change only on a VM that is Off, and this one is {state}.");
            }

            if (bootProtocol is not null || bootOrder is not null)
            {
                using var realizedForBoot = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
                var bootGeneration = VmMapper.ParseGeneration(realizedForBoot.Snapshot()["VirtualSystemSubType"] as string);
                if (bootProtocol is not null && bootGeneration == 1)
                {
                    throw new HyperWardException(ErrorCode.InvalidArgument, "A network boot protocol is a generation 2 setting.");
                }

                if (bootOrder is not null && bootGeneration != 1)
                {
                    throw new HyperWardException(
                        bootGeneration == 2 ? ErrorCode.NotImplemented : ErrorCode.BackendFailure,
                        bootGeneration == 2 ? BootDevices.Generation2Unconfirmed : "The host did not report the VM's generation, so a boot order is not written.");
                }

                ModifyFirmwareSettings(app, session, service, (string)realizedForBoot.Snapshot()["InstanceID"]!, bootProtocol, bootOrder);
            }

            if (patch.SecureBoot is not null || templateId is not null || patch.Tpm is not null)
            {
                using var realizedForGeneration = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
                if (VmMapper.ParseGeneration(realizedForGeneration.Snapshot()["VirtualSystemSubType"] as string) == 1)
                {
                    throw new HyperWardException(
                        ErrorCode.InvalidArgument, patch.Tpm is not null ? "A virtual TPM is a generation 2 setting." : "Secure boot is a generation 2 setting.");
                }
            }

            if (patch.MemoryMb is { } memory)
            {
                MakeMemoryStatic(app, session, service, vmId);
                ModifyResource(app, session, service, vmId, "Msvm_MemorySettingData", (ulong)memory, "set memory");
            }

            if (patch.Processors is { } processors)
            {
                ModifyResource(app, session, service, vmId, "Msvm_ProcessorSettingData", (ulong)processors, "set processors");
            }

            if (patch.SecureBoot is not null || templateId is not null || patch.EnhancedSessionTransport is not null)
            {
                using var realized = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
                using var change = app.NewInstance("Msvm_VirtualSystemSettingData");
                using var parameters = app.NewParameterSet();
                change.AddString("InstanceID", (string)realized.Snapshot()["InstanceID"]!);
                if (patch.SecureBoot is { } secureBoot)
                {
                    change.AddBoolean("SecureBootEnabled", secureBoot);
                }

                if (templateId is { } template)
                {
                    change.AddString("SecureBootTemplateId", template.ToString("D"));
                }

                if (patch.EnhancedSessionTransport is { } transport)
                {
                    // 0 is VMBus Pipe and 1 is Hyper-V Socket (Microsoft's Msvm_VirtualSystemSettingData page).
                    change.AddUInt16("EnhancedSessionTransportType", transport == "hvsocket" ? (ushort)1 : (ushort)0);
                }

                parameters.AddString("SystemSettings", change.ToCimXml(app));
                WaitForMethod(session, session.Invoke(Ns, service, "ModifySystemSettings", parameters), "modify vm", MethodFamily.Management);
            }

            if (templateId is { } pinned)
            {
                RequireTemplateApplied(session, vmId, pinned);
            }

            if (patch.Tpm is true)
            {
                EnableTpm(app, session, vmId);
            }

            return 0;
        });

        return GetVmSettings(vmId);
    }

    /// <summary>Msvm_VirtualSystemSettingData.NetworkBootPreferredProtocol: 4096 is IPv4 and 4097 is IPv6 (Microsoft's page).</summary>
    public static ushort NetworkBootProtocolCode(string word) => word switch
    {
        "ipv4" => 4096,
        "ipv6" => 4097,
        _ => throw new HyperWardException(ErrorCode.InvalidArgument, "A network boot protocol is one of ipv4, ipv6."),
    };

    /// <summary>The word for a NetworkBootPreferredProtocol value, or null for a value Microsoft's page does not list.</summary>
    public static string? NetworkBootProtocolWord(ushort code) => code switch { 4096 => "ipv4", 4097 => "ipv6", _ => null };

    /// <summary>
    /// The device codes of a boot order that must be four distinct values (Microsoft's BootOrder page: each of the four set, none
    /// the same as another), or InvalidArgument.
    /// </summary>
    public static IReadOnlyList<ushort> BootOrderCodes(IReadOnlyList<string> words)
    {
        var codes = new List<ushort>();
        foreach (var word in words)
        {
            if (!BootDevices.TryCodeOfReported(word, out var code))
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, $"Unknown boot device '{word}'. Known: {BootDevices.Known}.");
            }

            codes.Add(code);
        }

        if (codes.Count != BootDevices.Slots || codes.Distinct().Count() != BootDevices.Slots)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A boot order is four distinct devices.");
        }

        return codes;
    }

    /// <summary>
    /// The embedded Msvm_VirtualSystemSettingData that changes the preferred network boot protocol and the generation 1 boot order,
    /// as CIM-XML written by hand: nativecim has no uint16-array writer, and the other embedded settings here are hand-written
    /// too. Either value may be left out. Public only so that its form can be tested without Hyper-V.
    /// </summary>
    public static string FirmwareXml(string instanceId, ushort? protocol, IReadOnlyList<ushort>? bootOrder)
    {
        var xml = new System.Text.StringBuilder("<INSTANCE CLASSNAME=\"Msvm_VirtualSystemSettingData\">");
        xml.Append($"<PROPERTY NAME=\"InstanceID\" TYPE=\"string\"><VALUE>{System.Security.SecurityElement.Escape(instanceId)}</VALUE></PROPERTY>");
        if (protocol is { } p)
        {
            xml.Append($"<PROPERTY NAME=\"NetworkBootPreferredProtocol\" TYPE=\"uint16\"><VALUE>{p}</VALUE></PROPERTY>");
        }

        if (bootOrder is not null)
        {
            xml.Append("<PROPERTY.ARRAY NAME=\"BootOrder\" TYPE=\"uint16\"><VALUE.ARRAY>");
            foreach (var code in bootOrder)
            {
                xml.Append($"<VALUE>{code}</VALUE>");
            }

            xml.Append("</VALUE.ARRAY></PROPERTY.ARRAY>");
        }

        return xml.Append("</INSTANCE>").ToString();
    }

    private static void ModifyFirmwareSettings(
        MiApplication app, MiSession session, MiInstance service, string instanceId, ushort? protocol, IReadOnlyList<ushort>? bootOrder)
    {
        using var parameters = app.NewParameterSet();
        parameters.AddString("SystemSettings", FirmwareXml(instanceId, protocol, bootOrder));
        WaitForMethod(session, session.Invoke(Ns, service, "ModifySystemSettings", parameters), "modify boot settings", MethodFamily.Management);
    }

    private static void ModifyResource(MiApplication app, MiSession session, MiInstance service, Guid vmId, string className, ulong quantity, string what)
    {
        using var setting = FindRealizedSettings(session, className, vmId, exact: false);
        using var parameters = app.NewParameterSet();
        setting.SetUInt64("VirtualQuantity", quantity);
        parameters.AddStringArray("ResourceSettings", [setting.ToCimXml(app)]);
        WaitForMethod(session, session.Invoke(Ns, service, "ModifyResourceSettings", parameters), what, MethodFamily.Management);
    }

    /// <inheritdoc />
    public void DeleteVm(Guid vmId) => WithVm(vmId, (app, session, vm, service) =>
    {
        var state = VmMapper.MapState(Convert.ToUInt16(vm.Snapshot()["EnabledState"] ?? (ushort)0));
        if (state is not (VmState.Off or VmState.Saved))
        {
            throw new HyperWardException(ErrorCode.InvalidState, $"A VM is deleted only when it is Off or Saved, and this one is {state}.");
        }

        // DestroySystem is the same call that removes a VM the create path made. Unverified: that it removes a VM with
        // checkpoints, and that it leaves every disk file in place.
        using var parameters = app.NewParameterSet();
        parameters.AddReference("AffectedSystem", vm);
        WaitForMethod(session, session.Invoke(Ns, service, "DestroySystem", parameters), "delete vm", MethodFamily.Management);
        return 0;
    });

    /// <inheritdoc />
    public HostSettings GetHostSettings() => Run((_, session) =>
    {
        var found = session.QueryInstances(
            Ns, "SELECT EnhancedSessionModeEnabled, DefaultVirtualHardDiskPath FROM Msvm_VirtualSystemManagementServiceSettingData");
        if (found.Count == 0)
        {
            throw new HyperWardException(
                ErrorCode.AccessDenied,
                "Msvm_VirtualSystemManagementServiceSettingData is not visible. Run elevated or as a member of Hyper-V Administrators.");
        }

        return new HostSettings(found[0]["EnhancedSessionModeEnabled"] is true, found[0]["DefaultVirtualHardDiskPath"] as string);
    });

    /// <inheritdoc />
    public HostSettings SetHostSettings(HostPatch patch)
    {
        Run((app, session) =>
        {
            var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualSystemManagementService");
            var current = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualSystemManagementServiceSettingData");
            try
            {
                if (services.Count == 0 || current.Count == 0)
                {
                    throw new HyperWardException(
                        ErrorCode.AccessDenied,
                        "Msvm_VirtualSystemManagementService is not visible. Run elevated or as a member of Hyper-V Administrators.");
                }

                // Only the setting's identity and the one property to change. Unverified: that ModifyServiceSettings accepts it.
                using var change = app.NewInstance("Msvm_VirtualSystemManagementServiceSettingData");
                using var parameters = app.NewParameterSet();
                change.AddString("InstanceID", (string)current[0].Snapshot()["InstanceID"]!);
                change.AddBoolean("EnhancedSessionModeEnabled", patch.EnhancedSessionMode ?? false);
                parameters.AddString("SettingData", change.ToCimXml(app));
                WaitForMethod(session, session.Invoke(Ns, services[0], "ModifyServiceSettings", parameters), "set enhanced session mode", FamilyOf("ModifyServiceSettings"));
                return 0;
            }
            finally
            {
                foreach (var s in services.Concat(current))
                {
                    s.Dispose();
                }
            }
        });

        return GetHostSettings();
    }
}
