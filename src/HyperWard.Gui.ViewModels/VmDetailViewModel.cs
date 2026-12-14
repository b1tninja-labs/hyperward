using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json.Nodes;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>
/// Screen 3.3: the VM selected in the list (<see cref="Machines"/>), with the list's own power actions, its settings and its checkpoint
/// tree. Reads happen only while the screen is shown. Each write is one broker request with the state the person saw as
/// <c>expect_state</c>, and ends in one activity row. Used from one thread (the UI's).
/// </summary>
public sealed class VmDetailViewModel : ScreenViewModel
{
    private readonly ActivityLog _activity;
    private readonly IUserPrompts _prompts;
    private readonly HashSet<string> _noticed = new(StringComparer.Ordinal);
    private BrokerContext? _context;
    private VmRow? _row;
    private (VmState, string) _seen;
    private IReadOnlyList<CheckpointInfo> _checkpoints = [];
    private CheckpointNode? _selected;
    private Task? _refreshing;
    private bool _again;
    private ErrorCode? _lastError;
    private bool _isShown;
    private string _newName = "";
    private string _status = "";

    public VmDetailViewModel(ActivityLog activity, IUserPrompts prompts, VmListViewModel machines)
        : base("3.3", "VM detail and checkpoints", "get_vm_settings", "list_checkpoints", "create_checkpoint", "apply_checkpoint", "delete_checkpoint")
    {
        _activity = activity;
        _prompts = prompts;
        Machines = machines;
        Create = new UiAction("CreateCheckpoint", "Create checkpoint", WhyNotCreate, CreateAsync);
        Apply = new UiAction("ApplyCheckpoint", "Apply...", () => WhyNotOnCheckpoint("apply_checkpoint"), ApplyAsync);
        Delete = new UiAction("DeleteCheckpoint", "Delete...", WhyNotDelete, DeleteAsync);
        Refresh = new UiAction("RefreshDetail", "Refresh", () => _context is null ? "Not connected to the broker." : _row is null ? "Select a virtual machine." : null, RefreshAsync);
        Actions = [Create, Apply, Delete, Refresh];
        PowerActions = [machines.Start, machines.Shutdown, machines.Save, machines.Pause, machines.Resume, machines.TurnOff, machines.Reset, machines.OpenConsole];
        machines.PropertyChanged += OnMachinesChanged;
        Follow(machines.Selected);
    }

    public override bool IsBuilt => true;

    /// <summary>The VM list, whose selection this screen shows.</summary>
    public VmListViewModel Machines { get; }

    /// <summary>The list's power actions, which act on the same selection with the same confirmations.</summary>
    public IReadOnlyList<UiAction> PowerActions { get; }

    public UiAction Create { get; }

    public UiAction Apply { get; }

    public UiAction Delete { get; }

    public UiAction Refresh { get; }

    public IReadOnlyList<UiAction> Actions { get; }

    /// <summary>One line per setting, already cleaned.</summary>
    public ObservableCollection<string> Settings { get; } = [];

    public ObservableCollection<CheckpointNode> Checkpoints { get; } = [];

    /// <summary>Set by the view while the screen is on screen.</summary>
    public bool IsShown
    {
        get => _isShown;
        set
        {
            if (Set(ref _isShown, value) && value)
            {
                _ = RefreshAsync();
            }
        }
    }

