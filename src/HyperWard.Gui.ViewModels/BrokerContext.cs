using HyperWard.Broker.Client;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>One connection to the broker with what it said about the caller and itself.</summary>
public sealed record BrokerContext(BrokerClient Client, WhoAmI Who, BrokerCapabilities Capabilities)
{
    /// <summary>
    /// Why the caller cannot use an operation, from <c>capabilities</c> and <c>whoami</c>, or null. A convenience: the broker decides.
    /// </summary>
    public string? WhyNot(string op, Guid? vm = null)
    {
        if (Capabilities.Find(op) is not { } row)
        {
            return $"This broker does not offer {op}.";
        }

        if (row.Status == OpStatus.NotImplemented)
        {
            return "Not available on this host.";
        }

        if (row.Tier is { } tier && !Who.Has(tier))
        {
            return $"Needs tier {TierNames.ToName(tier)}.";
        }

        // Reads are never limited by a scope. A change that names no VM is refused to a scoped caller.
        if (row.Tier is not (null or Tier.Read) && Who.Vms is not null)
        {
            if (!row.NamesVm)
            {
                return "Not offered to an account with a VM scope.";
            }

            if (vm is { } id && !Who.InScope(id))
            {
                return "This VM is not in your scope.";
            }
        }

        return null;
    }

    /// <summary>True when the operation has not been verified on a real Hyper-V.</summary>
    public bool IsUnverified(string op) => Capabilities.Find(op)?.Status == OpStatus.Written;
}
