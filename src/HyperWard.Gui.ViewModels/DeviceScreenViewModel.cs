using System.Collections.ObjectModel;
using System.ComponentModel;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>
/// What screens 3.6 and 3.7 share: a chosen VM from the VM list, re-reading after every change, and the change flow of
/// docs/gui-design.md section 7 (one request, no retry, one activity row). Used from one thread (the UI's).
/// </summary>
public abstract class DeviceScreenViewModel : ScreenViewModel
{
    private readonly ActivityLog _activity;
    private readonly IUserPrompts _prompts;
    private readonly VmListViewModel _vms;
    private readonly HashSet<string> _noticed = new(StringComparer.Ordinal);
    private VmRow? _machine;
    private Task? _refreshing;
    private bool _again;
    private bool _hostBusy;
    private ErrorCode? _lastError;
    private string _status = "Not connected to the broker.";

    protected DeviceScreenViewModel(string section, string title, ActivityLog activity, IUserPrompts prompts, VmListViewModel vms, params string[] operations)
        : base(section, title, operations)
    {
        _activity = activity;
        _prompts = prompts;
        _vms = vms;
        vms.Rows.CollectionChanged += (_, _) =>
        {
            if (_machine is not null && !_vms.Rows.Contains(_machine))
            {
                Machine = null;
            }
        };
    }

    public override bool IsBuilt => true;

    /// <summary>The VM list's own rows, so states stay live.</summary>
    public ObservableCollection<VmRow> Machines => _vms.Rows;

    public VmRow? Machine
    {
        get => _machine;
        set
        {
            if (_machine == value)
            {
                return;
            }

            if (_machine is not null)
            {
                _machine.PropertyChanged -= OnMachineChanged;
            }

            _machine = value;
            if (value is not null)
            {
                value.PropertyChanged += OnMachineChanged;
            }

            // Never another VM's items under this one's name.
            ClearMachine();
            Raise();
            UpdateActions();
            _ = RefreshAsync();
        }
    }

    /// <summary>What could not be read, in words, or empty.</summary>
    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    protected BrokerContext? Context { get; private set; }

    protected abstract IEnumerable<UiAction> AllActions { get; }

    public override void Update(BrokerContext? context)
    {
        base.Update(context);
        Context = context;
        if (context is null)
        {
            ClearMachine();
            ClearHost();
            Status = "Not connected to the broker.";
        }
        else
        {
            OnConnected(context);
        }

        UpdateActions();
        _ = RefreshAsync();
    }

    /// <summary>The screen was shown: start from the list's selection and read again.</summary>
    public Task ActivateAsync()
    {
        Machine ??= _vms.Selected;
        return RefreshAsync();
    }

    /// <summary>Re-reads. Calls made while one is running are folded into one more pass.</summary>
    public Task RefreshAsync()
    {
        if (_refreshing is { IsCompleted: false })
        {
            _again = true;
            return _refreshing;
        }

        return _refreshing = RefreshCoreAsync();
    }

    protected virtual void OnConnected(BrokerContext context)
    {
    }

    /// <summary>Reads the lists and returns what to say about them, or an empty string.</summary>
    protected abstract Task<string> LoadAsync(BrokerContext context);

    protected abstract void ClearMachine();

    protected virtual void ClearHost()
    {
    }

    protected void UpdateActions()
    {
        // Null while a constructor is still building them.
        foreach (var action in AllActions)
        {
            action?.Refresh();
        }
    }

    protected static void Replace<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        if (target.SequenceEqual(items))
        {
            return;
        }

        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    /// <summary>Why an operation that names no VM cannot be used now, or null.</summary>
    protected string? WhyNotHost(string op) =>
        Context is null ? "Not connected to the broker." : Context.WhyNot(op) ?? (_hostBusy ? "An operation is still running." : null);

    /// <summary>Why a change to the chosen VM cannot be made now, or null. Every change here needs the VM off.</summary>
    protected string? WhyNotOnMachine(string op)
    {
        if (Context is null)
        {
            return "Not connected to the broker.";
        }

        if (Context.WhyNot(op, Machine?.Id) is { } why)
        {
            return why;
        }

        if (Machine is not { } row)
        {
            return "Select a virtual machine.";
        }

        if (row.IsBusy)
        {
            return "An operation on this VM is still running.";
        }

        return row.State == VmState.Off ? null : "The VM must be off.";
    }

