using System.Collections.ObjectModel;
using System.ComponentModel;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>
/// Screen 3.2. Each action is one broker request, sent with the state the person saw as <c>expect_state</c>, and ends in one activity
/// row. Used from one thread (the UI's).
/// </summary>
public sealed class VmListViewModel : ScreenViewModel
{
    private readonly ActivityLog _activity;
    private readonly IUserPrompts _prompts;
    private readonly IProcessStarter _starter;
    private readonly string? _viewer;
    private readonly ConsoleFeature _console;
    private readonly HashSet<string> _noticed = new(StringComparer.Ordinal);
    private BrokerContext? _context;
    private VmRow? _selected;
    private bool _connecting;
    private Task? _refreshing;
    private bool _again;
    private HyperWardException? _lastError;
    private string _status = "Not connected to the broker.";

    public VmListViewModel(ActivityLog activity, IUserPrompts prompts, IProcessStarter starter, string? viewer, Action<string> open, ConsoleFeature console)
        : base("3.2", "Virtual machines", "list_vms", "vm_power", "delete_vm", "subscribe")
    {
        _activity = activity;
        _prompts = prompts;
        _starter = starter;
        _viewer = viewer;
        _console = console;

        Start = Power("Start", "Start", PowerAction.Start, "off or saved", VmState.Off, VmState.Saved);
        Shutdown = Power("Shutdown", "Shut down", PowerAction.Shutdown, "running or paused", VmState.Running, VmState.Paused);
        Save = Power("Save", "Save", PowerAction.Save, "running or paused", VmState.Running, VmState.Paused);
        Pause = Power("Pause", "Pause", PowerAction.Pause, "running", VmState.Running);
        Resume = Power("Resume", "Resume", PowerAction.Resume, "paused", VmState.Paused);
        TurnOff = Power("TurnOff", "Turn off...", PowerAction.TurnOff, "running or paused", VmState.Running, VmState.Paused);
        Reset = Power("Reset", "Reset...", PowerAction.Reset, "running", VmState.Running);
        Delete = new UiAction("Delete", "Delete...", WhyNotDelete, DeleteAsync);
        TurnOffFirst = Power("TurnOffFirst", "Turn off first", PowerAction.TurnOff, "running or paused", VmState.Running, VmState.Paused);
        Connect = new UiAction("Connect", "Connect...", WhyNotConnect, ConnectAsync);
        OpenConsole = new UiAction("Console", "Console", WhyNotConsole, ShowConsole);
        NewVm = new UiAction("NewVm", "New VM", () => WhyNotElsewhere("create_vm"), () => Run(open, "3.4"));
        Import = new UiAction("Import", "Import", () => WhyNotElsewhere("import_vm"), () => Run(open, "3.8"));
        Refresh = new UiAction("Refresh", "Refresh", () => _context is null ? "Not connected to the broker." : null, RefreshAsync);

        Actions = [Start, Shutdown, Save, Pause, Resume, OpenConsole, Connect, NewVm, Import, Refresh];
        MoreActions = [TurnOff, Reset, Delete];
    }

    public override bool IsBuilt => true;

    public ObservableCollection<VmRow> Rows { get; } = [];

    public UiAction Start { get; }

    public UiAction Shutdown { get; }

    public UiAction Save { get; }

    public UiAction Pause { get; }

    public UiAction Resume { get; }

    public UiAction TurnOff { get; }

    public UiAction Reset { get; }

    public UiAction Delete { get; }

    /// <summary><see cref="TurnOff"/> offered beside a delete that the VM's state blocks. It turns off and nothing more.</summary>
    public UiAction TurnOffFirst { get; }

    /// <summary>True when this caller could delete the selected VM were it off or saved.</summary>
    public bool OfferTurnOffFirst =>
        Selected is { State: not (VmState.Off or VmState.Saved) } row && _context is { } context && context.WhyNot("delete_vm", row.Id) is null;

    /// <summary>The VM's screen, keyboard and mouse in a window of this program. Not a broker operation: see <see cref="ConsoleViewModel"/>.</summary>
    public UiAction OpenConsole { get; }

    public UiAction Connect { get; }

    public UiAction NewVm { get; }

    public UiAction Import { get; }

    public UiAction Refresh { get; }

    public IReadOnlyList<UiAction> Actions { get; }

    /// <summary>The actions that lose state or remove something.</summary>
    public IReadOnlyList<UiAction> MoreActions { get; }

    public VmRow? Selected
    {
        get => _selected;
        set
        {
            if (_selected == value)
            {
                return;
            }

            if (_selected is not null)
            {
                _selected.PropertyChanged -= OnSelectedChanged;
            }

            _selected = value;
            if (value is not null)
            {
                value.PropertyChanged += OnSelectedChanged;
            }

            Raise();
            UpdateActions();
        }
    }

    /// <summary>How current the list is, in words.</summary>
    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    public override void Update(BrokerContext? context)
    {
        base.Update(context);
        _context = context;
        UpdateActions();
    }

