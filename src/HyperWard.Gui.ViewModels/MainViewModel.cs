using HyperWard.Broker.Client;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

public enum ConnectionState
{
    Connecting,
    Connected,

    /// <summary>Nothing serves the pipe, or the connection was lost. Retried.</summary>
    BrokerNotRunning,

    /// <summary>The pipe refuses this account. Not retried until the person asks.</summary>
    NotAuthorized,

    /// <summary>The broker answered with an error. Not retried until the person asks.</summary>
    Failed,
}

/// <summary>
/// The shell: the connection and policy banner (screen 3.1), navigation, the activity pane, and the loop that keeps the VM list
/// current. Used from one thread with a synchronization context (the UI's), which is where every continuation runs.
/// </summary>
public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly GuiOptions _options;
    private CancellationTokenSource? _stop;
    private Task _loop = Task.CompletedTask;
    private ConnectionState _state = ConnectionState.Connecting;
    private string _banner = "Connecting to the broker...";
    private string _policySummary = "";
    private ScreenViewModel _current;

    public MainViewModel(GuiOptions options, IUserPrompts prompts, IProcessStarter starter, string? viewer, ConsoleFeature? console = null)
    {
        _options = options;
        VirtualMachines = new VmListViewModel(Activity, prompts, starter, viewer, Open, console ?? new ConsoleFeature("The console is not set up.", (_, _) => { }));
        PolicyAndAudit = new PolicyViewModel(VirtualMachines, Activity);

        // Screen 3.1 is the banner. Screen 3.10, the console slot, stays hidden until the broker has a console tier.
        Screens =
        [
            VirtualMachines,
            new VmDetailViewModel(Activity, prompts, VirtualMachines),
            new CreateVmViewModel(VirtualMachines, Activity, prompts),
            new VmSettingsViewModel(VirtualMachines, Activity, prompts),
            new DisksViewModel(Activity, prompts, VirtualMachines),
            new NetworkViewModel(Activity, prompts, VirtualMachines),
            new ExportImportViewModel(Activity, prompts, VirtualMachines),
            PolicyAndAudit,
        ];
        _current = VirtualMachines;
        Reconnect = new UiAction("Reconnect", "Reconnect", () => null, RestartAsync);
        Publish(null);
    }

    public ActivityLog Activity { get; } = new();

    public VmListViewModel VirtualMachines { get; }

    public PolicyViewModel PolicyAndAudit { get; }

    public IReadOnlyList<ScreenViewModel> Screens { get; }

    public UiAction Reconnect { get; }

    public ScreenViewModel Current
    {
        get => _current;
        set => Set(ref _current, value);
    }

    public ConnectionState State
    {
        get => _state;
        private set => Set(ref _state, value);
    }

    public string Banner
    {
        get => _banner;
        private set => Set(ref _banner, value);
    }

    public string PolicySummary
    {
        get => _policySummary;
        private set => Set(ref _policySummary, value);
    }

    /// <summary>Starts connecting; returns at once.</summary>
    public void Start()
    {
        if (_stop is null)
        {
            _stop = new CancellationTokenSource();
            _loop = RunAsync(_stop.Token);
        }
    }

    public async Task StopAsync()
    {
        if (_stop is { } stop)
        {
            await stop.CancelAsync();
            await _loop;
            stop.Dispose();

            // A second Reconnect may have stopped the same loop and already started the next one.
            if (_stop == stop)
            {
                _stop = null;
            }
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task RestartAsync()
    {
        await StopAsync();
        Start();
    }

    private void Open(string section) => Current = Screens.First(s => s.Section == section);

    private void Publish(BrokerContext? context)
    {
        foreach (var screen in Screens)
        {
            screen.Update(context);
        }

        PolicySummary = context is null ? "" : PolicyViewModel.Summary(context.Who);
    }

    private void Show(ConnectionState state, string banner)
    {
        State = state;
        Banner = banner;
    }

    private async Task RunAsync(CancellationToken cancel)
    {
        Show(ConnectionState.Connecting, "Connecting to the broker...");
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                try
                {
                    using var client = await BrokerClient.ConnectAsync(new BrokerClientOptions(_options.PipeName), cancel);
                    var context = new BrokerContext(client, await client.WhoAmIAsync(cancel), await client.CapabilitiesAsync(cancel));
                    try
                    {
                        Publish(context);
                        Show(ConnectionState.Connected, "Connected to the broker.");
                        await LiveAsync(context, cancel);
                    }
                    finally
                    {
                        Publish(null);
                    }
                }
                catch (BrokerException ex) when (ex.Code == ErrorCode.AccessDenied)
                {
                    Show(ConnectionState.NotAuthorized, "This account is not in the broker configuration.");
                    return;
                }
                catch (BrokerException ex) when (ex.Code == ErrorCode.Disconnected)
                {
                    Show(ConnectionState.BrokerNotRunning, "The broker is not running, or the connection was lost. Trying again.");
                    VirtualMachines.Status = "Not connected: the list may be out of date.";
                }
                catch (HyperWardException ex)
                {
                    Show(ConnectionState.Failed, $"{ErrorText.Words(ex.Code)} ({ErrorText.CodeName(ex.Code)}): {ErrorText.Describe(ex)}");
                    return;
                }

                await Task.Delay(_options.RetryDelay, cancel);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Keeps the list current until the connection is lost. With <c>subscribe</c> an event means "list again"; without it, or for what
    /// events do not cover (VMs outside a scope), the list is polled. Returns when the subscription ends, so the caller starts over.
    /// </summary>
    private async Task LiveAsync(BrokerContext context, CancellationToken cancel)
    {
        var vms = VirtualMachines;
        if (context.WhyNot("list_vms") is { } why)
        {
            vms.Status = why;
            await Task.Delay(Timeout.Infinite, cancel);
        }

        BrokerClient? events = null;
        try
        {
            if (context.WhyNot("subscribe") is null)
            {
                events = new BrokerClient(new BrokerClientOptions(_options.PipeName));
                try
                {
                    await events.SubscribeAsync(cancel);
                }
                catch (BrokerException ex) when (ex.Code is not (ErrorCode.Disconnected or ErrorCode.AccessDenied))
                {
                    // The cap on subscriptions, for one: poll instead.
                    Activity.Add("subscribe", "").Fail(ex);
                    events.Dispose();
                    events = null;
                }
            }

            // Listed after subscribing, so a change in between is not lost.
            await ListAsync();
            if (events is null)
            {
                vms.Status = "Refreshed every few seconds.";
                await PollAsync(cancel);
                return;
            }

            // A subscription of a scoped caller says nothing about the other VMs, which the list still shows.
            vms.Status = context.Who.Vms is null ? "Live." : "Live for your VMs; the others refresh every few seconds.";
            using var done = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var polling = context.Who.Vms is null ? Task.CompletedTask : PollAsync(done.Token);
            try
            {
                while (await events.ReadEventAsync(done.Token) is { } line && line["event"]?.ToString() == "vm")
                {
                    _ = vms.RefreshAsync();
                }
            }
            finally
            {
                await done.CancelAsync();
                try
                {
                    await polling;
                }
                catch (Exception ex) when (ex is OperationCanceledException or BrokerException)
                {
                }
            }

            // The caller waits and starts over; until then nothing here is known to be current.
            vms.Status = "The subscription ended: the list may be out of date.";
            Show(ConnectionState.Connecting, "The subscription ended. Connecting again...");
        }
        finally
        {
            events?.Dispose();
        }

        async Task ListAsync()
        {
            await vms.RefreshAsync();
            if (vms.LastError is { Code: ErrorCode.Disconnected } lost)
            {
                throw new BrokerException(lost.Code, lost.Message);
            }
        }

        async Task PollAsync(CancellationToken token)
        {
            while (true)
            {
                await Task.Delay(_options.PollInterval, token);
                await ListAsync();
            }
        }
    }
}
