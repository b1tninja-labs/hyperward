namespace HyperWard.Core;

/// <summary>
/// Caps a provision-tier request may not exceed. Built-in defaults are conservative on purpose, so
/// a policy that grants provision cannot starve the host unless the operator raises them with
/// HYPERWARD_POLICY_LIMITS (for example "memory_mb=16384,processors=8,vms=20").
/// </summary>
/// <param name="MemoryMb">The most memory one VM may have, in megabytes. A VM made or resized here has that fixed size, not dynamic memory.</param>
/// <param name="Processors">The most virtual processors one VM may have.</param>
/// <param name="Vms">The most VMs that may exist on the host before another is created.</param>
/// <param name="DiskGb">The largest virtual disk one request may make, in gigabytes.</param>
/// <param name="AllowFixedDisks">Whether fixed-size disks may be made. A fixed disk writes its whole size at once, so it
/// is refused unless the operator names a <c>disk_gb</c> cap on purpose.</param>
/// <param name="AllowTpm">Whether a virtual TPM may be enabled. Off unless the operator writes <c>allow_tpm=1</c>: a TPM
/// adds a key protector (and, on the host, certificates) and makes a VM that cannot be moved or restored without them.</param>
public sealed record PolicyLimits(long MemoryMb, int Processors, int Vms, long DiskGb = 128, bool AllowFixedDisks = false, bool AllowTpm = false)
{
    /// <summary>The caps used when HYPERWARD_POLICY_LIMITS is not set.</summary>
    public static PolicyLimits Default { get; } = new(8192, 4, 20);

    /// <summary>Parses "memory_mb=N,processors=N,vms=N,disk_gb=N,allow_tpm=1". Unset keys keep the defaults; null or empty means all defaults.</summary>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.InvalidArgument"/> for an unknown key or a bad number.</exception>
    public static PolicyLimits Parse(string? text)
    {
        var result = Default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var part in text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = part.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || !long.TryParse(pair[1], out var value) || value < 1)
            {
                throw new HyperWardException(
                    ErrorCode.InvalidArgument, $"HYPERWARD_POLICY_LIMITS: '{part}' is not name=positive-number.");
            }

            var capped = (int)Math.Min(value, int.MaxValue);
            result = pair[0].ToLowerInvariant() switch
            {
                "memory_mb" => result with { MemoryMb = value },
                "processors" => result with { Processors = capped },
                "vms" => result with { Vms = capped },
                "disk_gb" => result with { DiskGb = value, AllowFixedDisks = true },
                "allow_tpm" => value == 1
                    ? result with { AllowTpm = true }
                    : throw new HyperWardException(ErrorCode.InvalidArgument, "HYPERWARD_POLICY_LIMITS: allow_tpm is allow_tpm=1; leave it out to refuse TPMs."),
                _ => throw new HyperWardException(
                    ErrorCode.InvalidArgument,
                    $"HYPERWARD_POLICY_LIMITS: unknown limit '{pair[0]}'. Known limits: memory_mb, processors, vms, disk_gb, allow_tpm."),
            };
        }

        return result;
    }
}

/// <summary>Request checks for VM creation that need no host: shape first, then policy limits.</summary>
public static class ProvisionRules
{
    /// <summary>The secure boot template words a request may name. Their ids are the host's, never ours.</summary>
    public static readonly IReadOnlyList<string> SecureBootTemplates = ["microsoft-windows", "microsoft-uefi-ca"];

    /// <summary>Checks a name: 1 to 100 characters, no control characters, not only whitespace.</summary>
    public static void ValidateName(string? name, string what)
    {
        // Format characters (bidi overrides, zero-width characters, the byte order mark) make look-alike names, and a
        // name with leading or trailing white space looks like another one.
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || name != name.Trim()
            || name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
        {
            throw new HyperWardException(
                ErrorCode.InvalidArgument,
                $"A {what} name is 1 to 100 characters with no control or invisible formatting characters, and no leading or trailing space.");
        }
    }

    /// <summary>
    /// Held around "count the VMs, then make one", so parallel creations cannot all see room under the VM cap. It covers
    /// one process; the broker and the in-process guard are each one process.
    /// </summary>
    public static readonly object CreateGate = new();

