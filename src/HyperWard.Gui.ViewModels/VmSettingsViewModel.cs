using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>
/// Screen 3.5: <c>get_vm_settings</c>, then <c>modify_vm</c> with only the changed fields and the state the person saw as
/// <c>expect_state</c>, and the host's enhanced session mode beside it. After a write the form shows what the broker returned.
/// Used from one thread (the UI's).
/// </summary>
public sealed class VmSettingsViewModel : ScreenViewModel
{
    private readonly VmListViewModel _vms;
    private readonly ActivityLog _activity;
    private readonly IUserPrompts _prompts;
    private readonly HashSet<string> _noticed = new(StringComparer.Ordinal);
    private BrokerContext? _context;
    private VmRow? _target;
    private VmRow? _followed;
    private bool _shown;
    private bool _hostBusy;
    private int _load;
    private VmSettings? _settings;
    private HostSettings? _host;
    private string _memoryMb = "";
    private string _processors = "";
    private bool? _secureBoot;
    private string? _transport;
    private string? _networkBootProtocol;
    private string _bootOrder = "";
    private string _message = "";

    public VmSettingsViewModel(VmListViewModel vms, ActivityLog activity, IUserPrompts prompts)
        : base("3.5", "VM settings", "get_vm_settings", "modify_vm", "get_host_settings", "set_host_settings")
    {
        _vms = vms;
        _activity = activity;
        _prompts = prompts;
        Apply = new UiAction("ApplySettings", "Apply", WhyNotApply, ApplyAsync);
        Reload = new UiAction("ReloadSettings", "Reload", () => _context is null ? "Not connected to the broker." : null, ReloadAsync);
        AllowEnhancedSession = new UiAction("AllowEnhancedSession", "Allow on host...", () => WhyNotHost(true), () => SetHostAsync(true));
        ForbidEnhancedSession = new UiAction("ForbidEnhancedSession", "Forbid on host...", () => WhyNotHost(false), () => SetHostAsync(false));
        vms.Rows.CollectionChanged += (_, _) =>
        {
            if (Target is { } row && !vms.Rows.Contains(row))
            {
                Target = null;
            }
        };
    }

    public override bool IsBuilt => true;

    public UiAction Apply { get; }

    public UiAction Reload { get; }

    public UiAction AllowEnhancedSession { get; }

    public UiAction ForbidEnhancedSession { get; }

    /// <summary>The VMs to choose from: the list's own rows.</summary>
    public ObservableCollection<VmRow> Vms => _vms.Rows;

    public IReadOnlyList<string> Transports { get; } = ["vmbus", "hvsocket"];

    public IReadOnlyList<string> NetworkBootProtocols { get; } = ["ipv4", "ipv6"];

    public VmRow? Target
    {
        get => _target;
        set
        {
            if (_target == value)
            {
                return;
            }

            if (_target is not null)
            {
                _target.PropertyChanged -= OnTargetChanged;
            }

            _target = value;
            if (value is not null)
            {
                value.PropertyChanged += OnTargetChanged;
            }

            Raise();
            Message = "";
            Loading = LoadAsync();
        }
    }

    /// <summary>The read of the target's settings now under way, or the last one.</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    public string Heading => _settings is { } s && Target is { } row
        ? $"{row.Name} ({row.ShortId}), {row.State}, generation {s.Generation}"
        : "No settings to show.";

    public string MemoryMb
    {
        get => _memoryMb;
        set => Field(ref _memoryMb, value ?? "");
    }

    public string Processors
    {
        get => _processors;
        set => Field(ref _processors, value ?? "");
    }

    /// <summary>Null when the host reports none.</summary>
    public bool? SecureBoot
    {
        get => _secureBoot;
        set => Field(ref _secureBoot, value);
    }

    public string? Transport
    {
        get => _transport;
        set => Field(ref _transport, value);
    }

    public string? NetworkBootProtocol
    {
        get => _networkBootProtocol;
        set => Field(ref _networkBootProtocol, value);
    }

    /// <summary>Generation 1 boot devices, first first, separated by spaces or commas. The broker checks the words.</summary>
    public string BootOrder
    {
        get => _bootOrder;
        set => Field(ref _bootOrder, value ?? "");
    }

