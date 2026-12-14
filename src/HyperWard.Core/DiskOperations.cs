using System.Collections.Concurrent;

namespace HyperWard.Core;

/// <summary>
/// The disk operations with their checks, in the order every caller (the C ABI and the broker) must run them:
/// the tier on the VM, then the request's shape and the policy's caps, then the path against the policy's
/// directories and the file system, then who owns the file (<see cref="IDiskOwnership"/>), then the backend. Keeping them here
/// means the two callers cannot drift.
/// <para>
/// Ownership: hyperward records the disks it creates (unattached, owned by the creating caller) and attaches (attached to that
/// VM). An attach is refused with <see cref="ErrorCode.PolicyDenied"/> when the file is recorded as attached to another VM,
/// and, for a caller whose policy is limited to specific VMs, when it is recorded as owned by another caller. A caller with no
/// VM scope may attach any recorded file that is not attached. Detach releases the file to unattached. A file hyperward never
/// recorded is governed by the path and inspector rules alone. A record is written before the backend acts and is checked
/// against the backend's own disk list, so a record left behind by a crash or an out-of-band detach does not block a file for ever.
/// If the store cannot be read or written, these operations fail with <see cref="ErrorCode.BackendFailure"/>.
/// </para>
/// </summary>
public static partial class DiskOperations
{
    private const string Extension = ".vhdx";

    /// <summary>The caller id used when none is given (the native library, where the caller is the process).</summary>
    public const string ProcessCaller = "process";

    private static readonly ConcurrentDictionary<string, object> PathLocks = new(StringComparer.OrdinalIgnoreCase);

    private static object PathLock(string path) => PathLocks.GetOrAdd(path, static _ => new object());

