namespace HyperWard.Core;

/// <summary>
/// Changing a VM's settings and the host's enhanced session mode, with their checks, in the order every caller (the C
/// ABI and the broker) must run them: the tier on the VM, then the patch's shape and the policy's caps, then the backend,
/// then a check that the host applied what was asked.
/// </summary>
public static class ConfigOperations
{
    private static readonly string[] Transports = ["vmbus", "hvsocket"];
    private static readonly string[] NetworkBootProtocols = ["ipv4", "ipv6"];

    /// <summary>
    /// Creates a powered-off VM. Provision, naming no VM, so a VM scope refuses it. The count check and the creation happen
    /// under one lock so parallel requests cannot exceed the VM cap. The C ABI and the broker both call this.
    /// </summary>
    public static VmInfo CreateVm(Policy policy, IHyperVBackend backend, CreateVmRequest request)
    {
        policy.Require(Tier.Provision, null, "create_vm");
        ProvisionRules.ValidateCreate(request, policy.Limits);
        VmInfo created;
        lock (ProvisionRules.CreateGate)
        {
            ProvisionRules.RequireRoomForAnotherVm(backend.ListVms().Count, policy.Limits);
            created = backend.CreateVm(request);
        }

        if (request.Tpm is true || request.SecureBootTemplate is not null)
        {
            var after = backend.GetVmSettings(created.Id);
            var missed = new List<string>();
            if (request.Tpm is true && after.Tpm != true)
            {
                missed.Add($"tpm is {after.Tpm?.ToString() ?? "unreported"}");
            }

            if (request.SecureBootTemplate is { } template && after.SecureBootTemplate != template)
            {
                missed.Add($"secure_boot_template is {after.SecureBootTemplate ?? "unreported"}");
            }

            if (missed.Count > 0)
            {
                throw new HyperWardException(
                    ErrorCode.BackendFailure,
                    $"VM {created.Id:D} was created but the host did not apply all of what was asked: {string.Join(", ", missed)}. Look at it with get_vm_settings.");
            }
        }

        return created;
    }

    /// <summary>
    /// Changes the fields the patch names and returns the settings read back from the host. A field that did not take effect
    /// is reported as a failure rather than as success. Provision, on the VM.
    /// </summary>
    public static VmSettings ModifyVm(Policy policy, IHyperVBackend backend, Guid vm, VmPatch patch)
    {
        policy.Require(Tier.Provision, vm, "vm_modify");
        Validate(patch, policy.Limits);
        IReadOnlyList<string>? bootOrder = null;
        if (patch.Tpm is true || patch.SecureBootTemplate is not null || patch.NetworkBootProtocol is not null || patch.BootOrder is not null)
        {
            // Checked here as well as in the backend, so every backend refuses the same cases the same way.
            var before = backend.GetVmSettings(vm);
            if ((patch.Tpm is true || patch.SecureBootTemplate is not null) && before.Generation == 1)
            {
                throw new HyperWardException(
                    ErrorCode.InvalidArgument, patch.Tpm is true ? "A virtual TPM is a generation 2 setting." : "Secure boot is a generation 2 setting.");
            }

            if (patch.NetworkBootProtocol is not null && before.Generation == 1)
            {
                throw new HyperWardException(
                    ErrorCode.InvalidArgument,
                    "network_boot_protocol is a generation 2 setting: Microsoft's generation page gives IPv4 and IPv6 network boot to generation 2 only, and a generation 1 VM boots from a legacy adapter over IPv4.");
            }

            if (patch.BootOrder is not null && before.Generation == 2)
            {
                throw new HyperWardException(ErrorCode.NotImplemented, BootDevices.Generation2Unconfirmed);
            }

            if (before.State != VmState.Off)
            {
                throw new HyperWardException(
                    ErrorCode.InvalidState,
                    $"A TPM, a secure boot template, a network boot protocol and a boot order change only on a VM that is Off, and this one is {before.State}.");
            }

            if (patch.BootOrder is { } requested)
            {
                bootOrder = BootDevices.Merge(before.BootOrder, BootDevices.Canonical(requested));
                patch = patch with { BootOrder = bootOrder };
            }
        }

        var after = backend.ModifyVm(vm, patch);
        var missed = new List<string>();
        if (patch.MemoryMb is { } memory && after.MemoryMb != memory)
        {
            missed.Add($"memory_mb is {after.MemoryMb}");
        }

        if (patch.Processors is { } processors && after.ProcessorCount != processors)
        {
            missed.Add($"processors is {after.ProcessorCount}");
        }

        if (patch.SecureBoot is { } secureBoot && after.SecureBoot != secureBoot)
        {
            missed.Add($"secure_boot is {after.SecureBoot?.ToString() ?? "unreported"}");
        }

        if (patch.SecureBootTemplate is { } secureBootTemplate && after.SecureBootTemplate != secureBootTemplate)
        {
            missed.Add($"secure_boot_template is {after.SecureBootTemplate ?? "unreported"}");
        }

        if (patch.Tpm is true && after.Tpm != true)
        {
            missed.Add($"tpm is {after.Tpm?.ToString() ?? "unreported"}");
        }

        if (patch.EnhancedSessionTransport is { } transport && after.EnhancedSessionTransport != transport)
        {
            missed.Add($"enhanced_session_transport is {after.EnhancedSessionTransport ?? "unreported"}");
        }

        if (patch.NetworkBootProtocol is { } protocol && after.NetworkBootProtocol != protocol)
        {
            missed.Add($"network_boot_protocol is {after.NetworkBootProtocol ?? "unreported"}");
        }

        if (bootOrder is not null && !(after.BootOrder?.SequenceEqual(bootOrder, StringComparer.Ordinal) ?? false))
        {
            missed.Add($"boot_order is {(after.BootOrder is null ? "unreported" : string.Join(",", after.BootOrder))}");
        }

        if (missed.Count > 0)
        {
            throw new HyperWardException(
                ErrorCode.BackendFailure, $"The host accepted the change but did not apply all of it: {string.Join(", ", missed)}.");
        }

        return after;
    }

