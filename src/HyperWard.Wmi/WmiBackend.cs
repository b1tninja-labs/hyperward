using HyperWard.Core;
using NativeCim;
using NativeCim.Interop;

namespace HyperWard.Wmi;

/// <summary>
/// The real backend: Hyper-V's root/virtualization/v2 namespace through nativecim (Mi.dll),
/// which works under NativeAOT. Each call opens its own MI session, because sessions are not
/// thread-safe and the C ABI may be called from any thread.
/// </summary>
public sealed partial class WmiBackend : IHyperVBackend
{
    private const string Ns = "root/virtualization/v2";

    // GetSummaryInformation RequestedInformation values: Name (0), MemoryUsage (103).
    private static readonly uint[] SummaryFields = [0, 103];

    /// <inheritdoc />
    public IReadOnlyList<VmInfo> ListVms() => Run((app, session) =>
    {
        // Without Hyper-V rights the provider hides the management service and the VMs, but still
        // returns the host's Msvm_ComputerSystem. An empty VM list would be a lie, so check first.
        var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualSystemManagementService");
        try
        {
            if (services.Count == 0)
            {
                throw new HyperWardException(
                    ErrorCode.AccessDenied,
                    "Msvm_VirtualSystemManagementService is not visible. Run elevated or as a member of Hyper-V Administrators.");
            }

            var systems = session.QueryInstances(
                Ns, "SELECT Name, ElementName, EnabledState, OnTimeInMilliseconds FROM Msvm_ComputerSystem");
            var settings = session.QueryInstances(
                Ns,
                "SELECT VirtualSystemIdentifier, VirtualSystemSubType FROM Msvm_VirtualSystemSettingData "
                + "WHERE VirtualSystemType = 'Microsoft:Hyper-V:System:Realized'");
            return VmMapper.Map(systems, settings, GetSummaries(app, session, services[0]));
        }
        finally
        {
            foreach (var s in services)
            {
                s.Dispose();
            }
        }
    });

    // Msvm_ComputerSystem.RequestStateChange RequestedState values.
    private const ushort StateEnabled = 2;
    private const ushort StateDisabled = 3;
    private const ushort StateOffline = 6;
    private const ushort StateQuiesce = 9;
    private const ushort StateReset = 11;

    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(3);

    /// <inheritdoc />
    public void SetPower(Guid vmId, PowerAction action) => Run((app, session) =>
    {
        var id = vmId.ToString("D");
        var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualSystemManagementService");
        var vms = new List<MiInstance>();
        var shutdown = new List<MiInstance>();
        try
        {
            if (services.Count == 0)
            {
                throw new HyperWardException(
                    ErrorCode.AccessDenied,
                    "Msvm_VirtualSystemManagementService is not visible. Run elevated or as a member of Hyper-V Administrators.");
            }

            // The id is a parsed Guid in "D" format, so it cannot carry query syntax.
            vms.AddRange(session.QueryOwned(Ns, $"SELECT * FROM Msvm_ComputerSystem WHERE Name = '{id}'"));
            if (vms.Count == 0)
            {
                throw new HyperWardException(ErrorCode.NotFound, $"No VM {id}. list_vms shows the VMs that exist.");
            }

            CimInstance output;
            if (action == PowerAction.Shutdown)
            {
                shutdown.AddRange(session.QueryOwned(
                    Ns,
                    $"ASSOCIATORS OF {{Msvm_ComputerSystem.CreationClassName=\"Msvm_ComputerSystem\",Name=\"{id}\"}} "
                    + "WHERE AssocClass = Msvm_SystemDevice ResultClass = Msvm_ShutdownComponent"));
                if (shutdown.Count == 0)
                {
                    throw new HyperWardException(
                        ErrorCode.InvalidState, "The VM has no shutdown integration service (is it running with integration services?).");
                }

                using var parameters = app.NewParameterSet();
                parameters.AddBoolean("Force", false);
                parameters.AddString("Reason", "hyperward");
                output = session.Invoke(Ns, shutdown[0], "InitiateShutdown", parameters);
            }
            else
            {
                using var parameters = app.NewParameterSet();
                parameters.AddUInt16("RequestedState", RequestedStateFor(action));
                output = session.Invoke(Ns, vms[0], "RequestStateChange", parameters);
            }

            WaitForMethod(session, output, PowerActionNames.ToName(action));
            return 0;
        }
        finally
        {
            foreach (var i in services.Concat(vms).Concat(shutdown))
            {
                i.Dispose();
            }
        }
    });

