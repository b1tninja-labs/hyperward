using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Core.Tests;
using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui.Tests;

internal static class Init
{
    [ModuleInitializer]
    internal static void ClaimTempRoot() => TestTemp.Initialise();
}

/// <summary>A one-thread synchronization context, standing in for the UI dispatcher the view models run on.</summary>
internal static class UiThread
{
    public static void Run(Func<Task> body)
    {
        var queue = new BlockingCollection<(SendOrPostCallback, object?)>();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Context(queue));
        try
        {
            var task = body();
            task.ContinueWith(_ => queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (callback, state) in queue.GetConsumingEnumerable())
            {
                callback(state);
            }

            task.GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>Waits, letting posted work run, until the condition holds.</summary>
    public static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Xunit.Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "Timed out waiting for " + what);
            await Task.Delay(20);
        }
    }

    private sealed class Context(BlockingCollection<(SendOrPostCallback, object?)> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
                // The test body has finished.
            }
        }
    }
}

/// <summary>Answers the dialogs and records them.</summary>
internal sealed class FakePrompts : IUserPrompts
{
    public List<ConfirmationViewModel> Confirmations { get; } = [];

    public List<string> Notices { get; } = [];

    public Func<ConfirmationViewModel, bool> Answer { get; set; } = _ => false;

    public string? Address { get; set; }

    public Task<bool> ConfirmAsync(ConfirmationViewModel confirmation)
    {
        Confirmations.Add(confirmation);
        return Task.FromResult(Answer(confirmation));
    }

    public List<ConnectViewModel> Connects { get; } = [];

    /// <summary>What each connect dialog held when it opened.</summary>
    public List<string> OpenedWith { get; } = [];

    public Task<bool> AskAddressAsync(ConnectViewModel connect)
    {
        Connects.Add(connect);
        OpenedWith.Add(connect.Address);
        connect.Address = Address ?? "";
        return Task.FromResult(Address is not null);
    }

    public Task NotifyAsync(string title, string message)
    {
        Notices.Add(message);
        return Task.CompletedTask;
    }
}

internal sealed class FakeStarter : IProcessStarter
{
    public List<ProcessStartInfo> Started { get; } = [];

    public void Start(ProcessStartInfo start) => Started.Add(start);
}

/// <summary>A real broker on a real pipe over the in-memory backend, for the account running the tests.</summary>
internal sealed class TestBroker : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly string _dir = TestTemp.Create("hw-gui");
    private readonly AuditLog _audit;
    private Task _server = Task.CompletedTask;

    public TestBroker(params VmInfo[] vms)
    {
        Backend = new InMemoryBackend(vms);
        _audit = new AuditLog(Path.Combine(_dir, "audit.jsonl"));
    }

    public string Pipe { get; } = "hw-gui-" + Guid.NewGuid().ToString("N");

    public InMemoryBackend Backend { get; }

    public static VmInfo Vm(string name, VmState state = VmState.Off) => new(Guid.NewGuid(), name, state, 2, 0, 0);

    public void Start(string tiers = "\"read\",\"operate\",\"provision\",\"destructive\"", Guid? scope = null, string? approval = null)
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var json = $$"""
            {"callers":[{"sid":"{{sid}}","tiers":[{{tiers}}]{{(scope is null ? "" : $",\"vms\":[\"{scope}\"]")}}{{(approval is null ? "" : $",\"approval\":[{approval}]")}}}]}
            """;
        var server = new BrokerServer(Pipe, Backend, BrokerConfig.Parse(json), auditLog: _audit);
        _server = Task.Run(() => server.RunAsync(_stop.Token));
    }

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAny(_server, Task.Delay(5000));
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stop.Dispose();
        _audit.Dispose();
        TestTemp.Delete(_dir);
    }
}

/// <summary>The view model under test and the fakes around it.</summary>
internal sealed class Gui : IAsyncDisposable
{
    public Gui(TestBroker broker, string? viewer = null, ConsoleFeature? console = null)
    {
        Main = new MainViewModel(
            new GuiOptions(broker.Pipe) { RetryDelay = TimeSpan.FromMilliseconds(100), PollInterval = TimeSpan.FromMilliseconds(200) },
            Prompts,
            Starter,
            viewer,
            console);
    }

    public MainViewModel Main { get; }

    public FakePrompts Prompts { get; } = new();

    public FakeStarter Starter { get; } = new();

    public VmListViewModel Vms => Main.VirtualMachines;

    /// <summary>Starts and waits for the connection and the first list.</summary>
    public async Task ConnectAsync()
    {
        Main.Start();
        await UiThread.Until(() => Main.State == ConnectionState.Connected && (Vms.Status.StartsWith("Live", StringComparison.Ordinal) || Vms.Status.StartsWith("Refreshed", StringComparison.Ordinal)), "the connection");
    }

    public VmRow Select(string name) => Vms.Selected = Vms.Rows.Single(r => r.RawName == name);

    public ValueTask DisposeAsync() => Main.DisposeAsync();
}
