using HyperWard.Core;
using NativeCim;
using NativeCim.Interop;

namespace HyperWard.Wmi;

/// <summary>
/// Exporting and importing VMs. The export is written from Microsoft's ExportSystemDefinition and
/// Msvm_VirtualSystemExportSettingData pages and passed on a host (2026-12-12). Written before that run as open points: that the embedded export
/// settings instance is accepted as one string like the system settings are, that the service creates the target directory when asked to make a
/// subdirectory, and how long a large export takes against the job wait. Import is in WmiBackend.Import.cs.
/// </summary>
public sealed partial class WmiBackend
{
    private const ushort NoSnapshots = 1;
    private const ushort AllSnapshots = 0;

    /// <summary>
    /// The embedded Msvm_VirtualSystemExportSettingData as CIM-XML written by hand, so that CopySnapshotConfiguration goes out as the
    /// uint8 Microsoft's page declares (nativecim has no scalar uint8 to add to a new instance). 0 is ExportAllSnapshots and 1
    /// ExportNoSnapshots. CreateVmExportSubdirectory is false so the files land in the directory asked for.
    /// Public only so that its form can be tested without Hyper-V.
    /// </summary>
    public static string ExportSettingXml(bool copyStorage, bool includeCheckpoints) =>
        "<INSTANCE CLASSNAME=\"Msvm_VirtualSystemExportSettingData\">"
        + $"<PROPERTY NAME=\"CopyVmStorage\" TYPE=\"boolean\"><VALUE>{(copyStorage ? "true" : "false")}</VALUE></PROPERTY>"
        + "<PROPERTY NAME=\"CopyVmRuntimeInformation\" TYPE=\"boolean\"><VALUE>false</VALUE></PROPERTY>"
        + $"<PROPERTY NAME=\"CopySnapshotConfiguration\" TYPE=\"uint8\"><VALUE>{(includeCheckpoints ? AllSnapshots : NoSnapshots)}</VALUE></PROPERTY>"
        + "<PROPERTY NAME=\"CreateVmExportSubdirectory\" TYPE=\"boolean\"><VALUE>false</VALUE></PROPERTY>"
        + "</INSTANCE>";

    /// <inheritdoc />
    public ExportInfo ExportVm(Guid vmId, ExportRequest request)
    {
        WithVm(vmId, (app, session, vm, service) =>
        {
            var state = VmMapper.MapState(Convert.ToUInt16(vm.Snapshot()["EnabledState"] ?? (ushort)0));
            if (state is not (VmState.Off or VmState.Saved))
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"A VM is exported only when it is Off or Saved, and this one is {state}.");
            }

            using var parameters = app.NewParameterSet();
            parameters.AddReference("ComputerSystem", vm);
            parameters.AddString("ExportDirectory", request.Directory);
            parameters.AddString("ExportSettingData", ExportSettingXml(request.CopyStorage, request.IncludeCheckpoints));
            try
            {
                Directory.CreateDirectory(request.Directory);
            }
            catch (UnauthorizedAccessException e)
            {
                throw new HyperWardException(ErrorCode.AccessDenied, $"The broker cannot create {request.Directory}: {e.Message}");
            }
            catch (IOException e)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, $"The broker cannot create {request.Directory}: {e.Message}");
            }

            try
            {
                WaitForMethod(session, session.Invoke(Ns, service, "ExportSystemDefinition", parameters), "export vm", FamilyOf("ExportSystemDefinition"), watch: app);
            }
            catch (HyperWardException e) when (e.Code == ErrorCode.Timeout)
            {
                // Hyper-V may still be writing into the directory, so it is left alone, not cleaned up.
                throw;
            }
            catch
            {
                // Leave nothing behind from a failed export: only an empty directory this call made is removed.
                if (Directory.Exists(request.Directory) && !Directory.EnumerateFileSystemEntries(request.Directory).Any())
                {
                    Directory.Delete(request.Directory);
                }

                throw;
            }

            return 0;
        });

        return new ExportInfo(vmId, request.Directory, request.CopyStorage, request.IncludeCheckpoints, ExportedDefinition(request.Directory, vmId));
    }

    /// <summary>
    /// The definition file an export left under <paramref name="directory"/>, or null when it cannot be told for certain. The
    /// directory did not exist before the export, so it is the export's own; the answer is the one .vmcx file in a folder named
    /// "Virtual Machines", and only if it carries the VM's id as its name. A .vmcx anywhere else (Snapshots holds the checkpoints'
    /// own) does not count. None, more than one, another name, or a directory that cannot be read all give null. Links are not
    /// followed. ExportSystemDefinition reports no file name, and this layout is not yet observed through this method on a host.
    /// Public only so that it can be tested without Hyper-V.
    /// </summary>
    public static string? ExportedDefinition(string directory, Guid vmId)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        try
        {
            var found = Directory.EnumerateFiles(directory, "*.vmcx", options)
                .Where(f => string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), "Virtual Machines", StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToList();
            return found.Count == 1 && Guid.TryParse(Path.GetFileNameWithoutExtension(found[0]), out var named) && named == vmId ? found[0] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
