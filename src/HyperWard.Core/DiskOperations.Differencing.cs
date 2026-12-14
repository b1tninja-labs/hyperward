namespace HyperWard.Core;

/// <summary>
/// Creating a differencing disk. A child reads through to its parent, so the parent is held to the rules of any existing
/// disk that Hyper-V is about to open: inside the allowed directories, an existing file with no extra hard links, its own
/// parent chain read by the inspector and kept inside the roots (or made by this process, or trusted by the policy when no
/// inspector is configured), and not attached to a VM at the moment. The child is recorded as owned by the creator, like any
/// disk this process makes, and its size is the parent's, so the policy's <c>disk_gb</c> cap is checked against the parent's
/// virtual size whenever the inspector can read it.
/// </summary>
public static partial class DiskOperations
{
    private static DiskInfo CreateDifferencing(Policy policy, IHyperVBackend backend, CreateVhdRequest request, IDiskOwnership ownership, string caller, IVhdInspector inspector)
    {
        ProvisionRules.ValidateNewDifferencing(request);
        var path = policy.Paths.RequireFile(request.Path, Extension, "vhd_create");
        if (File.Exists(path))
        {
            throw new HyperWardException(ErrorCode.AlreadyExists, $"{path} already exists, and nothing here overwrites a file.");
        }

        var parent = policy.Paths.RequireFile(request.ParentPath, Extension, "vhd_create");
        if (string.Equals(parent, path, StringComparison.OrdinalIgnoreCase))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A disk cannot be its own parent.");
        }

        if (!File.Exists(parent))
        {
            throw new HyperWardException(ErrorCode.NotFound, $"The parent {parent} does not exist.");
        }

        policy.Paths.RequireExistingFile(parent, "vhd_create");

        // One lock per child path, as for every other creation, so two creators of one child cannot race.
        lock (PathLock(path))
        {
            RequireParentFree(backend, ownership, parent);
            CheckExistingDisk(policy, inspector, parent, "vhd_create");
            RequireParentWithinSizeCap(policy, inspector, parent);

            // Written before the file exists, so a crash cannot leave a file hyperward made with no owner on record.
            Record(ownership, path, null, caller);
            DiskInfo made;
            try
            {
                made = backend.CreateVhd(request with { Path = path, ParentPath = parent });
            }
            catch
            {
                TryForget(ownership, path);
                throw;
            }

            // The parent passed the existing-disk gate above, so the child it reads through to is as trusted as that parent.
            MadeDisks.Add(path);
            return made;
        }
    }

    // A parent that is attached to a VM is open for writing there, and Hyper-V would refuse the child; refuse it first and say why.
    private static void RequireParentFree(IHyperVBackend backend, IDiskOwnership ownership, string parent)
    {
        var record = Ownership(() => ownership.Get(parent));
        if (record?.Vm is { } vm && IsStillAttached(backend, vm, parent))
        {
            throw new HyperWardException(ErrorCode.InvalidState, $"The parent {parent} is attached to VM {vm}. Detach it there first.");
        }
    }

    private static void RequireParentWithinSizeCap(Policy policy, IVhdInspector inspector, string parent)
    {
        VhdInfo info;
        try
        {
            info = inspector.Inspect(parent);
        }
        catch (VhdInspectorUnavailableException)
        {
            // Not readable: the parent is one this process made (and capped) or one the policy trusts.
            return;
        }
        catch (VhdFormatException ex)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"{parent} is not a valid virtual disk: {ex.Message}");
        }
        catch (Exception ex)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"{parent} could not be inspected: {ex.Message}");
        }

        // A cap the operator set above what a long holds in bytes is "no cap in practice", not a wrapped number (which could be negative).
        const long BytesPerGb = 1024L * 1024 * 1024;
        var capBytes = policy.Limits.DiskGb > long.MaxValue / BytesPerGb ? long.MaxValue : policy.Limits.DiskGb * BytesPerGb;
        if (info.VirtualSizeBytes > capBytes)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied,
                $"Policy denies disk creation: the parent is larger than the limit of {policy.Limits.DiskGb} GB, and a differencing disk is as large as its parent. Only the operator can raise the limit.");
        }
    }
}
