using System.Collections.Concurrent;
using HyperWard.Core;
using NativeCim;
using NativeCim.Interop;

namespace HyperWard.Wmi;

/// <summary>
/// Importing a VM, in three steps that the caller (<c>TransferOperations.Import</c>) runs in order. Written from Microsoft's pages for
/// ImportSystemDefinition, RealizePlannedSystem, Msvm_PlannedComputerSystem and Msvm_VirtualSystemSettingData; passed on a host (2026-12-12).
/// <list type="number">
/// <item>PlanImport calls ImportSystemDefinition(SystemDefinitionFile, SnapshotFolder, GenerateNewSystemIdentifier = true), which
/// makes an Msvm_PlannedComputerSystem. The new system identifier is never optional here: a kept identifier could land inside a
/// caller's VM scope. The planned system's settings (its Msvm_VirtualSystemSettingData of type
/// "Microsoft:Hyper-V:System:Planned", and the devices associated with it) are read and turned into an <see cref="ImportPlan"/> by
/// <see cref="ImportLogic"/>. If anything fails here the planned system is destroyed before the failure is reported.</item>
/// <item>RealizeImport calls RealizePlannedSystem. Only a plan this process made can be realized.</item>
/// <item>DiscardImport calls DestroySystem on the planned system (Microsoft's DestroySystem page uses it on a planned VM).</item>
/// </list>
/// Imported disks stay what they were: ImportSystemDefinition copies nothing, so no imported file is recorded as made by this
/// process. The unverified points: the association that leads from the planned VSSD to its devices (the same
/// ASSOCIATORS-of-the-VSSD query the disk and adapter code uses on realized systems), that the planned VSSD's VirtualSystemIdentifier
/// is the planned system's Name, that snapshots of a planned system appear as VSSDs of type "Microsoft:Hyper-V:Snapshot:Planned"
/// with the same identifier, whether SnapshotFolder may be left out, and how the output reference of a job is returned.
/// </summary>
public sealed partial class WmiBackend
{
    private const string PlannedVssdType = "Microsoft:Hyper-V:System:Planned";
    private const string PlannedSnapshotType = "Microsoft:Hyper-V:Snapshot:Planned";