    private const ushort SnapshotTypeFull = 2;

    /// <inheritdoc />
    public IReadOnlyList<CheckpointInfo> ListCheckpoints(Guid vmId) =>
        WithVm(vmId, (_, session, _, _) => ReadCheckpoints(session, vmId));

    /// <inheritdoc />
    public CheckpointInfo CreateCheckpoint(Guid vmId, string? name) => WithVm(vmId, (app, session, vm, management) =>
    {
        var before = ReadCheckpoints(session, vmId).Select(c => c.Id).ToHashSet();
        var snapshotServices = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualSystemSnapshotService");
        try
        {
            if (snapshotServices.Count == 0)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, "Msvm_VirtualSystemSnapshotService is not available.");
            }

            using var parameters = app.NewParameterSet();
            parameters.AddReference("AffectedSystem", vm);
            parameters.AddUInt16("SnapshotType", SnapshotTypeFull);
            WaitForMethod(session, session.Invoke(Ns, snapshotServices[0], "CreateSnapshot", parameters), "create_checkpoint");
        }
        finally
        {
            foreach (var i in snapshotServices)
            {
                i.Dispose();
            }
        }

        // The job's resulting snapshot is only reachable through an association, so find the one that is new.
        var created = ReadCheckpoints(session, vmId).Where(c => !before.Contains(c.Id)).OrderBy(c => c.CreatedUnix).LastOrDefault()
            ?? throw new HyperWardException(ErrorCode.BackendFailure, "The checkpoint was created but could not be found afterwards.");
        if (name is null)
        {
            return created;
        }