    /// <summary>Re-lists. Calls made while one is running are folded into one more pass. Errors go to <see cref="LastError"/>.</summary>
    public Task RefreshAsync()
    {
        if (_refreshing is { IsCompleted: false })
        {
            _again = true;
            return _refreshing;
        }

        return _refreshing = RefreshCoreAsync();
    }

    /// <summary>What the last refresh failed with, or null.</summary>
    public HyperWardException? LastError => _lastError;

    private async Task RefreshCoreAsync()
    {
        do
        {
            _again = false;
            if (_context is not { } context || context.WhyNot("list_vms") is not null)
            {
                return;
            }

            try
            {
                Merge(await context.Client.ListVmsAsync());
                _lastError = null;
            }
            catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
            {
                var error = ex as HyperWardException ?? new HyperWardException(ErrorCode.Disconnected, "The broker connection is closed.");

                // One row per run of the same failure, not one per poll.
                if (_lastError?.Code != error.Code)
                {
                    _activity.Add("list_vms", "").Fail(error);
                }

                _lastError = error;
                Status = "The list may be out of date.";
            }
        }
        while (_again);
    }

    private void Merge(IReadOnlyList<VmInfo> vms)
    {
        var present = vms.Select(v => v.Id).ToHashSet();
        for (var i = Rows.Count - 1; i >= 0; i--)
        {
            if (!present.Contains(Rows[i].Id))
            {
                if (Selected == Rows[i])
                {
                    Selected = null;
                }

                Rows.RemoveAt(i);
            }
        }

        var known = Rows.ToDictionary(r => r.Id);
        foreach (var vm in vms.OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (known.TryGetValue(vm.Id, out var row))
            {
                row.Update(vm);
            }
            else
            {
                var at = 0;
                while (at < Rows.Count && StringComparer.CurrentCultureIgnoreCase.Compare(Rows[at].RawName, vm.Name) <= 0)
                {
                    at++;
                }

                Rows.Insert(at, new VmRow(vm));
            }
        }
    }

    private void OnSelectedChanged(object? sender, PropertyChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        // Null while the constructor is still building them.
        foreach (var action in (Actions ?? []).Concat(MoreActions ?? []))
        {
            action.Refresh();
        }

        TurnOffFirst?.Refresh();
        Raise(nameof(OfferTurnOffFirst));
    }

    private static Task Run(Action<string> open, string section)
    {
        open(section);
        return Task.CompletedTask;
    }

    private string? WhyNotElsewhere(string op) => _context is null ? "Not connected to the broker." : _context.WhyNot(op);

    private string? WhyNotChange(string op)
    {
        if (_context is null)
        {
            return "Not connected to the broker.";
        }

        if (Selected is not { } row)
        {
            return "Select a virtual machine.";
        }

        return _context.WhyNot(op, row.Id) ?? (row.IsBusy ? "An operation on this VM is still running." : null);
    }

    private UiAction Power(string id, string label, PowerAction action, string needs, params VmState[] from) =>
        new(id, label,
            () => WhyNotChange("vm_power") ?? (from.Contains(Selected!.State) ? null : $"The VM must be {needs}."),
            () => PowerAsync(action));

    private string? WhyNotDelete()
    {
        if (WhyNotChange("delete_vm") is { } why)
        {
            return why;
        }

        if (Selected!.State is not (VmState.Off or VmState.Saved))
        {
            return "The VM must be off or saved. Turn it off first.";
        }

        // Deleting needs the exact name typed, which cannot be done for characters that are not shown.
        return Selected.Name == Selected.RawName ? null : "The name has characters that cannot be shown or typed. Delete it with another tool.";
    }

    // No broker tier or scope is asked: the console does not go through the broker, so disabling it on them would only pretend.
    private string? WhyNotConsole()
    {
        if (_console.Unavailable is { } why)
        {
            return why;
        }

        if (Selected is null)
        {
            return "Select a virtual machine.";
        }

        return Selected.State == VmState.Running ? null : "The VM must be running.";
    }

    private Task ShowConsole()
    {
        if (Selected is { } row)
        {
            var entry = _activity.Add("console", row.RawName);
            _console.Open(row.Id, row.RawName);
            entry.Succeed();
        }

        return Task.CompletedTask;
    }

    private string? WhyNotConnect()
    {
        if (_viewer is null)
        {
            return $"No RDP viewer found. Set --viewer or {RdpViewer.PathVariable} to rdpwin.exe, or put it beside this program.";
        }

        if (Selected is null)
        {
            return "Select a virtual machine.";
        }

        return Selected.State == VmState.Running ? null : "The VM must be running.";
    }

