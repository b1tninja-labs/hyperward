using System.Text.RegularExpressions;
using HyperWard.Core;
using NativeCim;

namespace HyperWard.Wmi;

/// <summary>
/// What a planned system's settings say, turned into the <see cref="ImportPlan"/> that <c>TransferOperations.CheckPlan</c> checks.
/// It runs on plain <see cref="CimInstance"/> rows so it is tested without Hyper-V. The rule is fail-closed: a setting that could
/// reach the host outside every policy here (a named pipe, a physical adapter, a PCI device, a Fibre Channel or GPU setting) is
/// refused, any host path is handed to the path policy, and a plan is marked <see cref="ImportPlan.Reported"/> only when it found
/// the memory and processor settings of the planned system itself. Written from Microsoft's class pages; not run against Hyper-V.
/// </summary>
public static class ImportLogic
{
    /// <summary>Classes refused outright when present: they hand the guest a piece of the host that no policy here covers.</summary>
    private static readonly string[] RefusedClassFragments = ["PciExpress", "FibreChannel", "Gpu"];

    private const string Ethernet = "Msvm_EthernetPortAllocationSettingData";
    private const string Memory = "Msvm_MemorySettingData";
    private const string SecurityData = "Msvm_SecuritySettingData";
    private const string Processor = "Msvm_ProcessorSettingData";

    /// <summary>Reads the device settings of a planned system.</summary>
    /// <param name="planId">The planned system's name, which is the plan's handle.</param>
    /// <param name="name">The planned system's display name.</param>
    /// <param name="settings">Every setting associated with the planned system's own Msvm_VirtualSystemSettingData.</param>
    /// <param name="snapshotSettings">Every setting associated with the VSSDs of the planned system's snapshots: their disks are attached on realize too, so they are checked like the rest.</param>
    /// <exception cref="HyperWardException">PolicyDenied for something that reaches the host outside every policy, BackendFailure for a shape it cannot read.</exception>
    public static ImportPlan Interpret(string planId, string name, IReadOnlyList<CimInstance> settings, IReadOnlyList<CimInstance> snapshotSettings)
    {
        var paths = new List<string>();
        var switches = new List<Guid>();
        long? memory = null;
        int? processors = null;
        var tpm = false;

        foreach (var row in settings.Concat(snapshotSettings))
        {
            if (Is(row, "Msvm_VirtualSystemSettingData"))
            {
                continue;
            }

            if (RefusedClassFragments.FirstOrDefault(f => row.ClassName.Contains(f, StringComparison.OrdinalIgnoreCase)) is not null)
            {
                throw new HyperWardException(
                    ErrorCode.PolicyDenied, $"Policy denies vm_import: the definition contains a {row.ClassName} setting, which hands the guest part of the host.");
            }

            if (Is(row, SecurityData))
            {
                // TpmEnabled is the documented switch; a key protector alone also means the definition was made for a TPM.
                // A value of another shape is read as "has one": the check is for refusing, so doubt refuses.
                tpm |= row["TpmEnabled"] is not false || row["KeyProtector"] is byte[] { Length: > 0 };
                continue;
            }

            var host = HostResources(row);
            if (Is(row, Ethernet))
            {
                // Empty means a disconnected adapter. Anything else must be a virtual switch: a physical adapter path would bridge the guest to the host's network.
                if (host.Count > 0 && !string.IsNullOrEmpty(host[0]))
                {
                    switches.Add(NetworkLogic.SwitchIdOf(row)
                        ?? throw new HyperWardException(
                            ErrorCode.PolicyDenied, $"Policy denies vm_import: the definition connects an adapter to {host[0]}, which is not a virtual switch."));
                }

                continue;
            }

            if (row["Connection"] is string[] connection && connection.FirstOrDefault(c => !string.IsNullOrEmpty(c)) is { } pipe)
            {
                throw new HyperWardException(
                    ErrorCode.PolicyDenied, $"Policy denies vm_import: a {row.ClassName} setting in the definition names a host connection ({pipe}).");
            }

            // Any other host resource is a file (a disk, an ISO, a floppy image) or something the path policy refuses by shape.
            paths.AddRange(host.Where(h => !string.IsNullOrEmpty(h))!);

            if (Is(row, Memory))
            {
                var quantity = Quantity(row, "memory");

                // With dynamic memory the guest may grow from VirtualQuantity (the startup size) up to Limit (the maximum), so the cap
                // applies to the larger. A static VM's Limit is not used by Hyper-V (it reports a default of 1 TB), so it is not counted.
                if (row["DynamicMemoryEnabled"] is { } dynamic)
                {
                    if (dynamic is not bool enabled)
                    {
                        throw new HyperWardException(ErrorCode.BackendFailure, "A memory setting in the definition has a DynamicMemoryEnabled this backend cannot read.");
                    }

                    if (enabled)
                    {
                        quantity = Math.Max(quantity, Quantity(row, "memory", "Limit"));
                    }
                }

                memory = Math.Max(memory ?? 0, quantity);
            }
            else if (Is(row, Processor))
            {
                var quantity = (int)Math.Min(Quantity(row, "processor"), int.MaxValue);
                processors = Math.Max(processors ?? 0, quantity);
            }
        }

        // Memory and processors must come from the planned system itself, not only from a snapshot. A plan without them is not reported.
        var reported = settings.Any(s => Is(s, Memory)) && settings.Any(s => Is(s, Processor));
        return new ImportPlan(planId, name, paths, memory, processors, switches, reported, tpm);
    }

    private static bool Is(CimInstance row, string className) => string.Equals(row.ClassName, className, StringComparison.OrdinalIgnoreCase);

    private static long Quantity(CimInstance row, string what, string property = "VirtualQuantity")
    {
        try
        {
            var value = row[property] ?? throw new HyperWardException(ErrorCode.BackendFailure, $"A {what} setting in the definition has no {property}.");
            return Convert.ToInt64(value);
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"A {what} setting in the definition has an unreadable {property}.");
        }
    }

    /// <summary>HostResource as a list; empty when absent; a value of another shape is refused rather than ignored.</summary>
    private static IReadOnlyList<string?> HostResources(CimInstance row) => row["HostResource"] switch
    {
        null => [],
        string[] list => list,
        _ => throw new HyperWardException(ErrorCode.BackendFailure, $"A {row.ClassName} setting in the definition has a HostResource this backend cannot read."),
    };

    /// <summary>Whether a text is a Hyper-V system name (a GUID), the only plan handle that may reach a query.</summary>
    public static bool IsPlanId(string? text) => text is not null && Regex.IsMatch(text, "^[0-9A-Fa-f]{8}-([0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}\\z");
}
