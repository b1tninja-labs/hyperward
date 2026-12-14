using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>One virtual switch. <see cref="Allowed"/> is whether <c>whoami</c>'s switch policy lets an adapter connect to it.</summary>
public sealed record SwitchRow(SwitchInfo Info, bool Allowed)
{
    public string Name => DisplayText.Clean(Info.Name);

    public string ShortId => Info.Id.ToString("N")[..8];

    public string Type => Info.Type is null ? "type unknown" : DisplayText.Clean(Info.Type);

    public string Connecting => Allowed ? "Allowed" : "Not allowed";

    public string AccessibleName => $"{Name}, {Type}, connecting {Connecting}";
}

/// <summary>One network adapter of the chosen VM.</summary>
public sealed record NicRow(NicInfo Info, string Switch)
{
    public string Name => DisplayText.Clean(Info.Name);

    public string Kind => DisplayText.Clean(Info.Kind);

    public string Mac => DisplayText.Clean(Info.MacAddress ?? "not assigned");

    public string AccessibleName => $"{Name}, {Switch}";
}

/// <summary>A switch to connect to, or none (a null id).</summary>
public sealed record SwitchChoice(Guid? Id, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Screen 3.7: the host's switches and the chosen VM's adapters.</summary>
public sealed class NetworkViewModel : DeviceScreenViewModel
{
    private const string Private = "private";
    private const string NoneAllowed = "Your policy allows connecting to none of the switches on this host.";
    private const string NoSwitches = "There are no virtual switches on this host.";
    private static readonly SwitchChoice Disconnected = new(null, "Not connected");

    private SwitchRow? _selectedSwitch;
    private NicRow? _selectedNic;
    private SwitchChoice? _target;
    private SwitchChoice _addTarget = Disconnected;
    private string _newSwitchName = "";
    private string _newAdapterName = "";
    private string _switchNote = "";

    public NetworkViewModel(ActivityLog activity, IUserPrompts prompts, VmListViewModel vms)
        : base("3.7", "Switches and adapters", activity, prompts, vms,
            "list_vswitches", "create_vswitch", "delete_vswitch", "list_vm_nics", "add_vm_nic", "connect_vm_nic", "remove_vm_nic")
    {
        AddTargets.Add(Disconnected);
        CreateSwitch = new UiAction("CreateSwitch", "Create private switch", WhyNotCreateSwitch, CreateSwitchAsync);
        DeleteSwitch = new UiAction("DeleteSwitch", "Delete switch...", WhyNotDeleteSwitch, DeleteSwitchAsync);
        AddNic = new UiAction("AddAdapter", "Add adapter", () => WhyNotOnMachine("add_vm_nic"), AddNicAsync);
        ConnectNic = new UiAction("ConnectAdapter", "Connect...", WhyNotConnect, () => ConnectAsync(Target!));
        DisconnectNic = new UiAction(
            "DisconnectAdapter",
            "Disconnect...",
            () => WhyNotOnNic("connect_vm_nic") ?? (SelectedNic!.Info.SwitchId is null ? "The adapter is not connected." : null),
            () => ConnectAsync(Disconnected));
        RemoveNic = new UiAction("RemoveAdapter", "Remove...", () => WhyNotOnNic("remove_vm_nic"), RemoveAsync);
        Refresh = new UiAction("RefreshNetwork", "Refresh", () => Context is null ? "Not connected to the broker." : null, RefreshAsync);
    }

    public ObservableCollection<SwitchRow> Switches { get; } = [];

    public ObservableCollection<NicRow> Nics { get; } = [];

    /// <summary>Only the switches the switch policy allows.</summary>
    public ObservableCollection<SwitchChoice> Targets { get; } = [];

    /// <summary><see cref="Targets"/> and "Not connected", for a new adapter.</summary>
    public ObservableCollection<SwitchChoice> AddTargets { get; } = [];

    public UiAction CreateSwitch { get; }

    public UiAction DeleteSwitch { get; }

    public UiAction AddNic { get; }

    public UiAction ConnectNic { get; }

    public UiAction DisconnectNic { get; }

    public UiAction RemoveNic { get; }

    public UiAction Refresh { get; }

    public SwitchRow? SelectedSwitch
    {
        get => _selectedSwitch;
        set => Change(ref _selectedSwitch, value);
    }

    public NicRow? SelectedNic
    {
        get => _selectedNic;
        set => Change(ref _selectedNic, value);
    }

    public SwitchChoice? Target
    {
        get => _target;
        set => Change(ref _target, value);
    }

    public SwitchChoice AddTarget
    {
        get => _addTarget;
        set => Change(ref _addTarget, value ?? Disconnected);
    }

    public string NewSwitchName
    {
        get => _newSwitchName;
        set => Change(ref _newSwitchName, value);
    }

    /// <summary>Optional.</summary>
    public string NewAdapterName
    {
        get => _newAdapterName;
        set => Change(ref _newAdapterName, value);
    }

    /// <summary>Says so when the policy allows connecting to none of the switches.</summary>
    public string SwitchNote
    {
        get => _switchNote;
        private set => Set(ref _switchNote, value);
    }

    protected override IEnumerable<UiAction> AllActions => [CreateSwitch, DeleteSwitch, AddNic, ConnectNic, DisconnectNic, RemoveNic, Refresh];

    protected override void ClearMachine()
    {
        Nics.Clear();
        SelectedNic = null;
    }

    protected override void ClearHost()
    {
        Switches.Clear();
        Targets.Clear();
        SelectedSwitch = null;
        Target = null;
        AddTarget = Disconnected;
        SwitchNote = "";
    }

    protected override async Task<string> LoadAsync(BrokerContext context)
    {
        if (context.WhyNot("list_vswitches") is { } why)
        {
            return why;
        }

        // The same rule the broker applies, from the policy it reported. It only narrows the choices; the broker decides.
        var policy = new SwitchPolicy(context.Who.Switches.Types, context.Who.Switches.Ids);
        var switches = (await context.Client.ListVSwitchesAsync())
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(s => new SwitchRow(s, policy.Allows(s)))
            .ToList();
        var (chosenSwitch, target, addTarget) = (SelectedSwitch?.Info.Id, Target?.Id, AddTarget.Id);
        Replace(Switches, switches);
        SelectedSwitch = Switches.FirstOrDefault(s => s.Info.Id == chosenSwitch);
        List<SwitchChoice> allowed = [.. switches.Where(s => s.Allowed).Select(s => new SwitchChoice(s.Info.Id, $"{s.Name} ({s.ShortId})"))];
        Replace(Targets, allowed);
        Replace(AddTargets, [Disconnected, .. allowed]);
        Target = Targets.FirstOrDefault(c => c.Id == target);
        AddTarget = AddTargets.FirstOrDefault(c => c.Id == addTarget) ?? Disconnected;
        SwitchNote = switches.Count == 0 ? NoSwitches : allowed.Count == 0 ? NoneAllowed : "";

        if (context.WhyNot("list_vm_nics") is { } whyNics)
        {
            return whyNics;
        }

        if (Machine is not { } machine)
        {
            return "Select a virtual machine to see its adapters.";
        }

        var nics = await context.Client.ListVmNicsAsync(machine.Id);
        if (machine != Machine)
        {
            return "";
        }

        var chosen = SelectedNic?.Info.Id;
        Replace(Nics, [.. nics.Select(n => new NicRow(n, SwitchText(n.SwitchId)))]);
        SelectedNic = Nics.FirstOrDefault(n => n.Info.Id == chosen);
        return nics.Count == 0 ? "The VM has no adapters." : "";
    }

    private string SwitchText(Guid? id) =>
        id is null ? Disconnected.Label : Switches.FirstOrDefault(s => s.Info.Id == id)?.Name ?? $"Unknown switch {id}";

    private string? WhyNotCreateSwitch()
    {
        if (WhyNotHost("create_vswitch") is { } why)
        {
            return why;
        }

        if (!Context!.Who.Switches.Types.Contains(Private))
        {
            return "Your policy does not allow creating private switches.";
        }

        return NewSwitchName.Length == 0 ? "Enter a name for the switch." : null;
    }

    private string? WhyNotDeleteSwitch()
    {
        if (WhyNotHost("delete_vswitch") is { } why)
        {
            return why;
        }

        if (SelectedSwitch is not { } row)
        {
            return "Select a switch.";
        }

        // Deleting needs the exact name typed, which cannot be done for characters that are not shown.
        return row.Name == row.Info.Name ? null : "The name has characters that cannot be shown or typed. Delete it with another tool.";
    }

    private string? WhyNotOnNic(string op) => WhyNotOnMachine(op) ?? (SelectedNic is null ? "Select an adapter." : null);

    private string? WhyNotConnect()
    {
        if (WhyNotOnNic("connect_vm_nic") is { } why)
        {
            return why;
        }

        if (Targets.Count == 0)
        {
            return Switches.Count == 0 ? NoSwitches : NoneAllowed;
        }

        if (Target is null)
        {
            return "Choose a switch.";
        }

        return SelectedNic!.Info.SwitchId == Target.Id ? "The adapter is already connected to that switch." : null;
    }

    private Task CreateSwitchAsync()
    {
        var request = new CreateSwitchRequest(NewSwitchName, Private);
        return ChangeAsync("create_vswitch", request.Name, null, (context, _) => context.Client.CreateVSwitchAsync(request));
    }

    private Task DeleteSwitchAsync()
    {
        var row = SelectedSwitch!;
        return ChangeAsync(
            "delete_vswitch",
            row.Info.Name,
            null,
            (context, _) => context.Client.DeleteVSwitchAsync(row.Info.Id),
            new ConfirmationViewModel(
                "Delete virtual switch",
                $"{row.Name} ({row.ShortId}). It is refused while adapters use it, and no adapter is changed.",
                "Delete",
                row.Name),
            async context => (await context.Client.ListVSwitchesAsync()).Any(s => s.Id == row.Info.Id && s.Name == row.Info.Name)
                ? null
                : "The switch changed while you were looking.");
    }

    private Task AddNicAsync()
    {
        var machine = Machine!;
        var request = new AddNicRequest(NewAdapterName.Length == 0 ? null : NewAdapterName, AddTarget.Id);
        return ChangeAsync("add_vm_nic", machine.RawName, machine, (context, state) => context.Client.AddVmNicAsync(machine.Id, request, state));
    }

    private Task ConnectAsync(SwitchChoice target)
    {
        var machine = Machine!;
        var nic = SelectedNic!;
        var disconnect = target.Id is null;
        var consequence = disconnect
            ? $"It is disconnected from {nic.Switch}."
            : nic.Info.SwitchId is null
                ? $"It is connected to {target.Label}."
                : $"It is connected to {target.Label}. Its present connection ({nic.Switch}) is replaced.";
        return ChangeAsync(
            "connect_vm_nic",
            machine.RawName,
            machine,
            (context, state) => context.Client.ConnectVmNicAsync(machine.Id, nic.Info.Id, target.Id, state),
            new ConfirmationViewModel(
                disconnect ? "Disconnect network adapter" : "Connect network adapter",
                $"{machine.Name} ({machine.ShortId}), {nic.Name}. {consequence}",
                disconnect ? "Disconnect" : "Connect"),
            context => NicChangedAsync(context, nic.Info));
    }

    private Task RemoveAsync()
    {
        var machine = Machine!;
        var nic = SelectedNic!;
        return ChangeAsync(
            "remove_vm_nic",
            machine.RawName,
            machine,
            (context, state) => context.Client.RemoveVmNicAsync(machine.Id, nic.Info.Id, state),
            new ConfirmationViewModel(
                "Remove network adapter", $"{machine.Name} ({machine.ShortId}), {nic.Name}. The adapter is removed from the VM.", "Remove"),
            context => NicChangedAsync(context, nic.Info));
    }

    private static async Task<string?> NicChangedAsync(BrokerContext context, NicInfo seen) =>
        (await context.Client.ListVmNicsAsync(seen.VmId)).Any(n => n.Id == seen.Id && n.Name == seen.Name && n.SwitchId == seen.SwitchId)
            ? null
            : "The adapter changed while you were looking.";

    private void Change<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Set(ref field, value, name))
        {
            UpdateActions();
        }
    }
}