        using var instance = FindCheckpoint(session, vmId, created.Id);
        instance.SetString("ElementName", name);
        using var rename = app.NewParameterSet();
        rename.AddString("SystemSettings", instance.ToCimXml(app));
        WaitForMethod(session, session.Invoke(Ns, management, "ModifySystemSettings", rename), "rename checkpoint");
        return created with { Name = name };
    });

    /// <inheritdoc />
    public void ApplyCheckpoint(Guid vmId, Guid checkpointId) => WithVm(vmId, (app, session, vm, _) =>
    {
        using var checkpoint = FindCheckpoint(session, vmId, checkpointId);

        // Hyper-V only applies a checkpoint to a VM that is off or saved. Hyper-V Manager and
        // Restore-VMSnapshot turn a running or paused VM off first; so do we, since a revert
        // throws the running state away anyway. A VM in the middle of a transition is refused.
        var enabled = Convert.ToUInt32(vm.Snapshot()["EnabledState"] ?? 0u);
        if (enabled is 2 or 32768)
        {
            using var off = app.NewParameterSet();
            off.AddUInt16("RequestedState", StateDisabled);
            WaitForMethod(session, session.Invoke(Ns, vm, "RequestStateChange", off), "turn_off before apply_checkpoint");
        }
        else if (enabled is not (3 or 32769))
        {
            throw new HyperWardException(ErrorCode.InvalidState, $"The VM is changing state (EnabledState {enabled}); try again when it settles.");
        }

        InvokeSnapshotMethod(app, session, "ApplySnapshot", "Snapshot", checkpoint, "apply_checkpoint");
        return 0;
    });

    /// <inheritdoc />
    public void DeleteCheckpoint(Guid vmId, Guid checkpointId) => WithVm(vmId, (app, session, _, _) =>
    {
        using var checkpoint = FindCheckpoint(session, vmId, checkpointId);
        InvokeSnapshotMethod(app, session, "DestroySnapshot", "AffectedSnapshot", checkpoint, "delete_checkpoint");
        return 0;
    });

    private static void InvokeSnapshotMethod(MiApplication app, MiSession session, string method, string argument, MiInstance checkpoint, string what)
    {
        var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualSystemSnapshotService");
        try
        {
            if (services.Count == 0)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, "Msvm_VirtualSystemSnapshotService is not available.");
            }

            using var parameters = app.NewParameterSet();
            parameters.AddReference(argument, checkpoint);
            WaitForMethod(session, session.Invoke(Ns, services[0], method, parameters), what);
        }
        finally
        {
            foreach (var i in services)
            {
                i.Dispose();
            }
        }
    }

    private static string CheckpointsOf(Guid vmId) =>
        $"ASSOCIATORS OF {{Msvm_ComputerSystem.CreationClassName=\"Msvm_ComputerSystem\",Name=\"{vmId:D}\"}} "
        + "WHERE AssocClass = Msvm_SnapshotOfVirtualSystem ResultClass = Msvm_VirtualSystemSettingData";

    private static List<CheckpointInfo> ReadCheckpoints(MiSession session, Guid vmId)
    {
        var list = new List<CheckpointInfo>();
        foreach (var s in session.QueryInstances(Ns, CheckpointsOf(vmId)))
        {
            if (!Guid.TryParse(s["ConfigurationID"] as string, out var id))
            {
                continue;
            }

            var created = s["CreationTime"] is DateTimeOffset when ? when.ToUnixTimeSeconds() : 0;
            list.Add(new CheckpointInfo(id, vmId, s["ElementName"] as string ?? string.Empty, created, ParentOf(s["Parent"])));
        }

        // Creation times have one-second resolution, so checkpoints taken together tie. The parent chain
        // is the real order: sort by depth in the chain, then by time.
        var byId = list.ToDictionary(c => c.Id);
        int Depth(CheckpointInfo c)
        {
            var depth = 0;
            for (var p = c; p.ParentId is { } parent && byId.TryGetValue(parent, out var next) && depth <= list.Count; p = next)
            {
                depth++;
            }

            return depth;
        }

        return [.. list.OrderBy(Depth).ThenBy(c => c.CreatedUnix)];
    }

    /// <summary>The parent's id from a Parent reference, which may decode as an instance or as a path string.</summary>
    private static Guid? ParentOf(object? parent)
    {
        var text = parent switch
        {
            CimInstance instance => instance["InstanceID"] as string,
            string path => path,
            _ => null,
        };
        var match = text is null ? null : System.Text.RegularExpressions.Regex.Match(text, "Microsoft:([0-9A-Fa-f-]{36})");
        return match is { Success: true } && Guid.TryParse(match.Groups[1].Value, out var id) ? id : null;
    }

    /// <summary>An owned copy of one checkpoint of the VM. NotFound if the VM has no such checkpoint, whatever other VMs have.</summary>
    private static MiInstance FindCheckpoint(MiSession session, Guid vmId, Guid checkpointId)
    {
        var all = session.QueryOwned(Ns, CheckpointsOf(vmId));
        MiInstance? found = null;
        foreach (var candidate in all)
        {
            if (found is null && Guid.TryParse(candidate.Snapshot()["ConfigurationID"] as string, out var id) && id == checkpointId)
            {
                found = candidate;
            }
            else
            {
                candidate.Dispose();
            }
        }

        return found ?? throw new HyperWardException(ErrorCode.NotFound, $"VM {vmId} has no checkpoint {checkpointId}. Checkpoint ids come from list_vm_checkpoints; a name is not accepted.");
    }

    /// <summary>Opens a session, checks Hyper-V rights, finds the VM and runs the body with the VM and the management service.</summary>
    private static T WithVm<T>(Guid vmId, Func<MiApplication, MiSession, MiInstance, MiInstance, T> body) => Run((app, session) =>
    {
        var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualSystemManagementService");
        var vms = new List<MiInstance>();
        try
        {
            if (services.Count == 0)
            {
                throw new HyperWardException(
                    ErrorCode.AccessDenied,
                    "Msvm_VirtualSystemManagementService is not visible. Run elevated or as a member of Hyper-V Administrators.");
            }

            // The id is a parsed Guid in "D" format, so it cannot carry query syntax.
            vms.AddRange(session.QueryOwned(Ns, $"SELECT * FROM Msvm_ComputerSystem WHERE Name = '{vmId:D}'"));
            if (vms.Count == 0)
            {
                throw new HyperWardException(ErrorCode.NotFound, $"No VM {vmId:D}. list_vms shows the VMs that exist.");
            }

            return body(app, session, vms[0], services[0]);
        }
        finally
        {
            foreach (var i in services.Concat(vms))
            {
                i.Dispose();
            }
        }
    });

    private static ushort RequestedStateFor(PowerAction action) => action switch
    {
        PowerAction.Start or PowerAction.Resume => StateEnabled,
        PowerAction.TurnOff => StateDisabled,
        PowerAction.Save => StateOffline,
        PowerAction.Pause => StateQuiesce,
        PowerAction.Reset => StateReset,
        _ => throw new HyperWardException(ErrorCode.InvalidArgument, $"{action} is not a state change."),
    };

    /// <summary>Checks a method's return value and, when it started a job (4096), waits for the job.</summary>
    private static void WaitForMethod(MiSession session, CimInstance output, string what, MethodFamily family = MethodFamily.Image, string jobClass = "Msvm_ConcreteJob", bool missingJobIsDone = true, MiApplication? watch = null)
    {
        var returnValue = Convert.ToUInt32(output["ReturnValue"]);
        if (returnValue == 0)
        {
            return;
        }

        if (returnValue != 4096)
        {
            throw MethodFailure(what, returnValue, null, family);
        }

        var jobId = (output["Job"] as CimInstance)?["InstanceID"] as string
            ?? throw new HyperWardException(ErrorCode.BackendFailure, $"{what} started a job but returned no job id.");
        var deadline = DateTime.UtcNow + JobTimeout;
        // A watched job is read whole: its percentage, and whether it can be cancelled, are not on every job class.
        var watched = watch is not null && JobWatch.Active;
        var columns = watched ? "*" : "JobState, ErrorCode, ErrorDescription";
        var cancelled = false;
        while (true)
        {
            var jobs = session.QueryInstances(Ns, $"SELECT {columns} FROM {jobClass} WHERE InstanceID = '{WqlString(jobId)}'");
            if (jobs.Count == 0)
            {
                // A job that is gone has been cleaned up, which only happens after it finished; it does not say how it ended.
                if (missingJobIsDone)
                {
                    return;
                }

                throw new HyperWardException(
                    ErrorCode.BackendFailure, $"{what} started a job that could not be found, so whether it worked is unknown.");
            }

            var state = Convert.ToUInt32(jobs[0]["JobState"]);
            if (state == 7)
            {
                return;
            }

            if (state >= 8)
            {
                if (cancelled)
                {
                    throw JobWatch.Cancelled(what);
                }

                var detail = jobs[0]["ErrorDescription"] as string;
                throw MethodFailure(what, Convert.ToUInt32(jobs[0]["ErrorCode"] ?? 0u), detail, family);
            }

            if (watched
                && JobWatch.Report(Convert.ToInt32(jobs[0]["PercentComplete"] ?? 0))
                && !cancelled
                && jobs[0]["Cancellable"] is true)
            {
                cancelled = TerminateAccepted(() =>
                {
                    using var job = session.QueryOwned(Ns, $"SELECT * FROM {jobClass} WHERE InstanceID = '{WqlString(jobId)}'").FirstOrDefault();
                    if (job is null)
                    {
                        return null;
                    }

                    // 4 is Terminate (DMTF CIM_ConcreteJob.RequestStateChange).
                    using var terminate = watch!.NewParameterSet();
                    terminate.AddUInt16("RequestedState", 4);
                    return session.Invoke(Ns, job, "RequestStateChange", terminate);
                });
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new HyperWardException(
                    ErrorCode.Timeout,
                    $"{what} did not finish within {JobTimeout.TotalSeconds:0} seconds. Hyper-V may still be working on it: look at the result before trying again.");
            }

            Thread.Sleep(100);
        }
    }

    /// <summary>
    /// Makes a request to terminate a job; true when Hyper-V took it (0, or 4096 for a change it will make). A job can end between
    /// the poll and the request, so a request that fails or is refused is no cancel and no failure of the call: the job's own state
    /// says how it ended, and the request is made again at the next poll. Public only so that it can be tested without Hyper-V.
    /// </summary>
    public static bool TerminateAccepted(Func<CimInstance?> request)
    {
        try
        {
            return request() is { } output && Convert.ToUInt32(output["ReturnValue"]) is 0 or 4096;
        }
        catch (MiException)
        {
            return false;
        }
    }

    /// <summary>
    /// Which return-value table a method uses. Power and snapshot methods and the image service use the 32768 family;
    /// DefineSystem, ModifyResourceSettings, ModifySystemSettings and DestroySystem use 1 to 6 first (Microsoft's pages).
    /// </summary>
    public enum MethodFamily
    {
        /// <summary>The 32768..32779 family and the default.</summary>
        Image,
        /// <summary>The 32768 family where 32779 is "File not found" (CreateVirtualHardDisk's page); ImportSystemDefinition's page says "File in Use" for the same value.</summary>
        ImageFileNotFound,
        /// <summary>1 not supported, 2 failed, 3 timeout, 4 invalid parameter, 5 invalid state, 6 incompatible parameters.</summary>
        Management,
    }

    /// <summary>
    /// The return-value family of each method this backend calls, as Microsoft's method pages list them (desk-checked 2026-12-03,
    /// docs/wmi-desk-verification.md): the Management family for the methods whose table is 0 to 6 then 4096, and the 32768 family
    /// for the rest.
    /// </summary>
    public static MethodFamily FamilyOf(string method) => method switch
    {
        "DefineSystem" or "DestroySystem" or "ModifySystemSettings" or "ModifyResourceSettings" or "AddResourceSettings"
            or "RemoveResourceSettings" or "ModifySecuritySettings" => MethodFamily.Management,
        "ImportSystemDefinition" or "RealizePlannedSystem" or "ExportSystemDefinition"
            or "ModifyServiceSettings" or "GetKeyProtector" or "SetKeyProtector" or "GetVirtualSystemThumbnailImage" => MethodFamily.Image,
        "TypeText" or "PressKey" or "ReleaseKey" or "TypeKey" or "TypeCtrlAltDel" or "TypeScancodes"
            or "SetAbsolutePosition" or "ClickButton" or "SetScrollPosition" or "CopyFilesToGuest" => MethodFamily.Image,
        "CreateVirtualHardDisk" => MethodFamily.ImageFileNotFound,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "No documented return-value family is recorded for this method."),
    };

    /// <summary>
    /// A value as a WQL string literal's contents: WQL escapes a quote and a backslash with a backslash, and does not double a quote.
    /// </summary>
    public static string WqlString(string value) => value.Replace("\\", "\\\\").Replace("'", "\\'");

    /// <summary>The exception for a Hyper-V method (or job) failure code; the code tables differ by <paramref name="family"/>.</summary>
    public static HyperWardException MethodFailure(string what, uint code, string? detail, MethodFamily family = MethodFamily.Image)
    {
        var (error, text) = code switch
        {
            1 when family == MethodFamily.Management => (ErrorCode.NotImplemented, "not supported"),
            3 when family == MethodFamily.Management => (ErrorCode.Timeout, "timed out"),
            4 or 6 when family == MethodFamily.Management => (ErrorCode.InvalidArgument, "invalid or incompatible parameter"),
            5 when family == MethodFamily.Management => (ErrorCode.InvalidState, "the VM's state does not allow this"),
            32769 => (ErrorCode.AccessDenied, "access denied"),
            32773 => (ErrorCode.InvalidArgument, "invalid parameter"),
            32775 => (ErrorCode.InvalidState, "the VM's state does not allow this"),
            32774 => (ErrorCode.InvalidState, "the VM is in use"),
            32772 => (ErrorCode.Timeout, "timed out"),
            32779 when family == MethodFamily.ImageFileNotFound => (ErrorCode.NotFound, "file not found"),
            32779 => (ErrorCode.InvalidState, "a file is in use"),
            32770 => (ErrorCode.BackendFailure, "not supported"),
            _ => (ErrorCode.BackendFailure, "failed"),
        };
        return new HyperWardException(error, $"{what} {text} (Hyper-V code {code}){(string.IsNullOrEmpty(detail) ? "" : ": " + detail)}.");
    }

    private static IEnumerable<CimInstance?> GetSummaries(MiApplication app, MiSession session, MiInstance service)
    {
        // SettingData is left out: the documentation says null means every VM.
        using var parameters = app.NewParameterSet();
        parameters.AddUInt32Array("RequestedInformation", SummaryFields);
        var output = session.Invoke(Ns, service, "GetSummaryInformation", parameters);
        var returnValue = Convert.ToUInt32(output["ReturnValue"]);
        if (returnValue != 0)
        {
            throw new HyperWardException(
                returnValue == 32769 ? ErrorCode.AccessDenied : ErrorCode.BackendFailure,
                $"GetSummaryInformation returned {returnValue}.");
        }

        return output["SummaryInformation"] as CimInstance?[] ?? [];
    }

    private static T Run<T>(Func<MiApplication, MiSession, T> call)
    {
        try
        {
            using var app = MiApplication.Initialize("hyperward/0.0.1");
            using var session = app.NewLocalSession();
            return call(app, session);
        }
        catch (MiException ex)
        {
            var code = ex.Result == MiResult.AccessDenied ? ErrorCode.AccessDenied : ErrorCode.BackendFailure;
            throw new HyperWardException(code, ex.Message);
        }
    }
}
