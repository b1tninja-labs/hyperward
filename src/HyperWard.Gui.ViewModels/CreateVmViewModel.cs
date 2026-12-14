using System.Globalization;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>
/// Screen 3.4: the form for <c>create_vm</c>. The checks before sending are <see cref="ProvisionRules"/> from the core, the ones the
/// broker runs, with the caps <c>whoami</c> reported; the broker still decides. No TPM or secure boot template field: both are
/// refused by the real backend.
/// </summary>
public sealed class CreateVmViewModel : ScreenViewModel
{
    public const string HostDefault = "Host default";

    private readonly VmListViewModel _vms;
    private readonly ActivityLog _activity;
    private readonly IUserPrompts _prompts;
    private BrokerContext? _context;
    private bool _busy;
    private bool _noticed;
    private string _name = "";
    private int _generation = 2;
    private string _memoryMb = "2048";
    private string _processors = "2";
    private string _secureBoot = HostDefault;
    private string _message = "";

    public CreateVmViewModel(VmListViewModel vms, ActivityLog activity, IUserPrompts prompts)
        : base("3.4", "Create VM", "create_vm")
    {
        _vms = vms;
        _activity = activity;
        _prompts = prompts;
        Create = new UiAction("CreateVm", "Create", WhyNotCreate, CreateAsync);
        vms.Rows.CollectionChanged += (_, _) => Changed();
    }

    public override bool IsBuilt => true;

    public UiAction Create { get; }

    public IReadOnlyList<int> Generations { get; } = [1, 2];

    public IReadOnlyList<string> SecureBootChoices { get; } = [HostDefault, "On", "Off"];

    public string Name
    {
        get => _name;
        set => Field(ref _name, value ?? "");
    }

    public int Generation
    {
        get => _generation;
        set => Field(ref _generation, value);
    }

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

    public string SecureBoot
    {
        get => _secureBoot;
        set => Field(ref _secureBoot, value ?? HostDefault);
    }

    /// <summary>Name, generation, memory and processors share one reason: whether this account can create at all.</summary>
    public FieldGate FormGate => FieldGate.From(WhyNotAtAll());

    public FieldGate SecureBootGate => FieldGate.From(WhyNotAtAll() ?? (Generation == 2 ? null : "Secure boot is a generation 2 setting."));

    public string Limits => _context is { } c
        ? $"Your limits: {c.Who.Limits.MemoryMb} MB memory, {c.Who.Limits.Processors} processors, {c.Who.Limits.Vms} VMs on the host."
        : "";

    /// <summary>What is wrong with the form, or empty. Nothing is said about a name not yet typed.</summary>
    public string Error => _context is null || Name.Length == 0 ? "" : Check(out _) ?? "";

    /// <summary>What came of the last request.</summary>
    public string Message
    {
        get => _message;
        private set => Set(ref _message, value);
    }

    public override void Update(BrokerContext? context)
    {
        base.Update(context);
        _context = context;
        Changed();
    }

    private void Field<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (Set(ref field, value, name))
        {
            Changed();
        }
    }

    private void Changed()
    {
        Raise(nameof(FormGate));
        Raise(nameof(SecureBootGate));
        Raise(nameof(Limits));
        Raise(nameof(Error));
        Create?.Refresh();
    }

    private string? WhyNotAtAll() => _context is null ? "Not connected to the broker." : _context.WhyNot("create_vm");

    private string? WhyNotCreate()
    {
        if (WhyNotAtAll() is { } why)
        {
            return why;
        }

        if (_busy)
        {
            return "A VM is being created.";
        }

        return Name.Length == 0 ? "Enter a name." : Check(out _);
    }

    private string? Check(out CreateVmRequest? request)
    {
        request = null;
        if (!long.TryParse(MemoryMb.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var memory))
        {
            return "Memory is a whole number of megabytes.";
        }

        if (!int.TryParse(Processors.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var processors))
        {
            return "Processors is a whole number.";
        }

        bool? secureBoot = Generation != 2 || SecureBoot == HostDefault ? null : SecureBoot == "On";
        var wanted = new CreateVmRequest(Name, Generation, memory, processors, secureBoot);
        var caps = _context!.Who.Limits;
        var limits = new PolicyLimits(caps.MemoryMb, caps.Processors, caps.Vms, caps.DiskGb, caps.FixedDisks);
        try
        {
            ProvisionRules.ValidateCreate(wanted, limits);
            ProvisionRules.RequireRoomForAnotherVm(_vms.Rows.Count, limits);
        }
        catch (HyperWardException ex)
        {
            return ex.Message;
        }

        request = wanted;
        return null;
    }

    private async Task CreateAsync()
    {
        if (_context is not { } context || _busy || Check(out var request) is not null || request is null)
        {
            return;
        }

        ActivityEntry? entry = null;
        _busy = true;
        Message = "";
        Changed();
        try
        {
            if (context.IsUnverified("create_vm") && !_noticed)
            {
                _noticed = true;
                await _prompts.NotifyAsync("Not verified on a real host", "This operation has not been verified on a real Hyper-V host. Use a scratch VM.");
            }

            entry = _activity.Add("create_vm", request.Name);
            var created = await context.Client.CreateVmAsync(request);
            entry.Succeed();
            Message = $"Created {DisplayText.Clean(created.Name)} ({created.Id.ToString("N")[..8]}).";
            Name = "";
            await _vms.RefreshAsync();
            _vms.Selected = _vms.Rows.FirstOrDefault(r => r.Id == created.Id) ?? _vms.Selected;
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            // Never retried: a request that lost its connection may have taken effect, so the list is read again.
            var error = ex as HyperWardException ?? new HyperWardException(ErrorCode.Disconnected, "The broker connection is closed.");
            entry ??= _activity.Add("create_vm", request.Name);
            entry.Fail(error);
            Message = $"{entry.Result}: {entry.Message}";
            await _vms.RefreshAsync();
        }
        finally
        {
            _busy = false;
            Changed();
        }
    }
}
