namespace HyperWard.Core;

/// <summary>
/// The virtual DVD drive operations with their checks, shared by the C ABI and the broker: the tier on the VM, the request's
/// shape, then for an insert the path against the policy's directories and the file system (as for a disk attach), then the
/// optional <see cref="IIsoInspector"/>, then the backend. Inserting an ISO lets the guest read that host file.
/// <para>
/// ISO files are not tracked by <see cref="IDiskOwnership"/>: a DVD is read-only and one image is normally used by many VMs, so
/// any caller that may provision a VM may give it any <c>.iso</c> inside its directories.
/// </para>
/// </summary>
public static class DvdOperations
{
    private const string Extension = ".iso";

    /// <summary>Lists a VM's DVD drives and what is in them. Read.</summary>
    public static IReadOnlyList<DvdDriveInfo> List(Policy policy, IHyperVBackend backend, Guid vm)
    {
        policy.Require(Tier.Read, vm, "vm_dvd_drives");
        return backend.ListDvdDrives(vm);
    }

    /// <summary>Adds an empty DVD drive to a powered-off VM. Provision, on the VM.</summary>
    public static DvdDriveInfo Add(Policy policy, IHyperVBackend backend, Guid vm, AddDvdDriveRequest request)
    {
        policy.Require(Tier.Provision, vm, "vm_dvd_add");
        ProvisionRules.ValidateSlot(request.Controller, request.Location);

        // With no controller named, a generation 1 VM gets IDE, which has only slots 0 and 1.
        if (request.Controller is null && request.Location is > 1 && backend.GetVmSettings(vm).Generation == 1)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A generation 1 VM attaches to IDE by default, which has locations 0 and 1.");
        }

        return backend.AddDvdDrive(vm, request);
    }

    /// <summary>
    /// Puts an ISO file into an empty drive of a powered-off VM. Provision, on the VM. The file must end in <c>.iso</c>, exist
    /// inside the policy's directories with one hard link, and pass the inspector if one is configured.
    /// </summary>
    public static DvdDriveInfo Insert(Policy policy, IHyperVBackend backend, Guid vm, string? driveId, InsertIsoRequest request, IIsoInspector? inspector = null)
    {
        policy.Require(Tier.Provision, vm, "vm_dvd_insert");
        var drive = RequireId(driveId);
        var path = policy.Paths.RequireFile(request.Path, Extension, "vm_dvd_insert");
        if (!File.Exists(path))
        {
            throw new HyperWardException(ErrorCode.NotFound, $"{path} does not exist.");
        }

        policy.Paths.RequireExistingFile(path, "vm_dvd_insert");
        try
        {
            (inspector ?? NoIsoInspector.Instance).Inspect(path);
        }
        catch (IsoFormatException ex)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"{path} was not inserted: {ex.Message}");
        }
        catch (Exception ex)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"{path} could not be inspected, so it is not inserted: {ex.Message}");
        }

        return backend.InsertDvd(vm, drive, path);
    }

    /// <summary>Takes the ISO out of a drive of a powered-off VM; the drive and the file stay. Provision, on the VM.</summary>
    public static DvdDriveInfo Eject(Policy policy, IHyperVBackend backend, Guid vm, string? driveId)
    {
        policy.Require(Tier.Provision, vm, "vm_dvd_eject");
        return backend.EjectDvd(vm, RequireId(driveId));
    }

    /// <summary>Removes a DVD drive, with anything in it, from a powered-off VM. The file stays. Provision, on the VM.</summary>
    public static void Remove(Policy policy, IHyperVBackend backend, Guid vm, string? driveId)
    {
        policy.Require(Tier.Provision, vm, "vm_dvd_remove");
        backend.RemoveDvdDrive(vm, RequireId(driveId));
    }

    private static string RequireId(string? id) =>
        string.IsNullOrWhiteSpace(id) || id.Length > 300 || id.Any(char.IsControl)
            ? throw new HyperWardException(ErrorCode.InvalidArgument, "A DVD drive id is the id from the VM's DVD drive list.")
            : id;
}
