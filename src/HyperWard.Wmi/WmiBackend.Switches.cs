using HyperWard.Core;
using NativeCim;

namespace HyperWard.Wmi;

/// <summary>
/// Internal and external virtual switches. Internal passed on a host (2026-12-12); external has not run. See <see cref="SwitchLogic"/> for the pages this follows and for
/// what is unverified. <see cref="CreateSwitch"/> in WmiBackend.Network.cs calls these three steps: plan the ports before
/// DefineSystem, and read back what DefineSystem made before reporting success. A switch that fails the read-back is removed
/// by the same cleanup that removes a switch whose DefineSystem failed.
/// </summary>
public sealed partial class WmiBackend
{
    /// <summary>What a switch creation will send and later check.</summary>
    private sealed record SwitchPlan(string? PortXml, CimInstance? Adapter, HashSet<string> SettingIdsBefore);

    /// <summary>
    /// The ResourceSettings for DefineSystem. Private: none. Internal: one port naming the host's Msvm_ComputerSystem
    /// (the row whose Caption is "Hosting Computer System"). External: one port naming the physical adapter, refused first if
    /// no adapter has that name or another switch already uses it.
    /// </summary>
    private static SwitchPlan PlanSwitchPorts(MiSession session, CreateSwitchRequest request)
    {
        var type = request.Type.ToLowerInvariant();
        var before = PortSettingIds(session);
        switch (type)
        {
            case "private":
                return new SwitchPlan(null, null, before);
            case "internal":
            {
                var hosts = session.QueryInstances(Ns, "SELECT Name FROM Msvm_ComputerSystem WHERE Caption = 'Hosting Computer System'");
                return hosts.Count == 1
                    ? new SwitchPlan(SwitchLogic.PortXml(request.Name + "_Internal", SwitchLogic.HostPath(hosts[0])), null, before)
                    : throw new HyperWardException(ErrorCode.BackendFailure, $"{hosts.Count} hosting computer systems were found where one was expected.");
            }

            case "external":
            {
                if (string.IsNullOrEmpty(request.Adapter))
                {
                    throw new HyperWardException(ErrorCode.InvalidArgument, "An external switch needs the name of a physical adapter.");
                }

                var adapters = session.QueryInstances(Ns, "SELECT * FROM Msvm_ExternalEthernetPort");
                var adapter = SwitchLogic.FindAdapter(adapters, request.Adapter);
                SwitchLogic.RequireAdapterFree(adapter, session.QueryInstances(Ns, "SELECT * FROM Msvm_EthernetPortAllocationSettingData"));
                return new SwitchPlan(SwitchLogic.PortXml(request.Name + "_External", SwitchLogic.ExternalPortPath(adapter)), adapter, before);
            }

            default:
                throw new HyperWardException(ErrorCode.InvalidArgument, $"A switch type is one of {string.Join(", ", SwitchPolicy.Types)}.");
        }
    }

    /// <summary>The InstanceIDs of every Msvm_EthernetPortAllocationSettingData now on the host, so the ones a creation adds can be told apart without a path to the switch's ports.</summary>
    private static HashSet<string> PortSettingIds(MiSession session) =>
        [.. session.QueryInstances(Ns, "SELECT InstanceID FROM Msvm_EthernetPortAllocationSettingData").Select(i => i["InstanceID"] as string ?? string.Empty)];

    /// <summary>Reads back the port settings a creation added and checks them against the request; throws BackendFailure when they differ.</summary>
    private static void VerifySwitchPorts(MiSession session, CreateSwitchRequest request, SwitchPlan plan)
    {
        var added = session.QueryInstances(Ns, "SELECT * FROM Msvm_EthernetPortAllocationSettingData")
            .Where(i => !plan.SettingIdsBefore.Contains(i["InstanceID"] as string ?? string.Empty))
            .ToList();
        SwitchLogic.VerifyCreated(request.Type.ToLowerInvariant(), plan.Adapter, added);
    }
}