    public FieldGate MemoryGate => FieldGate.From(WhyNotEdit() ?? WhyNotOff());

    public FieldGate ProcessorsGate => MemoryGate;

    public FieldGate SecureBootGate => FieldGate.From(WhyNotEdit() ?? WhyNotGeneration(2, "Secure boot is a generation 2 setting.") ?? WhyNotOff());

    public FieldGate TransportGate => FieldGate.From(WhyNotEdit());

    public FieldGate NetworkBootGate => FieldGate.From(WhyNotEdit() ?? WhyNotGeneration(2, "A network boot protocol is a generation 2 setting.") ?? WhyNotOff());

    public FieldGate BootOrderGate => FieldGate.From(WhyNotEdit() ?? WhyNotGeneration(1, WhyNoGeneration2BootOrder()) ?? WhyNotOff());

    public string Limits => _context is { } c ? $"Your limits: {c.Who.Limits.MemoryMb} MB memory, {c.Who.Limits.Processors} processors." : "";

    public string Error => _settings is null ? "" : Build(out _) ?? "";

    /// <summary>What came of the last request.</summary>
    public string Message
    {
        get => _message;
        private set => Set(ref _message, value);
    }

    public string HostMode => _host is null
        ? "Enhanced session mode on the host: unknown."
        : $"Enhanced session mode on the host: {(_host.EnhancedSessionMode ? "allowed" : "not allowed")}.";

    /// <summary>The host toggle names no VM, so an account with a VM scope is not shown it.</summary>
    public bool IsHostToggleVisible => _context is { Who.Vms: null };

    /// <summary>The view calls this each time the screen is shown. It follows a new selection in the VM list.</summary>
    public void Activate()
    {
        _shown = true;
        if (_vms.Selected is { } selected && selected != _followed)
        {
            _followed = selected;
            if (selected != Target)
            {
                Target = selected;
                Loading = Task.WhenAll(Loading, LoadHostAsync());
                return;
            }
        }

        // Edits not yet applied are kept.
        var dirty = _settings is not null && (Build(out var patch) is not null || patch is not null);
        Loading = Task.WhenAll(dirty ? Task.CompletedTask : LoadAsync(), LoadHostAsync());
    }

    public override void Update(BrokerContext? context)
    {
        base.Update(context);
        _context = context;
        _load++;
        _host = null;
        Show(null);
        if (_shown && context is not null)
        {
            Loading = Task.WhenAll(LoadAsync(), LoadHostAsync());
        }
    }