    private static T Ownership<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (DiskOwnershipUnavailableException ex)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"Refused: {ex.Message}");
        }
    }

    private static void Record(IDiskOwnership store, string path, Guid? vm, string? owner) =>
        Ownership(() =>
        {
            store.Set(new DiskOwnerRecord(path, vm, owner, DateTime.UtcNow));
            return 0;
        });

    /// <summary>Makes a virtual disk file and records it as unattached and owned by <paramref name="caller"/>. Provision, naming no VM.</summary>
    /// <param name="policy">The caller's policy.</param>
    /// <param name="backend">The backend.</param>
    /// <param name="request">The disk.</param>
    /// <param name="ownership">Where ownership is recorded (default: <see cref="InMemoryDiskOwnership.ProcessWide"/>).</param>
    /// <param name="caller">The caller's id for ownership (default <see cref="ProcessCaller"/>).</param>
    /// <param name="inspector">Reads a differencing disk's parent chain (used only for kind "differencing").</param>
    public static DiskInfo CreateVhd(Policy policy, IHyperVBackend backend, CreateVhdRequest request, IDiskOwnership? ownership = null, string? caller = null, IVhdInspector? inspector = null)
    {
        ownership ??= InMemoryDiskOwnership.ProcessWide;
        caller ??= ProcessCaller;
        policy.Require(Tier.Provision, null, "vhd_create");
        if (request.Kind == "differencing")
        {
            return CreateDifferencing(policy, backend, request, ownership, caller, inspector ?? NoVhdInspector.Instance);
        }

        if (request.ParentPath is not null)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A parent path is only for kind \"differencing\".");
        }

        ProvisionRules.ValidateNewDisk(request.SizeGb, request.Kind, policy.Limits);
        var path = policy.Paths.RequireFile(request.Path, Extension, "vhd_create");
        lock (PathLock(path))
        {
            // Inside the lock: a create that lost the race for this path must be refused before it writes a record, because the
            // record it would write replaces the winner's, and the rollback of its failed create would then erase it.
            if (File.Exists(path))
            {
                throw new HyperWardException(ErrorCode.AlreadyExists, $"{path} already exists, and nothing here overwrites a file.");
            }

            // Written before the file exists, so a crash cannot leave a file hyperward made with no owner on record.
            Record(ownership, path, null, caller);
            DiskInfo made;
            try
            {
                made = backend.CreateVhd(request with { Path = path });
            }
            catch
            {
                TryForget(ownership, path);
                throw;
            }

            MadeDisks.Add(path);
            return made;
        }
    }

    /// <summary>Lists a VM's disks. Read.</summary>
    public static IReadOnlyList<DiskInfo> List(Policy policy, IHyperVBackend backend, Guid vm)
    {
        policy.Require(Tier.Read, vm, "vm_disks");
        return backend.ListDisks(vm);
    }

    /// <summary>
    /// Attaches a disk, making it first when asked, and records it as attached to the VM. Provision, on the VM. See the class
    /// remarks for the ownership rules. Two callers attaching one file at once attach it once: the check, the record and the
    /// backend call happen under one lock per path.
    /// </summary>
    /// <param name="policy">The caller's policy.</param>
    /// <param name="backend">The backend.</param>
    /// <param name="vm">The VM.</param>
    /// <param name="request">The disk.</param>
    /// <param name="inspector">Reads an existing disk's parent chain.</param>
    /// <param name="ownership">Where ownership is recorded (default: <see cref="InMemoryDiskOwnership.ProcessWide"/>).</param>
    /// <param name="caller">The caller's id for ownership (default <see cref="ProcessCaller"/>).</param>
    public static DiskInfo Attach(Policy policy, IHyperVBackend backend, Guid vm, AttachDiskRequest request, IVhdInspector? inspector = null, IDiskOwnership? ownership = null, string? caller = null)
    {
        ownership ??= InMemoryDiskOwnership.ProcessWide;
        caller ??= ProcessCaller;
        policy.Require(Tier.Provision, vm, "vm_disk_attach");
        ProvisionRules.ValidateAttach(request);

        // With no controller named, a generation 1 VM gets IDE, which has only slots 0 and 1.
        if (request.Controller is null && request.Location is > 1 && backend.GetVmSettings(vm).Generation == 1)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A generation 1 VM attaches to IDE by default, which has locations 0 and 1.");
        }

        var path = policy.Paths.RequireFile(request.Path, Extension, "vm_disk_attach");
        lock (PathLock(path))
        {
            DiskOwnerRecord? before = null;
            if (request.Create is { } create)
            {
                ProvisionRules.ValidateNewDisk(create.SizeGb, create.Kind, policy.Limits);
                if (File.Exists(path))
                {
                    throw new HyperWardException(ErrorCode.AlreadyExists, $"{path} already exists, and nothing here overwrites a file.");
                }
            }
            else if (!File.Exists(path))
            {
                throw new HyperWardException(ErrorCode.NotFound, $"{path} does not exist. To make a new disk and attach it in one call, pass create_size_gb; or make it first with create_vhd.");
            }
            else
            {
                policy.Paths.RequireExistingFile(path, "vm_disk_attach");
                before = RequireOwnership(policy, backend, ownership, vm, path, caller);
                CheckExistingDisk(policy, inspector ?? NoVhdInspector.Instance, path, "vm_disk_attach");
            }

            // Written before the backend acts; undone if it fails.
            Record(ownership, path, vm, before?.Owner ?? caller);
            DiskInfo attached;
            try
            {
                attached = backend.AttachDisk(vm, request with { Path = path });
            }
            catch
            {
                if (before is { IsKnown: true })
                {
                    TryRestore(ownership, before with { AtUtc = DateTime.UtcNow, Vm = null });
                }
                else
                {
                    TryForget(ownership, path);
                }

                throw;
            }

            if (request.Create is not null)
            {
                MadeDisks.Add(path);
            }

            return attached;
        }
    }

    /// <summary>
    /// Applies the ownership rules to an existing file and returns what was on record (with a VM that is no longer attached
    /// cleared), or null for a file never recorded.
    /// </summary>
    private static DiskOwnerRecord? RequireOwnership(Policy policy, IHyperVBackend backend, IDiskOwnership ownership, Guid vm, string path, string caller)
    {
        var record = Ownership(() => ownership.Get(path));
        if (record is null)
        {
            return null;
        }

        if (record.Vm is { } recorded)
        {
            if (IsStillAttached(backend, recorded, path))
            {
                if (recorded == vm)
                {
                    throw new HyperWardException(ErrorCode.InvalidState, $"{path} is already attached to VM {vm}.");
                }

                throw new HyperWardException(
                    ErrorCode.PolicyDenied, $"Policy denies vm_disk_attach: {path} is attached to VM {recorded}, not this VM. Detach it there first.");
            }

            // Detached or its VM deleted outside hyperward: the record is stale.
            record = record with { Vm = null };
        }

        if (policy.VmScope is not null && record.Owner is { } owner && !string.Equals(owner, caller, StringComparison.OrdinalIgnoreCase))
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied,
                $"Policy denies vm_disk_attach: {path} was created or first attached by another caller, and this caller's policy is limited to specific VMs.");
        }

        return record;
    }

    /// <summary>Takes the per-file locks of <paramref name="paths"/>, in one order so two callers cannot wait on each other; dispose to release.</summary>
    internal static IDisposable LockPaths(IEnumerable<string> paths)
    {
        var held = new HeldLocks();
        try
        {
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            {
                var gate = PathLock(path);
                Monitor.Enter(gate);
                held.Gates.Add(gate);
            }
        }
        catch
        {
            held.Dispose();
            throw;
        }

        return held;
    }

    private sealed class HeldLocks : IDisposable
    {
        public List<object> Gates { get; } = [];

        public void Dispose()
        {
            for (var i = Gates.Count - 1; i >= 0; i--)
            {
                Monitor.Exit(Gates[i]);
            }

            Gates.Clear();
        }
    }

    /// <summary>The attach rule that a file recorded as attached to a VM that still has it is not taken again (the caller holds the file's lock).</summary>
    internal static void RequireNotAttachedElsewhere(IHyperVBackend backend, IDiskOwnership ownership, string path, string operation)
    {
        var record = Ownership(() => ownership.Get(path));
        if (record?.Vm is { } recorded && IsStillAttached(backend, recorded, path))
        {
            throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {operation}: {path} is attached to VM {recorded}. Detach it there first.");
        }
    }

    /// <summary>Records files an import attached to the new VM, keeping the owner on record (or the importing caller). The VM exists by now, so a store that fails here is not reported as a failed import.</summary>
    internal static void RecordImported(IDiskOwnership ownership, IEnumerable<string> paths, Guid vm, string caller)
    {
        foreach (var path in paths)
        {
            var owner = caller;
            try
            {
                owner = ownership.Get(path)?.Owner ?? caller;
            }
            catch (DiskOwnershipUnavailableException)
            {
            }

            TryRestore(ownership, new DiskOwnerRecord(path, vm, owner, DateTime.UtcNow));
        }
    }

    private static bool IsStillAttached(IHyperVBackend backend, Guid vm, string path)
    {
        try
        {
            return backend.ListDisks(vm).Any(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase));
        }
        catch (HyperWardException ex) when (ex.Code == ErrorCode.NotFound)
        {
            return false;
        }
        catch (Exception)
        {
            // Not knowing is not the same as detached.
            return true;
        }
    }

    private static void TryForget(IDiskOwnership ownership, string path) => TryRestore(ownership, new DiskOwnerRecord(path, null, null, DateTime.UtcNow));

    private static void TryRestore(IDiskOwnership ownership, DiskOwnerRecord record)
    {
        try
        {
            ownership.Set(record);
        }
        catch (DiskOwnershipUnavailableException)
        {
            // The earlier record, if any, still says what it said; the backend's disk list settles a stale one.
        }
    }

    /// <summary>The most parents a differencing chain may have. A longer one is refused, not truncated.</summary>
    public const int MaxChainDepth = 16;

    /// <summary>The most disk files one attach (or one imported storage path) may have the inspector read. More is refused, not truncated.</summary>
    public const int MaxInspections = 32;

    /// <summary>The longest wall-clock time the chain walk of one disk may take, across all its inspections.</summary>
    public static readonly TimeSpan MaxWalkTime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Refuses an existing disk whose parent chain leaves the roots. Every parent a header names is resolved through links
    /// and must be inside the roots and exist, up to <see cref="MaxChainDepth"/> deep, with a loop refused. With no inspector
    /// (<see cref="NoVhdInspector"/>) the chain cannot be read, so the file is accepted only if this process made it or the
    /// policy trusts existing disks. Files are recognised by the path their handle really leads to, compared without regard
    /// to case, and the walk has a global budget of <see cref="MaxInspections"/> inspections and <see cref="MaxWalkTime"/>:
    /// a header cannot multiply the work by naming one file under several spellings. This one method is the existing-disk
    /// gate for every caller that is about to let Hyper-V open a file: attach and import both run it.
    /// </summary>
    internal static void CheckExistingDisk(Policy policy, IVhdInspector inspector, string path, string operation, ChainBudget? budget = null)
    {
        var state = new WalkState(operation, budget ?? new ChainBudget(MaxInspections, MaxWalkTime));
        try
        {
            state.OnChain.Add(KeyOf(path));
            Walk(policy, inspector, path, 0, state);
        }
        catch (VhdInspectorUnavailableException)
        {
            if (!policy.TrustExistingDisks && !MadeDisks.Contains(path))
            {
                throw new HyperWardException(
                    ErrorCode.PolicyDenied,
                    $"Policy denies {operation}: {path} was not made by this process and no VHD inspector can show its parent chain stays inside the allowed directories. Set HYPERWARD_POLICY_TRUST_EXISTING_DISKS=1 only if every file in those directories is a disk you trust.");
            }
        }
    }

    /// <summary>Counts what one chain walk may still spend.</summary>
    internal sealed class ChainBudget(int maxInspections, TimeSpan maxTime)
    {
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private int _spent;

        public void Spend(string operation, string path)
        {
            if (++_spent > maxInspections)
            {
                throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {operation}: the parent chain needs more than the budget of {maxInspections} disk inspections, at {path}.");
            }

            if (_clock.Elapsed > maxTime)
            {
                throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {operation}: reading the parent chain took longer than the time budget of {maxTime.TotalSeconds:0.###} s, at {path}.");
            }
        }
    }

    private sealed class WalkState(string operation, ChainBudget budget)
    {
        public string Operation { get; } = operation;

        public ChainBudget Budget { get; } = budget;

        public HashSet<string> OnChain { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Done { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    // Where the handle really leads, so two spellings of one file (case, 8.3 names, links) are one key.
    private static string KeyOf(string path)
    {
        try
        {
            return FileHandleInfo.FinalPathOf(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }

    private static void Walk(Policy policy, IVhdInspector inspector, string path, int depth, WalkState state)
    {
        var op = state.Operation;
        state.Budget.Spend(op, path);
        VhdInfo info;
        try
        {
            info = inspector.Inspect(path);
        }
        catch (VhdInspectorUnavailableException)
        {
            throw;
        }
        catch (VhdFormatException ex)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"{path} is not a valid virtual disk: {ex.Message}");
        }
        catch (Exception ex)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"{path} could not be inspected, so it is not attached: {ex.Message}");
        }

        if (!info.Valid)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"{path} is not a valid virtual disk.");
        }

        var parents = info.ParentPaths ?? [];
        if (info.Type != VhdType.Differencing)
        {
            if (parents.Count > 0)
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, $"{path} is not differencing but names a parent.");
            }

            return;
        }

        if (parents.Count == 0)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"{path} is a differencing disk that names no parent.");
        }

        if (depth >= MaxChainDepth)
        {
            throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {op}: the parent chain of the disk is deeper than {MaxChainDepth}, at {path}.");
        }

        var identity = string.IsNullOrEmpty(info.Identity) ? null : "id:" + info.Identity;
        if (identity is not null && !state.OnChain.Add(identity))
        {
            throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {op}: the parent chain loops at {path}.");
        }

        foreach (var raw in parents)
        {
            var parent = RequireParent(policy, path, raw, op);
            var key = KeyOf(parent);
            if (state.OnChain.Contains(key))
            {
                throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {op}: the parent chain of {path} loops back to {parent}.");
            }

            if (state.Done.Contains(key))
            {
                continue;
            }

            state.OnChain.Add(key);
            Walk(policy, inspector, parent, depth + 1, state);
            state.OnChain.Remove(key);
            state.Done.Add(key);
        }

        if (identity is not null)
        {
            state.OnChain.Remove(identity);
        }
    }

    private static string RequireParent(Policy policy, string child, string raw, string operation)
    {
        string resolved;
        try
        {
            var text = raw ?? string.Empty;
            if (text.Length > 0 && !Path.IsPathRooted(text))
            {
                text = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(child)!, text));
            }

            resolved = policy.Paths.RequireFile(text, Extension, operation);
        }
        catch (HyperWardException ex)
        {
            throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {operation}: the parent '{raw}' of {child} is not a file inside the allowed directories ({ex.Message})");
        }

        if (!File.Exists(resolved))
        {
            throw new HyperWardException(ErrorCode.NotFound, $"The parent {resolved} of {child} does not exist.");
        }

        policy.Paths.RequireExistingFile(resolved, operation);
        return resolved;
    }

    /// <summary>Detaches a disk; the file stays, and its record goes back to unattached. Provision, on the VM.</summary>
    public static void Detach(Policy policy, IHyperVBackend backend, Guid vm, string? diskId, IDiskOwnership? ownership = null)
    {
        ownership ??= InMemoryDiskOwnership.ProcessWide;
        policy.Require(Tier.Provision, vm, "vm_disk_detach");
        if (string.IsNullOrWhiteSpace(diskId) || diskId.Length > 300 || diskId.Any(char.IsControl))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A disk id is the id from the VM's disk list.");
        }

        var path = backend.ListDisks(vm).FirstOrDefault(d => d.Id == diskId)?.Path;
        backend.DetachDisk(vm, diskId);
        if (path is null)
        {
            return;
        }

        lock (PathLock(path))
        {
            var record = Ownership(() => ownership.Get(path));
            if (record?.Vm == vm)
            {
                Record(ownership, path, null, record.Owner);
            }
        }
    }
}
