using HyperWard.Core;
using NativeCim;

namespace HyperWard.Wmi;

/// <summary>
/// Turns Hyper-V WMI snapshots into <see cref="VmInfo"/>. Pure, so it is tested without Hyper-V.
/// </summary>
public static class VmMapper
{
    /// <summary>
    /// Maps Msvm_ComputerSystem.EnabledState. The v2 documentation lists 0-10; 32768 (Paused)
    /// and 32769 (Suspended) also appear, and the 32770+ range holds the transitional states.
    /// </summary>
    public static VmState MapState(ushort enabledState) => enabledState switch
    {
        2 => VmState.Running,
        3 => VmState.Off,
        6 or 32769 => VmState.Saved,
        9 or 32768 => VmState.Paused,
        4 or 10 or (>= 32770 and <= 32779) => VmState.Transitioning,
        _ => VmState.Unknown,
    };

    /// <summary>Reads the generation from VirtualSystemSubType ("Microsoft:Hyper-V:SubType:2"), or 0 if unknown.</summary>
    public static int ParseGeneration(string? subType) =>
        subType is not null
        && subType.StartsWith("Microsoft:Hyper-V:SubType:", StringComparison.OrdinalIgnoreCase)
        && int.TryParse(subType.AsSpan("Microsoft:Hyper-V:SubType:".Length), out var generation)
            ? generation
            : 0;

    /// <summary>Joins the three query results by VM GUID.</summary>
    /// <param name="systems">Msvm_ComputerSystem rows. The host's row (its Name is not a GUID) is skipped.</param>
    /// <param name="settings">Realized Msvm_VirtualSystemSettingData rows (VirtualSystemIdentifier, VirtualSystemSubType).</param>
    /// <param name="summaries">GetSummaryInformation output (Name, MemoryUsage).</param>
    public static IReadOnlyList<VmInfo> Map(
        IEnumerable<CimInstance> systems,
        IEnumerable<CimInstance> settings,
        IEnumerable<CimInstance?> summaries)
    {
        var generations = new Dictionary<Guid, int>();
        foreach (var s in settings)
        {
            if (Guid.TryParse(s["VirtualSystemIdentifier"] as string, out var id))
            {
                generations[id] = ParseGeneration(s["VirtualSystemSubType"] as string);
            }
        }

        var memory = new Dictionary<Guid, long>();
        foreach (var s in summaries)
        {
            if (s is not null && Guid.TryParse(s["Name"] as string, out var id) && s["MemoryUsage"] is { } mb)
            {
                memory[id] = Convert.ToInt64(mb);
            }
        }

        var vms = new List<VmInfo>();
        foreach (var cs in systems)
        {
            if (!Guid.TryParse(cs["Name"] as string, out var id))
            {
                continue;
            }

            var state = cs["EnabledState"] is { } es ? MapState(Convert.ToUInt16(es)) : VmState.Unknown;
            var onTimeMs = cs["OnTimeInMilliseconds"] is { } ms ? Convert.ToInt64(ms) : 0;
            vms.Add(new VmInfo(
                id,
                cs["ElementName"] as string ?? string.Empty,
                state,
                generations.GetValueOrDefault(id),
                memory.GetValueOrDefault(id),
                state == VmState.Off ? 0 : onTimeMs / 1000));
        }

        vms.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return vms;
    }
}