    /// <summary>Level 1 and 2 actions re-read the target first and stop if it is not what the person saw.</summary>
    private async Task<bool> StillAsSeenAsync(BrokerContext context, VmRow row, VmState seen, string seenName, ActivityEntry entry)
    {
        var vms = await context.Client.ListVmsAsync();
        var now = vms.FirstOrDefault(v => v.Id == row.Id);
        Merge(vms);
        if (now is null)
        {
            entry.Stop("The VM no longer exists.");
        }
        else if (now.State != seen)
        {
            entry.Stop($"The VM changed while you were looking: it was {seen} and is now {now.State}.");
        }
        else if (now.Name != seenName)
        {
            entry.Stop($"The VM was renamed to {now.Name} while you were looking.");
        }
        else
        {
            return true;
        }

        await _prompts.NotifyAsync("Nothing was changed", entry.Message);
        return false;
    }

    private async Task PowerAsync(PowerAction action)
    {
        var consequence = action switch
        {
            PowerAction.TurnOff => ("Turn off virtual machine", "Turn off"),
            PowerAction.Reset => ("Reset virtual machine", "Reset"),
            _ => ((string, string)?)null,
        };
        await ChangeAsync(
            "vm_power",
            "vm_power " + PowerActionNames.ToName(action),
            consequence is { } c ? (name, id) => new ConfirmationViewModel(c.Item1, $"{name} ({id}). Running state is lost.", c.Item2) : null,
            (context, row, state, _) => context.Client.VmPowerAsync(row.Id, action, state));
    }

    private Task DeleteAsync() => ChangeAsync(
        "delete_vm",
        "delete_vm",
        (name, id) => new ConfirmationViewModel("Delete virtual machine", $"{name} ({id}). The VM is removed. Disk files stay on the host.", "Delete", name),
        (context, row, state, name) => context.Client.DeleteVmAsync(row.Id, name, state));

    private async Task ChangeAsync(
        string op,
        string title,
        Func<string, string, ConfirmationViewModel>? confirmation,
        Func<BrokerContext, VmRow, VmState, string, Task> send)
    {
        if (_context is not { } context || Selected is not { } row || row.IsBusy)
        {
            return;
        }

        var seen = row.State;
        var seenName = row.RawName;
        ActivityEntry? entry = null;
        var sent = false;
        row.IsBusy = true;
        try
        {
            if (context.IsUnverified(op) && _noticed.Add(op))
            {
                await _prompts.NotifyAsync("Not verified on a real host", "This operation has not been verified on a real Hyper-V host. Use a scratch VM.");
            }

            if (confirmation is not null)
            {
                entry = _activity.Add(title, seenName);
                if (!await StillAsSeenAsync(context, row, seen, seenName, entry))
                {
                    return;
                }

                var ask = confirmation(row.Name, row.ShortId);
                if (!await _prompts.ConfirmAsync(ask) || !ask.CanConfirm)
                {
                    entry.Stop("Cancelled.");
                    return;
                }
            }

            entry ??= _activity.Add(title, seenName);
            sent = true;
            await send(context, row, seen, seenName);
            entry.Succeed();
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            // Never retried: a request that lost its connection may have taken effect, so the list is read again below.
            var error = ex as HyperWardException ?? new HyperWardException(ErrorCode.Disconnected, "The broker connection is closed.");
            (entry ?? _activity.Add(title, seenName)).Fail(error);
        }
        finally
        {
            row.IsBusy = false;
            if (sent)
            {
                await RefreshAsync();
            }
        }
    }

    private async Task ConnectAsync()
    {
        if (_viewer is null || Selected is not { } row)
        {
            return;
        }

        // The addresses are read before the dialog opens, so a second click meanwhile must not open a second one.
        if (_connecting)
        {
            return;
        }

        ConnectViewModel ask;
        _connecting = true;
        try
        {
            ask = new ConnectViewModel(row.RawName, await ReportedAddressesAsync(row));
            if (!await _prompts.AskAddressAsync(ask))
            {
                return;
            }
        }
        finally
        {
            _connecting = false;
        }

        if (!GuestAddress.TryParse(ask.Address, out var address))
        {
            return;
        }

        var entry = _activity.Add("connect (viewer)", row.RawName);
        try
        {
            _starter.Start(RdpViewer.StartInfo(_viewer, address));
            entry.Succeed();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            entry.Stop("The viewer did not start: " + ex.Message);
        }
    }

    /// <summary>
    /// The addresses the guest reports on its adapters. Empty, so that the person types one, when the caller may not use
    /// <c>list_vm_nics</c> (it is then not asked) or the read fails.
    /// </summary>
    private async Task<IEnumerable<string>> ReportedAddressesAsync(VmRow row)
    {
        if (_context is not { } context || context.WhyNot("list_vm_nics", row.Id) is not null)
        {
            return [];
        }

        try
        {
            return (await context.Client.ListVmNicsAsync(row.Id)).SelectMany(n => n.IpAddresses);
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            var error = ex as HyperWardException ?? new HyperWardException(ErrorCode.Disconnected, "The broker connection is closed.");
            _activity.Add("list_vm_nics", row.RawName).Fail(error);
            return [];
        }
    }
}