    /// <summary>The planned systems this process made and has not yet realized or destroyed. Nothing else is ever realized or destroyed here.</summary>
    private static readonly ConcurrentDictionary<string, byte> OurPlans = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ImportPlan PlanImport(ImportRequest request) => Run((app, session) =>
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

            var before = PlannedNames(session);
            using var parameters = app.NewParameterSet();
            parameters.AddString("SystemDefinitionFile", request.DefinitionPath);
            if (request.SnapshotFolder is not null)
            {
                parameters.AddString("SnapshotFolder", request.SnapshotFolder);
            }

            parameters.AddBoolean("GenerateNewSystemIdentifier", true);

            string? planId = null;
            try
            {
                var output = session.Invoke(Ns, services[0], "ImportSystemDefinition", parameters);
                var direct = (output["ImportedSystem"] as CimInstance)?["Name"] as string;
                var jobId = (output["Job"] as CimInstance)?["InstanceID"] as string;
                WaitForMethod(session, output, "import vm", watch: app);
                planId = FirstPlanId(direct, jobId is null ? null : PlannedByJob(session, jobId), PlannedNames(session).Except(before, StringComparer.OrdinalIgnoreCase));
                if (planId is null)
                {
                    throw new HyperWardException(ErrorCode.BackendFailure, "The definition was imported but the planned system could not be found afterwards.");
                }

                OurPlans[planId] = 0;
                return ReadPlan(session, planId);
            }
            catch (Exception failure)
            {
                // Whatever this call planned is destroyed before the failure is reported. A planned system found only by the
                // before/after difference is destroyed only when exactly one is new (a plan another process makes at the same moment could be mistaken for it: unlikely, and the window is one call).
                var stray = planId ?? NewSinglePlanned(session, before);
                throw AfterCleanup(failure, () => DestroyPlanned(app, session, services[0], stray));
            }
        }
        finally
        {
            foreach (var s in services)
            {
                s.Dispose();
            }
        }
    });

    /// <inheritdoc />
    public VmInfo RealizeImport(string planId)
    {
        if (!ImportLogic.IsPlanId(planId) || !OurPlans.ContainsKey(planId))
        {
            throw new HyperWardException(ErrorCode.NotFound, $"No planned import {planId}.");
        }

        var realizedId = Run((app, session) =>
        {
            var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_VirtualSystemManagementService");
            var planned = session.QueryOwned(Ns, $"SELECT * FROM Msvm_PlannedComputerSystem WHERE Name = '{planId}'");
            try
            {
                if (services.Count == 0)
                {
                    throw new HyperWardException(
                        ErrorCode.AccessDenied,
                        "Msvm_VirtualSystemManagementService is not visible. Run elevated or as a member of Hyper-V Administrators.");
                }

                if (planned.Count == 0)
                {
                    OurPlans.TryRemove(planId, out _);
                    throw new HyperWardException(ErrorCode.NotFound, $"No planned import {planId}.");
                }

                using var parameters = app.NewParameterSet();
                parameters.AddReference("PlannedSystem", planned[0]);
                var output = session.Invoke(Ns, services[0], "RealizePlannedSystem", parameters);
                var direct = (output["ResultingSystem"] as CimInstance)?["Name"] as string;
                var jobId = (output["Job"] as CimInstance)?["InstanceID"] as string;
                WaitForMethod(session, output, "realize imported vm", watch: app);
                OurPlans.TryRemove(planId, out _);

                // Microsoft's sample finds the realized system through the job's affected elements; the planned system's name is the last resort.
                var found = direct ?? (jobId is null ? null : RealizedByJob(session, jobId)) ?? planId;
                return Guid.TryParse(found, out var id)
                    ? id
                    : throw new HyperWardException(ErrorCode.BackendFailure, "The planned system was realized but the VM could not be found afterwards.");
            }
            finally
            {
                foreach (var i in services.Concat(planned))
                {
                    i.Dispose();
                }
            }
        });

        return ListVms().FirstOrDefault(v => v.Id == realizedId)
            ?? throw new HyperWardException(ErrorCode.BackendFailure, $"The planned system was realized as {realizedId:D} but that VM is not listed.");
    }

    /// <inheritdoc />
    public void DiscardImport(string planId)
    {
        if (!ImportLogic.IsPlanId(planId) || !OurPlans.ContainsKey(planId))
        {
            return; // Not ours, or already realized or destroyed: nothing to destroy, and nothing else is ever destroyed here.
        }

        Run((app, session) =>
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

                DestroyPlanned(app, session, services[0], planId);
                return 0;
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

    /// <summary>DestroySystem on a planned system of ours, if it still exists. Null or an id that is not ours is a no-op.</summary>
    private static void DestroyPlanned(MiApplication app, MiSession session, MiInstance service, string? planId)
    {
        if (planId is null || !ImportLogic.IsPlanId(planId))
        {
            return;
        }

        var planned = session.QueryOwned(Ns, $"SELECT * FROM Msvm_PlannedComputerSystem WHERE Name = '{planId}'");
        try
        {
            if (planned.Count > 0)
            {
                using var parameters = app.NewParameterSet();
                parameters.AddReference("AffectedSystem", planned[0]);
                WaitForMethod(session, session.Invoke(Ns, service, "DestroySystem", parameters), "remove the planned VM", MethodFamily.Management);
            }

            OurPlans.TryRemove(planId, out _);
        }
        finally
        {
            foreach (var p in planned)
            {
                p.Dispose();
            }
        }
    }

    /// <summary>
    /// The planned system's settings, read as the policy needs them: its own planned VSSD and each planned snapshot's VSSD, and
    /// every setting associated with them.
    /// </summary>
    private static ImportPlan ReadPlan(MiSession session, string planId)
    {
        var systems = session.QueryInstances(Ns, $"SELECT Name, ElementName FROM Msvm_PlannedComputerSystem WHERE Name = '{planId}'");
        if (systems.Count != 1)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, "The planned system could not be found to read its settings.");
        }

        var name = systems[0]["ElementName"] as string ?? string.Empty;
        var own = VssdIds(session, planId, PlannedVssdType);
        if (own.Count != 1)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"The planned system has {own.Count} settings of type {PlannedVssdType}, where one was expected.");
        }

        return ImportLogic.Interpret(planId, name, DevicesOf(session, own), DevicesOf(session, VssdIds(session, planId, PlannedSnapshotType)));
    }

    private static List<string> VssdIds(MiSession session, string planId, string type) =>
        [.. session.QueryInstances(
                Ns,
                $"SELECT InstanceID FROM Msvm_VirtualSystemSettingData WHERE VirtualSystemIdentifier = '{planId}' AND VirtualSystemType = '{type}'")
            .Select(s => s["InstanceID"] as string)
            .OfType<string>()];

    private static List<CimInstance> DevicesOf(MiSession session, IEnumerable<string> vssdIds) =>
        [.. vssdIds.SelectMany(id => session.QueryInstances(
            Ns, $"ASSOCIATORS OF {{Msvm_VirtualSystemSettingData.InstanceID=\"{WqlString(id)}\"}}"))];

    private static HashSet<string> PlannedNames(MiSession session) =>
        session.QueryInstances(Ns, "SELECT Name FROM Msvm_PlannedComputerSystem")
            .Select(i => i["Name"] as string)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The planned systems the job names as affected elements (the lookup Microsoft's sample uses for a realized one).</summary>
    private static string? PlannedByJob(MiSession session, string jobId) =>
        session.QueryInstances(
                Ns,
                $"ASSOCIATORS OF {{Msvm_ConcreteJob.InstanceID=\"{WqlString(jobId)}\"}} WHERE AssocClass = Msvm_AffectedJobElement ResultClass = Msvm_PlannedComputerSystem")
            .Select(i => i["Name"] as string)
            .FirstOrDefault(ImportLogic.IsPlanId);

    private static string? RealizedByJob(MiSession session, string jobId) =>
        session.QueryInstances(
                Ns,
                $"ASSOCIATORS OF {{Msvm_ConcreteJob.InstanceID=\"{WqlString(jobId)}\"}} WHERE AssocClass = Msvm_AffectedJobElement ResultClass = Msvm_ComputerSystem")
            .Select(i => i["Name"] as string)
            .FirstOrDefault(ImportLogic.IsPlanId);

    /// <summary>The planned system a call made: the output reference, else the job's, else the one system that was not there before. Null when none is certain.</summary>
    public static string? FirstPlanId(string? direct, string? byJob, IEnumerable<string> newNames)
    {
        if (ImportLogic.IsPlanId(direct))
        {
            return direct;
        }

        if (ImportLogic.IsPlanId(byJob))
        {
            return byJob;
        }

        var added = newNames.Where(ImportLogic.IsPlanId).ToList();
        return added.Count == 1 ? added[0] : null;
    }

    private static string? NewSinglePlanned(MiSession session, HashSet<string> before)
    {
        try
        {
            return FirstPlanId(null, null, PlannedNames(session).Except(before, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is MiException or HyperWardException)
        {
            return null;
        }
    }
}
