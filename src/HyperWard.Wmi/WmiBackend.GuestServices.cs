using HyperWard.Core;

namespace HyperWard.Wmi;

/// <summary>
/// The guest integration services over WMI: the data exchange (KVP) items and the guest service interface's file copy.
/// Desk facts from Microsoft's Msvm_KvpExchangeComponent, Msvm_GuestFileService, CopyFilesToGuest and
/// Msvm_CopyFileToGuestSettingData pages. Read on a host (2026-12-14, a running Windows Server 2025 guest): the exchange items
/// are CIM-XML INSTANCE texts, and one Msvm_GuestFileService exists per VM with SystemName the VM id and EnabledState 3 while
/// the Guest Service Interface is off; the copy ran there too (docs/real-host-verification.md, "Guest integration services").
/// </summary>
public sealed partial class WmiBackend
{
    private const ushort EnabledStateEnabled = 2;

    /// <inheritdoc />
    public GuestInfoRaw GetGuestInfo(Guid vmId) => WithVm(vmId, (_, session, _, _) =>
    {
        var components = session.QueryInstances(Ns, $"SELECT * FROM Msvm_KvpExchangeComponent WHERE SystemName = '{vmId:D}'");

        // OperationalStatus 2 is OK and 3 is "negotiated an older protocol version"; anything else is not answering.
        return components.Count > 0 && components[0]["OperationalStatus"] is ushort[] { Length: > 0 } status && status[0] is 2 or 3
            ? new GuestInfoRaw(true, DataItems(components[0]["GuestIntrinsicExchangeItems"]), DataItems(components[0]["GuestExchangeItems"]))
            : new GuestInfoRaw(false, [], []);
    });

    /// <inheritdoc />
    public void CopyFileToGuest(Guid vmId, GuestCopyRequest request) => WithVm(vmId, (app, session, _, _) =>
    {
        var services = session.QueryOwned(Ns, $"SELECT * FROM Msvm_GuestFileService WHERE SystemName = '{vmId:D}'");
        try
        {
            if (services.Count == 0)
            {
                throw new HyperWardException(ErrorCode.InvalidState, "The VM has no guest file service (is it running?).");
            }

            var state = session.QueryInstances(Ns, $"SELECT EnabledState FROM Msvm_GuestFileService WHERE SystemName = '{vmId:D}'");
            if (state.Count == 0 || Convert.ToUInt16(state[0]["EnabledState"] ?? (ushort)0) != EnabledStateEnabled)
            {
                throw new HyperWardException(
                    ErrorCode.InvalidState,
                    "The Guest Service Interface is off for this VM, so nothing was copied. The operator turns it on with "
                    + "Enable-VMIntegrationService -VMName <name> -Name 'Guest Service Interface'.");
            }

            var setting = ResourceXml(
                "Msvm_CopyFileToGuestSettingData",
                ("SourcePath", "string", request.Source),
                ("DestinationPath", "string", request.Destination),
                ("OverwriteExisting", "boolean", request.Overwrite ? "true" : "false"),
                ("CreateFullPath", "boolean", request.CreateDirectories ? "true" : "false"));
            using var parameters = app.NewParameterSet();
            parameters.AddStringArray("CopyFileToGuestSettings", [setting]);
            var output = session.Invoke(Ns, services[0], "CopyFilesToGuest", parameters);

            // The copy's job is a CIM_ConcreteJob but not a Msvm_ConcreteJob, and a job that cannot be found says nothing about a file.
            try
            {
                WaitForMethod(session, output, "copy file to guest", FamilyOf("CopyFilesToGuest"), "CIM_ConcreteJob", missingJobIsDone: false, watch: app);
            }
            catch (HyperWardException e) when (CopyFailure(e.Message, request) is { } clearer)
            {
                throw clearer;
            }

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

    /// <summary>
    /// What a failed copy means, from the Win32 result in the job's description: the job's own code does not say it (on a host,
    /// 2026-12-14, a missing guest directory came back as 32779, "a file is in use"). Null for anything else.
    /// </summary>
    public static HyperWardException? CopyFailure(string message, GuestCopyRequest request)
    {
        if (message.Contains("(0x80070050)", StringComparison.Ordinal))
        {
            return new HyperWardException(ErrorCode.InvalidState, $"{request.Destination} already exists in the guest, so nothing was copied. Ask with overwrite to replace it.");
        }

        return message.Contains("(0x80070002)", StringComparison.Ordinal) || message.Contains("(0x80070003)", StringComparison.Ordinal)
            ? new HyperWardException(ErrorCode.NotFound, $"The directory for {request.Destination} does not exist in the guest, so nothing was copied. Ask with create_directories to make it.")
            : null;
    }

    private static List<KeyValuePair<string, string>> DataItems(object? value) =>
        value is IEnumerable<string> texts
            ? [.. texts.Select(GuestServiceOperations.ParseDataItem).OfType<KeyValuePair<string, string>>()]
            : [];
}