    /// <summary>
    /// One change. With a <paramref name="confirmation"/> the VM and the target are re-read first and nothing is sent if they are not
    /// what the person saw. <paramref name="send"/> gets the VM state the person saw, to pass as <c>expect_state</c>.
    /// </summary>
    /// <param name="op">The broker operation.</param>
    /// <param name="target">What the activity row names.</param>
    /// <param name="machine">The VM changed, or null for a change to the host.</param>
    /// <param name="send">The one request.</param>
    /// <param name="confirmation">The dialog, for a level 1 or 2 action.</param>
    /// <param name="stale">Re-reads the target and says how it differs, or null.</param>
    protected async Task ChangeAsync(
        string op,
        string target,
        VmRow? machine,
        Func<BrokerContext, VmState, Task> send,
        ConfirmationViewModel? confirmation = null,
        Func<BrokerContext, Task<string?>>? stale = null)
    {
        if (Context is not { } context || (machine?.IsBusy ?? _hostBusy))
        {
            return;
        }

        var seen = machine?.State ?? VmState.Unknown;
        var seenName = machine?.RawName;
        ActivityEntry? entry = null;
        var sent = false;
        SetBusy(machine, true);
        try
        {
            if (context.IsUnverified(op) && _noticed.Add(op))
            {
                await _prompts.NotifyAsync("Not verified on a real host", "This operation has not been verified on a real Hyper-V host. Use a scratch VM.");
            }

            if (confirmation is not null)
            {
                entry = _activity.Add(op, target);
                var changed = machine is null ? null : await MachineChangedAsync(context, machine.Id, seen, seenName!);
                changed ??= stale is null ? null : await stale(context);
                if (changed is not null)
                {
                    entry.Stop(changed);
                    await _prompts.NotifyAsync("Nothing was changed", entry.Message);
                    await RefreshAsync();
                    return;
                }

                if (!await _prompts.ConfirmAsync(confirmation) || !confirmation.CanConfirm)
                {
                    entry.Stop("Cancelled.");
                    return;
                }
            }

            entry ??= _activity.Add(op, target);
            sent = true;
            await send(context, seen);
            entry.Succeed();
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            // Never retried: a request that lost its connection may have taken effect, so the lists are read again below.
            (entry ?? _activity.Add(op, target)).Fail(AsError(ex));
        }
        finally
        {
            SetBusy(machine, false);
            if (sent)
            {
                await _vms.RefreshAsync();
                await RefreshAsync();
            }
        }
    }

    private async Task<string?> MachineChangedAsync(BrokerContext context, Guid id, VmState seen, string seenName)
    {
        var now = (await context.Client.ListVmsAsync()).FirstOrDefault(v => v.Id == id);
        await _vms.RefreshAsync();
        if (now is null)
        {
            return "The VM no longer exists.";
        }

        if (now.State != seen)
        {
            return $"The VM changed while you were looking: it was {seen} and is now {now.State}.";
        }

        return now.Name == seenName ? null : $"The VM was renamed to {now.Name} while you were looking.";
    }

    private static HyperWardException AsError(Exception ex) =>
        ex as HyperWardException ?? new HyperWardException(ErrorCode.Disconnected, "The broker connection is closed.");

    private void SetBusy(VmRow? machine, bool busy)
    {
        if (machine is null)
        {
            _hostBusy = busy;
        }
        else
        {
            machine.IsBusy = busy;
        }

        UpdateActions();
    }

    private void OnMachineChanged(object? sender, PropertyChangedEventArgs e) => UpdateActions();

    private async Task RefreshCoreAsync()
    {
        do
        {
            _again = false;
            if (Context is not { } context)
            {
                return;
            }

            try
            {
                Status = await LoadAsync(context);
                _lastError = null;
            }
            catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
            {
                var error = AsError(ex);

                // One row per run of the same failure.
                if (_lastError != error.Code)
                {
                    _activity.Add(Operations[0], "").Fail(error);
                }

                _lastError = error.Code;
                Status = "The lists may be out of date.";
            }

            UpdateActions();
        }
        while (_again);
    }
}
