using HyperWard.Core;
using NativeCim;

namespace HyperWard.Wmi;

/// <summary>One Hyper-V VM change decoded from an indication: the VM as it now is, or null when it was deleted.</summary>
public readonly record struct VmIndication(Guid Id, VmInfo? Vm);

/// <summary>
/// Turns an Msvm_ComputerSystem instance-event snapshot (<c>__InstanceCreationEvent</c>, <c>__InstanceModificationEvent</c>,
/// <c>__InstanceDeletionEvent</c>) into a <see cref="VmIndication"/>. Pure, so it is tested without Hyper-V. Every doubtful input maps to
/// null ("ignore it"): an event is only a hint, and the hub's periodic poll repairs whatever an ignored event would have said.
/// </summary>
public static class VmIndicationMapper
{
    /// <summary>The Caption of the host's own Msvm_ComputerSystem row; every VM's Caption is "Virtual Machine".</summary>
    public const string HostCaption = "Hosting Computer System";

    /// <summary>The event class names this mapper understands.</summary>
    public const string Creation = "__InstanceCreationEvent";

    /// <summary>See <see cref="Creation"/>.</summary>
    public const string Modification = "__InstanceModificationEvent";

    /// <summary>See <see cref="Creation"/>.</summary>
    public const string Deletion = "__InstanceDeletionEvent";

    /// <summary>Maps one indication, or returns null when it is not a usable VM change.</summary>
    public static VmIndication? Map(CimInstance? indication)
    {
        if (indication is null)
        {
            return null;
        }

        var deletion = string.Equals(indication.ClassName, Deletion, StringComparison.OrdinalIgnoreCase);
        if (!deletion
            && !string.Equals(indication.ClassName, Creation, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(indication.ClassName, Modification, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (indication.GetInstance("TargetInstance") is not { } target
            || !string.Equals(target.ClassName, "Msvm_ComputerSystem", StringComparison.OrdinalIgnoreCase)
            || string.Equals(target["Caption"] as string, HostCaption, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(target["Name"] as string, out var id))
        {
            return null;
        }

        if (deletion)
        {
            return new VmIndication(id, null);
        }

        // Without a state or a name the event cannot say what the VM now is, and VmMapper would turn the gap into Unknown or an empty name
        // that the hub would then report as a change. Leave it to the resync.
        if (target["EnabledState"] is null || target["ElementName"] is not string)
        {
            return null;
        }

        try
        {
            // The same decode path ListVms uses. An event carries no generation or memory, so those stay 0 until the next resync.
            return VmMapper.Map([target], [], []) is [{ } vm] ? new VmIndication(id, vm) : null;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }
}