    /// <summary>
    /// Checks everything about a creation request that does not depend on the host: the shape,
    /// generation rules and the policy's caps. The VM-count cap needs the host and is checked by the caller.
    /// </summary>
    /// <exception cref="HyperWardException">
    /// <see cref="ErrorCode.InvalidArgument"/>, <see cref="ErrorCode.NotImplemented"/> or <see cref="ErrorCode.PolicyDenied"/>.
    /// </exception>
    public static void ValidateCreate(CreateVmRequest request, PolicyLimits limits)
    {
        ValidateName(request.Name, "VM");
        if (request.Generation is not (1 or 2))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "Generation must be 1 or 2.");
        }

        if (request.Generation == 1 && (request.SecureBoot is not null || request.SecureBootTemplate is not null))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "Secure boot is a generation 2 setting.");
        }

        if (request.Tpm is true)
        {
            if (request.Generation == 1)
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, "A virtual TPM is a generation 2 setting.");
            }

            RequireTpmAllowed(limits, "create_vm");
        }

        if (request.SecureBootTemplate is { } template && !SecureBootTemplates.Contains(template))
        {
            throw new HyperWardException(
                ErrorCode.InvalidArgument,
                $"Unknown secure boot template '{template}'. Known: {string.Join(", ", SecureBootTemplates)}.");
        }

        if (request.MemoryMb < 32 || request.ProcessorCount < 1)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "Memory must be at least 32 MB and there must be at least one processor.");
        }

        if (request.MemoryMb > limits.MemoryMb)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied, $"Policy denies create_vm: {request.MemoryMb} MB is over the limit of {limits.MemoryMb} MB. Ask for {limits.MemoryMb} MB or less; only the operator can raise the limit.");
        }

        if (request.ProcessorCount > limits.Processors)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied, $"Policy denies create_vm: {request.ProcessorCount} processors is over the limit of {limits.Processors}. Ask for {limits.Processors} or fewer; only the operator can raise the limit.");
        }
    }

    /// <summary>Refuses a TPM request unless the operator's policy limits allow TPMs.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.PolicyDenied"/>.</exception>
    public static void RequireTpmAllowed(PolicyLimits limits, string operation)
    {
        if (!limits.AllowTpm)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied, $"Policy denies {operation}: a virtual TPM needs allow_tpm=1 in HYPERWARD_POLICY_LIMITS, which only the operator can set.");
        }
    }

    /// <summary>Checks a new disk's kind and size against the shape rules and the policy's caps.</summary>
    /// <exception cref="HyperWardException">
    /// <see cref="ErrorCode.InvalidArgument"/>, <see cref="ErrorCode.NotImplemented"/> or <see cref="ErrorCode.PolicyDenied"/>.
    /// </exception>
    public static void ValidateNewDisk(long sizeGb, string? kind, PolicyLimits limits)
    {
        switch (kind)
        {
            case "dynamic":
            case "fixed":
                break;
            case "differencing":
                throw new HyperWardException(
                    ErrorCode.NotImplemented, "A differencing disk needs a parent: make it with create_vhd and a parent path, not as part of an attach.");
            default:
                throw new HyperWardException(ErrorCode.InvalidArgument, "A disk kind is \"dynamic\" or \"fixed\".");
        }

        if (sizeGb < 1)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A disk is at least 1 GB.");
        }

        if (sizeGb > limits.DiskGb)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied, $"Policy denies disk creation: {sizeGb} GB is over the limit of {limits.DiskGb} GB. Ask for {limits.DiskGb} GB or less; only the operator can raise the limit.");
        }

        if (kind == "fixed" && !limits.AllowFixedDisks)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied, "Policy denies disk creation: fixed disks write their whole size at once, so they need a disk_gb cap in HYPERWARD_POLICY_LIMITS.");
        }
    }

    /// <summary>
    /// Checks the shape of a differencing disk request: a parent, and no size of its own (the parent's size is the child's, so
    /// a number here would only mislead).
    /// </summary>
    public static void ValidateNewDifferencing(CreateVhdRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ParentPath))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A differencing disk needs a parent_path.");
        }

        if (request.SizeGb != 0)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A differencing disk is as large as its parent: leave size_gb at 0.");
        }
    }

    /// <summary>Checks the controller and slot of an attach request.</summary>
    public static void ValidateAttach(AttachDiskRequest request) => ValidateSlot(request.Controller, request.Location);

    /// <summary>The controller word and the slot of a drive, for a disk or a DVD drive.</summary>
    public static void ValidateSlot(string? controller, int? location)
    {
        if (controller is not (null or "scsi" or "ide"))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A controller is \"scsi\" or \"ide\".");
        }

        var most = controller == "ide" ? 1 : 63;
        if (location is < 0 || location > most)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"A location is 0 to {most} on that controller.");
        }
    }

    /// <summary>Refuses creation when the host already has as many VMs as the cap allows.</summary>
    public static void RequireRoomForAnotherVm(int existing, PolicyLimits limits, string operation = "create_vm")
    {
        if (existing >= limits.Vms)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied, $"Policy denies {operation}: the host already has {existing} VMs and the limit is {limits.Vms}.");
        }
    }
}
