namespace HyperWard.Core;

/// <summary>
/// Exporting and importing VMs, with their checks, in the order every caller (the C ABI and the broker) must run them.
/// Export: the tier on the VM, then the directory against the path policy and the file system, then the backend.
/// Import: the tier (no VM), the VM count, the definition's own path, then a planned VM is made and every storage path
/// it would attach is checked against the path policy before it is made real. A definition file is untrusted input: without
/// that last check it would be a way to attach any disk on the host while the policy looked only at the file's directory.
/// </summary>
public static class TransferOperations
{
    private static readonly string[] DefinitionExtensions = [".vmcx", ".xml", ".exp"];

    /// <summary>
    /// Exports a VM. Provision, on the VM; the target directory must be inside the policy's export roots
    /// (<see cref="Policy.ExportPaths"/>, never the attach roots) and must not exist. With no export roots, export is refused.
    /// Exporting copies a disk's contents wherever the roots allow, so those should be directories the caller cannot read; and
    /// because they never overlap the attach roots, what is exported cannot be attached back.
    /// </summary>
    public static ExportInfo Export(Policy policy, IHyperVBackend backend, Guid vm, ExportRequest request)
    {
        policy.Require(Tier.Provision, vm, "vm_export");
        var directory = policy.ExportPaths.RequireDirectory(request.Directory, "vm_export");
        if (Directory.Exists(directory) || File.Exists(directory))
        {
            throw new HyperWardException(ErrorCode.AlreadyExists, $"{directory} already exists, and nothing here exports over something.");
        }

        var info = backend.ExportVm(vm, request with { Directory = directory });
        return info with { DefinitionPath = DefinitionInside(policy, directory, info.DefinitionPath) };
    }

    /// <summary>
    /// The definition path a backend reported, if it may be returned: a well-formed path that, after links are followed, is under
    /// the directory just exported to and inside the export roots. Otherwise null; the export itself has already succeeded, so this
    /// never fails the call.
    /// </summary>
    private static string? DefinitionInside(Policy policy, string directory, string? definition)
    {
        if (definition is null)
        {
            return null;
        }

        try
        {
            var full = policy.ExportPaths.RequireDirectory(definition, "vm_export");
            return !full.Equals(directory, StringComparison.OrdinalIgnoreCase) && PathPolicy.IsUnder(full, directory) ? full : null;
        }
        catch (HyperWardException)
        {
            return null;
        }
    }

    /// <summary>
    /// Imports a VM from a definition. Provision, naming no VM, so a VM scope refuses it. The VM gets a new identity, and the
    /// planned VM is destroyed, not realized, if any file it would attach is outside the policy's directories.
    /// </summary>
    public static VmInfo Import(Policy policy, IHyperVBackend backend, ImportRequest request, IVhdInspector? inspector = null, IDiskOwnership? ownership = null, string? caller = null)
    {
        ownership ??= InMemoryDiskOwnership.ProcessWide;
        caller ??= DiskOperations.ProcessCaller;
        policy.Require(Tier.Provision, null, "vm_import");
        var (definition, definitionRoots) = RequireReadable(policy, request.DefinitionPath);
        if (!DefinitionExtensions.Any(e => definition.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"A definition file ends in {string.Join(", ", DefinitionExtensions[..^1])} or {DefinitionExtensions[^1]}.");
        }

        if (!File.Exists(definition))
        {
            throw new HyperWardException(ErrorCode.NotFound, $"{definition} does not exist.");
        }

        definitionRoots.RequireExistingFile(definition, "vm_import");
        string? snapshots = null;
        if (request.SnapshotFolder is not null)
        {
            snapshots = RequireReadable(policy, request.SnapshotFolder).Path;
            if (!Directory.Exists(snapshots))
            {
                throw new HyperWardException(ErrorCode.NotFound, $"{snapshots} does not exist.");
            }
        }

        // One lock from the count check to the VM existing, so parallel imports and creations cannot exceed the VM cap.
        lock (ProvisionRules.CreateGate)
        {
            ProvisionRules.RequireRoomForAnotherVm(backend.ListVms().Count, policy.Limits, "vm_import");
            var plan = backend.PlanImport(new ImportRequest(definition, snapshots));
            try
            {
                var existing = CheckPlan(policy, backend, plan, inspector ?? NoVhdInspector.Instance);

                // An attach refuses a disk that is attached to another VM; an import that names the same file is the same act, so it
                // gets the same rule, under the same per-file lock, and the disk is recorded against the VM it was imported into.
                using var held = DiskOperations.LockPaths(existing);
                foreach (var disk in existing)
                {
                    DiskOperations.RequireNotAttachedElsewhere(backend, ownership, disk, "vm_import");
                }

                var imported = backend.RealizeImport(plan.PlanId);
                DiskOperations.RecordImported(ownership, existing, imported.Id, caller);
                return imported;
            }
            catch
            {
                backend.DiscardImport(plan.PlanId);
                throw;
            }
        }
    }