    /// <summary>
    /// Deletes a VM and its configuration. Destructive, on the VM, checked before the VM is looked up. The caller must pass the
    /// VM's current name as a confirmation (case-sensitive), so a wrong id in hand does not delete a different VM; that check is
    /// here, not in a wrapper, because a wrapper's check is skippable. A running, paused or otherwise busy VM is refused:
    /// turning it off is a separate call under its own tier. Disk files are not deleted.
    /// </summary>
    public static void DeleteVm(Policy policy, IHyperVBackend backend, Guid vm, string? confirmName)
    {
        policy.Require(Tier.Destructive, vm, "vm_delete");
        if (string.IsNullOrEmpty(confirmName))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "Deleting a VM needs confirm_name: the VM's current name, copied exactly (case included) from list_vms.");
        }

        var current = backend.ListVms().FirstOrDefault(v => v.Id == vm)
            ?? throw new HyperWardException(ErrorCode.NotFound, $"No VM {vm}. list_vms shows the VMs that exist.");
        if (!string.Equals(current.Name, confirmName, StringComparison.Ordinal))
        {
            throw new HyperWardException(
                ErrorCode.InvalidArgument, $"confirm_name does not match the current name of VM {vm}; nothing was deleted. Read the name from list_vms and pass it exactly, case included.");
        }

        if (current.State is not (VmState.Off or VmState.Saved))
        {
            throw new HyperWardException(
                ErrorCode.InvalidState, $"A VM is deleted only when it is Off or Saved, and this one is {current.State}. Turn it off first.");
        }

        backend.DeleteVm(vm);
    }

    /// <summary>Reads the host's settings. Read.</summary>
    public static HostSettings GetHost(Policy policy, IHyperVBackend backend)
    {
        policy.Require(Tier.Read, null, "host_get");
        return backend.GetHostSettings();
    }

    /// <summary>
    /// Changes the host's enhanced session mode, which applies to every VM including ones outside any scope, so it names no VM
    /// and a VM scope refuses it. Provision.
    /// </summary>
    public static HostSettings SetHost(Policy policy, IHyperVBackend backend, HostPatch patch)
    {
        policy.Require(Tier.Provision, null, "host_set");
        if (patch.EnhancedSessionMode is not { } enabled)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A host patch names enhanced_session_mode.");
        }

        var after = backend.SetHostSettings(patch);
        return after.EnhancedSessionMode == enabled
            ? after
            : throw new HyperWardException(
                ErrorCode.BackendFailure, $"The host accepted the change but enhanced_session_mode is {after.EnhancedSessionMode}.");
    }

    private static void Validate(VmPatch patch, PolicyLimits limits)
    {
        if (patch.MemoryMb is null && patch.Processors is null && patch.SecureBoot is null
            && patch.SecureBootTemplate is null && patch.EnhancedSessionTransport is null && patch.Tpm is null
            && patch.NetworkBootProtocol is null && patch.BootOrder is null)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A patch changes at least one field.");
        }

        if (patch.MemoryMb is { } memory)
        {
            if (memory < 32)
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, "Memory must be at least 32 MB.");
            }

            if (memory > limits.MemoryMb)
            {
                throw new HyperWardException(
                    ErrorCode.PolicyDenied, $"Policy denies vm_modify: {memory} MB is over the limit of {limits.MemoryMb} MB. Ask for {limits.MemoryMb} MB or less; only the operator can raise the limit.");
            }
        }

        if (patch.Processors is { } processors)
        {
            if (processors < 1)
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, "There must be at least one processor.");
            }

            if (processors > limits.Processors)
            {
                throw new HyperWardException(
                    ErrorCode.PolicyDenied, $"Policy denies vm_modify: {processors} processors is over the limit of {limits.Processors}. Ask for {limits.Processors} or fewer; only the operator can raise the limit.");
            }
        }

        if (patch.SecureBootTemplate is { } template && !ProvisionRules.SecureBootTemplates.Contains(template))
        {
            throw new HyperWardException(
                ErrorCode.InvalidArgument,
                $"Unknown secure boot template '{template}'. Known: {string.Join(", ", ProvisionRules.SecureBootTemplates)}.");
        }

        if (patch.Tpm is false)
        {
            throw new HyperWardException(
                ErrorCode.InvalidArgument, "A virtual TPM is not turned off here: whatever the guest sealed to it (BitLocker keys, for one) would be lost. Leave tpm out to change nothing.");
        }

        if (patch.Tpm is true)
        {
            ProvisionRules.RequireTpmAllowed(limits, "vm_modify");
        }

        if (patch.EnhancedSessionTransport is { } transport && !Transports.Contains(transport))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"An enhanced session transport is one of {string.Join(", ", Transports)}.");
        }

        if (patch.NetworkBootProtocol is { } protocol && !NetworkBootProtocols.Contains(protocol))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"A network boot protocol is one of {string.Join(", ", NetworkBootProtocols)}.");
        }

        if (patch.BootOrder is { } bootOrder)
        {
            BootDevices.Canonical(bootOrder);
        }
    }
}