    private void Field<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Set(ref field, value, name))
        {
            Raise(nameof(Error));
            Apply.Refresh();
        }
    }

    private void OnTargetChanged(object? sender, PropertyChangedEventArgs e) => Changed();

    /// <summary>Everything but the values being edited.</summary>
    private void Changed()
    {
        foreach (var name in (string[])[nameof(Heading), nameof(MemoryGate), nameof(ProcessorsGate), nameof(SecureBootGate), nameof(TransportGate), nameof(NetworkBootGate), nameof(BootOrderGate), nameof(Limits), nameof(Error), nameof(HostMode), nameof(IsHostToggleVisible)])
        {
            Raise(name);
        }

        Apply.Refresh();
        Reload.Refresh();
        AllowEnhancedSession.Refresh();
        ForbidEnhancedSession.Refresh();
    }

    private void Show(VmSettings? settings)
    {
        _settings = settings;
        MemoryMb = settings?.MemoryMb.ToString(CultureInfo.InvariantCulture) ?? "";
        Processors = settings?.ProcessorCount.ToString(CultureInfo.InvariantCulture) ?? "";
        SecureBoot = settings?.SecureBoot;
        Transport = settings?.EnhancedSessionTransport;
        NetworkBootProtocol = settings?.NetworkBootProtocol;
        BootOrder = Words(settings?.BootOrder);
        Changed();
    }

    private static string Words(IReadOnlyList<string>? order) => order is null ? "" : string.Join(", ", order.Select(w => DisplayText.Clean(w, 20)));

    private async Task ReloadAsync()
    {
        Message = "";
        await Task.WhenAll(LoadAsync(), LoadHostAsync());
    }

    private async Task LoadAsync()
    {
        var load = ++_load;
        Show(null);
        if (_context is not { } context || Target is not { } row || context.WhyNot("get_vm_settings", row.Id) is not null)
        {
            return;
        }

        try
        {
            var settings = await context.Client.GetVmSettingsAsync(row.Id);
            if (load == _load)
            {
                Show(settings);
            }
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            if (load == _load)
            {
                Failed(_activity.Add("get_vm_settings", row.RawName), ex);
            }
        }
    }

    private async Task LoadHostAsync()
    {
        if (_context is not { } context || context.WhyNot("get_host_settings") is not null)
        {
            return;
        }

        try
        {
            var host = await context.Client.GetHostSettingsAsync();
            if (_context == context)
            {
                _host = host;
                Changed();
            }
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            Failed(_activity.Add("get_host_settings", ""), ex);
        }
    }

    private HyperWardException Failed(ActivityEntry entry, Exception ex)
    {
        var error = ex as HyperWardException ?? new HyperWardException(ErrorCode.Disconnected, "The broker connection is closed.");
        entry.Fail(error);
        Message = $"{entry.Result}: {entry.Message}";
        return error;
    }

    private string? WhyNotEdit()
    {
        if (_context is null)
        {
            return "Not connected to the broker.";
        }

        if (Target is not { } row)
        {
            return "Select a virtual machine.";
        }

        return _context.WhyNot("modify_vm", row.Id)
            ?? (row.IsBusy ? "An operation on this VM is still running." : null)
            ?? (_settings is null ? "The settings have not been read." : null);
    }

    private string? WhyNotOff() => Target?.State == VmState.Off ? null : "The VM must be off.";

    private string? WhyNotGeneration(int generation, string why) => _settings?.Generation == generation ? null : why;

    private string WhyNoGeneration2BootOrder() =>
        _context?.Capabilities.Find("modify_vm")?.Unimplemented.Contains("boot_order_generation_2") == true
            ? "Not available on this host for a generation 2 VM."
            : "A boot order is a generation 1 setting.";

    /// <summary>The changed fields, or null in <paramref name="patch"/> when none changed. Returns what cannot be sent, or null.</summary>
    private string? Build(out VmPatch? patch)
    {
        patch = null;
        if (_settings is not { } now)
        {
            return null;
        }

        long? memory = null;
        int? processors = null;
        if (MemoryMb.Trim() != now.MemoryMb.ToString(CultureInfo.InvariantCulture))
        {
            if (!long.TryParse(MemoryMb.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return "Memory is a whole number of megabytes.";
            }

            memory = value == now.MemoryMb ? null : value;
        }

        if (Processors.Trim() != now.ProcessorCount.ToString(CultureInfo.InvariantCulture))
        {
            if (!int.TryParse(Processors.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return "Processors is a whole number.";
            }

            processors = value == now.ProcessorCount ? null : value;
        }

        IReadOnlyList<string>? order = null;
        if (BootOrder != Words(now.BootOrder))
        {
            var words = BootOrder.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                return "Name at least one boot device: floppy, cd, ide, pxe or scsi.";
            }

            order = now.BootOrder is { } current && words.SequenceEqual(current) ? null : words;
        }

        var built = new VmPatch(
            MemoryMb: memory,
            Processors: processors,
            SecureBoot: SecureBoot == now.SecureBoot ? null : SecureBoot,
            EnhancedSessionTransport: Transport == now.EnhancedSessionTransport ? null : Transport,
            NetworkBootProtocol: NetworkBootProtocol == now.NetworkBootProtocol ? null : NetworkBootProtocol,
            BootOrder: order);
        patch = built == new VmPatch() ? null : built;
        return null;
    }

    private string? WhyNotApply()
    {
        if (WhyNotEdit() is { } why)
        {
            return why;
        }

        if (Build(out var patch) is { } wrong)
        {
            return wrong;
        }

        if (patch is null)
        {
            return "Nothing has been changed.";
        }

        // Only the transport may be tried on a VM that is not off; the state may have changed since the field was edited.
        return patch with { EnhancedSessionTransport = null } == new VmPatch() ? null : WhyNotOff();
    }

    private async Task NoticeAsync(BrokerContext context, string op)
    {
        if (context.IsUnverified(op) && _noticed.Add(op))
        {
            await _prompts.NotifyAsync("Not verified on a real host", "This operation has not been verified on a real Hyper-V host. Use a scratch VM.");
        }
    }

    private async Task ApplyAsync()
    {
        if (_context is not { } context || Target is not { } row || row.IsBusy || Build(out var patch) is not null || patch is null)
        {
            return;
        }

        var seen = row.State;
        var seenName = row.RawName;
        ActivityEntry? entry = null;
        var sent = false;
        Message = "";
        row.IsBusy = true;
        try
        {
            await NoticeAsync(context, "modify_vm");
            entry = _activity.Add("modify_vm", seenName);

            // Changing the transport is a level 1 action (section 7): re-read the VM, then ask.
            if (patch.EnhancedSessionTransport is { } transport)
            {
                var vm = (await context.Client.ListVmsAsync()).FirstOrDefault(v => v.Id == row.Id);
                if (vm is null || vm.State != seen || vm.Name != seenName)
                {
                    entry.Stop("The VM changed while you were looking.");
                    Message = entry.Message;
                    await _vms.RefreshAsync();
                    await _prompts.NotifyAsync("Nothing was changed", entry.Message);
                    return;
                }

                var ask = new ConfirmationViewModel(
                    "Change enhanced session transport",
                    $"{row.Name} ({row.ShortId}). The transport becomes {transport}. A client connected over the current one may lose its connection.",
                    "Change transport");
                if (!await _prompts.ConfirmAsync(ask))
                {
                    entry.Stop("Cancelled.");
                    return;
                }
            }

            sent = true;
            var after = seen == VmState.Unknown
                ? await context.Client.ModifyVmAsync(row.Id, patch)
                : await context.Client.ModifyVmAsync(row.Id, patch, seen);
            entry.Succeed();
            if (Target == row)
            {
                _load++;
                Show(after);
                Message = "Applied. These are the settings the host reports.";
            }
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            // Never retried. A refused request keeps the form, so it can be corrected, or sent again once an operator approves it;
            // anything else may have changed the VM, so its settings are read again.
            var error = Failed(entry ??= _activity.Add("modify_vm", seenName), ex);
            if (sent && Target == row && error.Code is not (ErrorCode.InvalidArgument or ErrorCode.PolicyDenied or ErrorCode.ApprovalRequired or ErrorCode.NotImplemented))
            {
                await LoadAsync();
            }
        }
        finally
        {
            row.IsBusy = false;
            if (sent)
            {
                await _vms.RefreshAsync();
            }
        }
    }

    private string? WhyNotHost(bool allow)
    {
        if (_context is null)
        {
            return "Not connected to the broker.";
        }

        return _context.WhyNot("set_host_settings")
            ?? (_hostBusy ? "The host setting is being changed." : null)
            ?? (_host is null ? "The host's setting has not been read." : null)
            ?? (_host!.EnhancedSessionMode == allow ? $"Enhanced sessions are already {(allow ? "allowed" : "not allowed")}." : null);
    }

    private async Task SetHostAsync(bool allow)
    {
        if (_context is not { } context || _host is not { } seen || _hostBusy)
        {
            return;
        }

        ActivityEntry? entry = null;
        Message = "";
        _hostBusy = true;
        Changed();
        try
        {
            await NoticeAsync(context, "set_host_settings");
            entry = _activity.Add("set_host_settings", "host");
            var now = await context.Client.GetHostSettingsAsync();
            if (now.EnhancedSessionMode != seen.EnhancedSessionMode)
            {
                _host = now;
                entry.Stop("The host's setting changed while you were looking.");
                Message = entry.Message;
                await _prompts.NotifyAsync("Nothing was changed", entry.Message);
                return;
            }

            var ask = new ConfirmationViewModel(
                "Change host enhanced session mode",
                $"Enhanced sessions will be {(allow ? "allowed" : "forbidden")} on this host. This affects every VM on the host.",
                allow ? "Allow" : "Forbid");
            if (!await _prompts.ConfirmAsync(ask))
            {
                entry.Stop("Cancelled.");
                return;
            }

            _host = await context.Client.SetHostSettingsAsync(new HostPatch(allow));
            entry.Succeed();
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            Failed(entry ??= _activity.Add("set_host_settings", "host"), ex);
            await LoadHostAsync();
        }
        finally
        {
            _hostBusy = false;
            Changed();
        }
    }
}
