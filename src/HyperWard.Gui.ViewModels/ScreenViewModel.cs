using System.Collections.ObjectModel;
using HyperWard.Broker.Client;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>
/// A screen of docs/gui-design.md section 3. This base class is also the placeholder for a screen that is not built: it says so and
/// lists, per operation, whether this caller could use it.
/// </summary>
public class ScreenViewModel(string section, string title, params string[] operations) : ObservableObject
{
    private string _badge = "";

    public string Section { get; } = section;

    public string Title { get; } = title;

    public IReadOnlyList<string> Operations { get; } = operations;

    public virtual bool IsBuilt => false;

    /// <summary>"Not yet verified on a real host" when an operation here is not verified on Hyper-V.</summary>
    public string Badge
    {
        get => _badge;
        private set => Set(ref _badge, value);
    }

    /// <summary>One line per operation.</summary>
    public ObservableCollection<string> Availability { get; } = [];

    public virtual void Update(BrokerContext? context)
    {
        Availability.Clear();
        foreach (var op in Operations)
        {
            var why = context is null ? "Not connected to the broker." : context.WhyNot(op);
            Availability.Add($"{op}: {why ?? "available to this account."}");
        }

        Badge = context is not null && Operations.Any(context.IsUnverified) ? "Not yet verified on a real host." : "";
    }

    public override string ToString() => Title;
}

/// <summary>Screen 3.9: <c>whoami</c> in full, read only, and the audit table (<see cref="Audit"/>).</summary>
public sealed class PolicyViewModel(VmListViewModel vms, ActivityLog activity) : ScreenViewModel("3.9", "Policy and audit", "audit_tail")
{
    public ObservableCollection<string> Policy { get; } = [];

    public AuditViewModel Audit { get; } = new(vms, activity);

    public override bool IsBuilt => true;

    public override void Update(BrokerContext? context)
    {
        base.Update(context);
        Audit.Update(context);
        Policy.Clear();
        if (context is not null)
        {
            foreach (var line in Describe(context.Who))
            {
                Policy.Add(DisplayText.Clean(line, 1000));
            }
        }
    }

    internal static IEnumerable<string> Describe(WhoAmI who)
    {
        yield return $"Caller: {who.Caller}";
        yield return $"Broker account: {who.Server}";
        yield return $"Broker version {who.BrokerVersion}, protocol {who.ProtocolVersion}";

        // Tiers are independent grants, so they are listed and never ranked.
        yield return "Tiers: " + (who.Tiers.Count == 0 ? "none" : string.Join(", ", who.Tiers));
        yield return "VM scope: " + (who.Vms is null ? "every VM" : string.Join(", ", who.Vms));
        yield return $"Limits: {who.Limits.MemoryMb} MB memory, {who.Limits.Processors} processors, {who.Limits.Vms} VMs, {who.Limits.DiskGb} GB disk, fixed disks {(who.Limits.FixedDisks ? "allowed" : "not allowed")}";
        yield return "Disk directories: " + (who.Paths.Count == 0 ? "none" : string.Join(", ", who.Paths));
        yield return "Export directories: " + (who.ExportPaths.Count == 0 ? "none" : string.Join(", ", who.ExportPaths));
        yield return "Switch types: " + (who.Switches.Types.Count == 0 ? "none" : string.Join(", ", who.Switches.Types));
        yield return "Switch ids: " + (who.Switches.Ids.Count == 0 ? "none" : string.Join(", ", who.Switches.Ids));
        yield return "Held for an operator's approval: " + (who.ApprovalOps.Count == 0 ? "nothing" : string.Join(", ", who.ApprovalOps));
        yield return $"Existing disks: {(who.TrustExistingDisks ? "trusted" : "not trusted")}; disk inspector {(who.VhdInspector ? "configured" : "not configured")}";
    }

    internal static string Summary(WhoAmI who) =>
        DisplayText.Clean($"{who.Caller} via broker {who.Server}. Tiers: {(who.Tiers.Count == 0 ? "none" : string.Join(", ", who.Tiers))}. Scope: {(who.Vms is null ? "every VM" : who.Vms.Count + " VM(s)")}.", 1000);
}