    /// <summary>
    /// A path import may read: inside an export root or an attach root. Returns the canonical path and the roots that accepted it.
    /// A definition is only read, never attached, and the disks it names must still be inside the attach roots (see CheckPlan),
    /// so an agent cannot use an import to attach a file it exported.
    /// </summary>
    private static (string Path, PathPolicy Roots) RequireReadable(Policy policy, string? path)
    {
        if (policy.ExportPaths.Roots.Count > 0)
        {
            try
            {
                return (policy.ExportPaths.RequireDirectory(path, "vm_import"), policy.ExportPaths);
            }
            catch (HyperWardException e) when (e.Code is ErrorCode.PolicyDenied && policy.Paths.Roots.Count > 0)
            {
            }
        }

        return (policy.Paths.RequireDirectory(path, "vm_import"), policy.Paths);
    }

    /// <summary>
    /// What a definition asks for is held to the same rules as what a caller asks for: files inside the path policy, memory and
    /// processors under the caps, and adapters only on switches the switch policy allows.
    /// </summary>
    internal static IReadOnlyList<string> CheckPlan(Policy policy, IHyperVBackend backend, ImportPlan plan, IVhdInspector inspector)
    {
        var existing = new List<string>();
        // A missing report is not a clean report. A real definition always names storage, memory, processors or a switch,
        // and a backend that read it says so with Reported; anything less is refused rather than passed by omission.
        if (!plan.Reported)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, "vm_import refused: the backend did not report what the definition contains, so the policy cannot check it.");
        }

        if (plan.StoragePaths.Count == 0 && plan.MemoryMb is null && plan.Processors is null && (plan.SwitchIds is null || plan.SwitchIds.Count == 0))
        {
            throw new HyperWardException(ErrorCode.BackendFailure, "vm_import refused: the definition reported nothing the policy can check.");
        }

        if (plan.MemoryMb is null || plan.Processors is null || plan.SwitchIds is null)
        {
            throw new HyperWardException(
                ErrorCode.BackendFailure,
                "vm_import refused: the backend could not tell the definition's memory, processors or switches, and an unknown value is not checked as a passing one.");
        }

        if (plan.HasTpm)
        {
            ProvisionRules.RequireTpmAllowed(policy.Limits, "vm_import");
        }

        foreach (var path in plan.StoragePaths)
        {
            try
            {
                policy.Paths.RequireDirectory(path, "vm_import");
            }
            catch (HyperWardException e) when (e.Code is ErrorCode.PolicyDenied or ErrorCode.InvalidArgument)
            {
                throw new HyperWardException(
                    ErrorCode.PolicyDenied, $"Policy denies vm_import: the definition would attach {path}, which is outside the allowed directories.");
            }

            if (File.Exists(path))
            {
                // An existing file is a disk another VM may use, or a differencing disk whose parent is elsewhere: it goes through
                // the same gate as vm_disk_attach (made-here or trusted, the inspector, the parent chain, the .vhdx extension).
                var disk = policy.Paths.RequireFile(path, ".vhdx", "vm_import");
                policy.Paths.RequireExistingFile(disk, "vm_import");
                DiskOperations.CheckExistingDisk(policy, inspector, disk, "vm_import");
                existing.Add(disk);
            }
        }

        if (plan.MemoryMb is { } memory && memory > policy.Limits.MemoryMb)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied, $"Policy denies vm_import: the definition asks for {memory} MB, over the limit of {policy.Limits.MemoryMb} MB.");
        }

        if (plan.Processors is { } processors && processors > policy.Limits.Processors)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied, $"Policy denies vm_import: the definition asks for {processors} processors, over the limit of {policy.Limits.Processors}.");
        }

        foreach (var id in plan.SwitchIds ?? [])
        {
            NetworkOperations.RequireAllowedSwitch(policy, backend, id, "vm_import");
        }

        return existing;
    }
}
