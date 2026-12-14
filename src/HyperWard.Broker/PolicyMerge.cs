using HyperWard.Core;

namespace HyperWard.Broker;

/// <summary>
/// Combines the policies of every config entry a caller matches into the most restrictive one. A tier is granted only if every
/// entry grants it; a VM scope is the intersection of the scopes (an entry with no scope does not widen the others); each limit is
/// the smallest; the attach roots, the export roots and switch ids and types are those both entries allow; fixed disks and trusting existing disks
/// need every entry to say yes. It can only narrow, so the order of entries in the file does not matter and a broad group cannot
/// widen a narrow entry.
/// </summary>
public static class PolicyMerge
{
    /// <summary>The most restrictive of two policies.</summary>
    public static Policy Intersect(Policy a, Policy b)
    {
        var tiers = a.Granted.Intersect(b.Granted);
        IEnumerable<Guid>? vms = (a.VmScope, b.VmScope) switch
        {
            (null, null) => null,
            (null, { } only) => only,
            ({ } only, null) => only,
            ({ } x, { } y) => x.Intersect(y),
        };
        var limits = new PolicyLimits(
            Math.Min(a.Limits.MemoryMb, b.Limits.MemoryMb),
            Math.Min(a.Limits.Processors, b.Limits.Processors),
            Math.Min(a.Limits.Vms, b.Limits.Vms),
            Math.Min(a.Limits.DiskGb, b.Limits.DiskGb),
            a.Limits.AllowFixedDisks && b.Limits.AllowFixedDisks,
            a.Limits.AllowTpm && b.Limits.AllowTpm);

        // A switch id one policy lists and the other only allows by type is dropped: the merge cannot see the switch's type.
        var switches = new SwitchPolicy(
            a.Switches.AllowedTypes.Intersect(b.Switches.AllowedTypes, StringComparer.OrdinalIgnoreCase),
            a.Switches.AllowedIds.Intersect(b.Switches.AllowedIds),
            a.Switches.AllowedAdapters.Intersect(b.Switches.AllowedAdapters, StringComparer.OrdinalIgnoreCase));
        return new Policy(tiers, vms, limits, a.Paths.Intersect(b.Paths), switches, a.TrustExistingDisks && b.TrustExistingDisks, a.ExportPaths.Intersect(b.ExportPaths), a.CopyPaths.Intersect(b.CopyPaths));
    }
}