    public CheckpointNode? SelectedCheckpoint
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
                _selected.IsSelected = false;
            }

            _selected = value;
            if (value is not null)
            {
                value.IsSelected = true;
            }

            Raise();
            UpdateActions();
        }
    }

    /// <summary>The name for the next checkpoint; empty lets the host choose.</summary>
    public string NewName
    {
        get => _newName;
        set
        {
            if (Set(ref _newName, value))
            {
                Raise(nameof(NameError));
                UpdateActions();
            }
        }
    }

    /// <summary>Why <see cref="NewName"/> would be refused (the broker's own rule), or empty.</summary>
    public string NameError
    {
        get
        {
            if (NewName.Length == 0)
            {
                return "";
            }

            try
            {
                ProvisionRules.ValidateName(NewName, "checkpoint");
                return "";
            }
            catch (HyperWardException ex)
            {
                return ex.Message;
            }
        }
    }

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public override void Update(BrokerContext? context)
    {
        base.Update(context);
        _context = context;
        _lastError = null;

        UpdateActions();
        if (context is null)
        {
            Status = _row is null ? "" : "Not connected: this may be out of date.";
        }
        else if (IsShown)
        {
            _ = RefreshAsync();
        }
    }

    /// <summary>Reads the settings and checkpoints again. Calls made while one is running are folded into one more pass.</summary>
    public Task RefreshAsync()
    {
        if (_refreshing is { IsCompleted: false })
        {
            _again = true;
            return _refreshing;
        }

        return _refreshing = RefreshCoreAsync();
    }

    private async Task RefreshCoreAsync()
    {
        do
        {
            _again = false;
            if (_context is not { } context || _row is not { } row)
            {
                return;
            }

            var op = "get_vm_settings";
            try
            {
                var why = context.WhyNot(op, row.Id);
                var settings = why is null ? await context.Client.GetVmSettingsAsync(row.Id) : null;
                op = "list_checkpoints";
                var whyList = context.WhyNot(op, row.Id);
                var checkpoints = whyList is null ? await context.Client.ListCheckpointsAsync(row.Id) : null;

                // The selection may have moved on while the broker was answering.
                if (_row != row)
                {
                    continue;
                }

                Show(settings, why);
                Show(checkpoints ?? []);
                _lastError = null;
                Status = whyList ?? (_checkpoints.Count == 0 ? "No checkpoints." : "");
            }
            catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
            {
                if (_row != row)
                {
                    continue;
                }

                var error = ex as HyperWardException ?? new HyperWardException(ErrorCode.Disconnected, "The broker connection is closed.");

                // One row per run of the same failure.
                if (_lastError != error.Code)
                {
                    _activity.Add(op, row.RawName).Fail(error);
                }

                _lastError = error.Code;
                Status = "This may be out of date.";
            }
        }
        while (_again);
    }

    private void Show(VmSettings? settings, string? why)
    {
        Settings.Clear();
        if (settings is null)
        {
            Settings.Add(why ?? "");
            return;
        }

        Add($"Generation: {settings.Generation}");
        Add($"Memory: {settings.MemoryMb} MB");
        Add($"Processors: {settings.ProcessorCount}");
        if (settings.SecureBoot is { } secure)
        {
            Add($"Secure boot: {(secure ? "on" : "off")}{(settings.SecureBootTemplate is { } t ? $" ({t})" : "")}");
        }

        if (settings.Tpm is { } tpm)
        {
            Add($"Virtual TPM: {(tpm ? "on" : "off")}");
        }

        if (settings.EnhancedSessionTransport is { } transport)
        {
            Add($"Enhanced session transport: {transport}");
        }

        if (settings.NetworkBootProtocol is { } protocol)
        {
            Add($"Network boot protocol: {protocol}");
        }

        if (settings.BootOrder is { } order)
        {
            Add($"Boot order: {string.Join(", ", order)}");
        }

        void Add(string line) => Settings.Add(DisplayText.Clean(line));
    }

    private void Show(IReadOnlyList<CheckpointInfo> checkpoints)
    {
        // An unchanged list keeps the tree, and with it the selection and the keyboard focus.
        if (_checkpoints.SequenceEqual(checkpoints))
        {
            return;
        }

        var selected = SelectedCheckpoint?.Id;
        _checkpoints = checkpoints;
        SelectedCheckpoint = null;
        Checkpoints.Clear();
        var roots = CheckpointNode.Tree(checkpoints);
        var again = selected is { } id ? Find(roots, id) : null;
        SelectedCheckpoint = again;
        foreach (var root in roots)
        {
            Checkpoints.Add(root);
        }
    }

    private static CheckpointNode? Find(IEnumerable<CheckpointNode> roots, Guid id)
    {
        var left = new Stack<CheckpointNode>(roots);
        while (left.TryPop(out var node))
        {
            if (node.Id == id)
            {
                return node;
            }

            foreach (var child in node.Children)
            {
                left.Push(child);
            }
        }

        return null;
    }

    private void OnMachinesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VmListViewModel.Selected))
        {
            Follow(Machines.Selected);
        }
    }

    private void Follow(VmRow? row)
    {
        if (_row is not null)
        {
            _row.PropertyChanged -= OnRowChanged;
        }

        _row = row;
        _lastError = null;
        _seen = row is null ? default : (row.State, row.RawName);
        Settings.Clear();
        Show([]);
        NewName = "";
        Status = "";
        UpdateActions();
        if (row is not null)
        {
            row.PropertyChanged += OnRowChanged;
            if (IsShown)
            {
                _ = RefreshAsync();
            }
        }
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        UpdateActions();

        // Uptime and memory change on every list; only a new state or name is worth reading again.
        if (_row is { } row && _seen != (row.State, row.RawName))
        {
            _seen = (row.State, row.RawName);
            if (IsShown)
            {
                _ = RefreshAsync();
            }
        }
    }

    private void UpdateActions()
    {
        foreach (var action in Actions)
        {
            action.Refresh();
        }
    }

    private string? WhyNotChange(string op)
    {
        if (_context is null)
        {
            return "Not connected to the broker.";
        }

        if (_row is not { } row)
        {
            return "Select a virtual machine.";
        }

        return _context.WhyNot(op, row.Id)
            ?? (row.IsBusy ? "An operation on this VM is still running." : null)
            ?? (row.State == VmState.Unknown ? "The VM's state is unknown." : null);
    }

    private string? WhyNotCreate() => WhyNotChange("create_checkpoint") ?? (NameError.Length == 0 ? null : NameError);

    private string? WhyNotOnCheckpoint(string op) => WhyNotChange(op) ?? (SelectedCheckpoint is null ? "Select a checkpoint." : null);

    private string? WhyNotDelete()
    {
        if (WhyNotOnCheckpoint("delete_checkpoint") is { } why)
        {
            return why;
        }

        // Deleting needs the exact name typed, which cannot be done for characters that are not shown.
        var node = SelectedCheckpoint!;
        return node.Name == node.RawName && node.RawName.Length > 0 ? null : "The name cannot be shown or typed. Delete it with another tool.";
    }

    private Task CreateAsync()
    {
        var name = NewName.Length == 0 ? null : NewName;
        return ChangeAsync("create_checkpoint", null, name, null);
    }

    private Task ApplyAsync()
    {
        var node = SelectedCheckpoint!;
        return ChangeAsync("apply_checkpoint", node, null, vm => new ConfirmationViewModel(
            "Apply checkpoint", $"{vm}, checkpoint {node.Name} ({node.ShortId}). The VM is turned off first and the running state is lost.", "Apply"));
    }

    private Task DeleteAsync()
    {
        var node = SelectedCheckpoint!;
        return ChangeAsync("delete_checkpoint", node, null, vm => new ConfirmationViewModel(
            "Delete checkpoint", $"{vm}, checkpoint {node.Name} ({node.ShortId}). Changes merge into the next checkpoint.", "Delete", node.Name));
    }

    private async Task ChangeAsync(
        string op,
        CheckpointNode? checkpoint,
        string? name,
        Func<string, ConfirmationViewModel>? confirmation)
    {
        if (_context is not { } context || _row is not { } row || row.IsBusy)
        {
            return;
        }

        var seen = row.State;
        var vmName = row.RawName;
        var target = checkpoint is null ? vmName : $"{vmName} / {checkpoint.RawName}";
        ActivityEntry? entry = null;
        var reread = false;
        row.IsBusy = true;
        try
        {
            if (context.IsUnverified(op) && _noticed.Add(op))
            {
                await _prompts.NotifyAsync("Not verified on a real host", "This operation has not been verified on a real Hyper-V host. Use a scratch VM.");
            }

            if (confirmation is not null && checkpoint is not null)
            {
                entry = _activity.Add(op, target);
                if (await ChangedAsync(context, row.Id, seen, vmName, checkpoint) is { } changed)
                {
                    entry.Stop(changed);
                    await _prompts.NotifyAsync("Nothing was changed", entry.Message);
                    reread = true; // Nothing is sent, but what is shown is stale.
                    return;
                }

                var ask = confirmation($"{DisplayText.Clean(vmName)} ({row.ShortId})");
                if (!await _prompts.ConfirmAsync(ask) || !ask.CanConfirm)
                {
                    entry.Stop("Cancelled.");
                    return;
                }
            }

            entry ??= _activity.Add(op, target);
            reread = true;

            // The typed client methods for checkpoints take no expect_state, so the request is built here.
            var request = new JsonObject { ["op"] = op, ["vm"] = row.Id.ToString(), ["expect_state"] = seen.ToString() };
            if (checkpoint is not null)
            {
                request["checkpoint"] = checkpoint.Id.ToString();
            }

            if (name is not null)
            {
                request["name"] = name;
            }

            await context.Client.SendAsync(request);
            entry.Succeed();
            if (op == "create_checkpoint" && _row == row)
            {
                NewName = "";
            }
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            // Never retried: a request that lost its connection may have taken effect, so everything is read again below.
            var error = ex as HyperWardException ?? new HyperWardException(ErrorCode.Disconnected, "The broker connection is closed.");
            (entry ?? _activity.Add(op, target)).Fail(error);
        }
        finally
        {
            row.IsBusy = false;
            if (reread)
            {
                await Machines.RefreshAsync();
                await RefreshAsync();
            }
        }
    }

    /// <summary>Re-reads the VM and the checkpoint before a confirmation: what differs from what the person saw, or null.</summary>
    private static async Task<string?> ChangedAsync(BrokerContext context, Guid vm, VmState seen, string seenName, CheckpointNode checkpoint)
    {
        var now = (await context.Client.ListVmsAsync()).FirstOrDefault(v => v.Id == vm);
        if (now is null)
        {
            return "The VM no longer exists.";
        }

        if (now.State != seen)
        {
            return $"The VM changed while you were looking: it was {seen} and is now {now.State}.";
        }

        if (now.Name != seenName)
        {
            return $"The VM was renamed to {now.Name} while you were looking.";
        }

        var there = (await context.Client.ListCheckpointsAsync(vm)).FirstOrDefault(c => c.Id == checkpoint.Id);
        if (there is null)
        {
            return "The checkpoint no longer exists.";
        }

        return there.Name == checkpoint.RawName ? null : $"The checkpoint was renamed to {there.Name} while you were looking.";
    }
}
