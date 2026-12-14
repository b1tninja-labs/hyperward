using System.Security.Principal;
using System.Text.Json;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Core.Tests;
using HyperWard.Gui.ViewModels;
using Xunit;
using static HyperWard.Gui.Tests.TestBroker;

namespace HyperWard.Gui.Tests;

/// <summary>Screen 3.8: the definition file an export wrote, shown and offered as the import path.</summary>
public sealed class ExportedDefinitionTests
{
    [Fact]
    public void TheExportedDefinitionFillsTheImportFieldsAndImports() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var host = new Host(web);
        host.Backend.PlannedMemoryMb = 1024;
        host.Backend.PlannedProcessors = 1;
        await host.ConnectAsync();
        var screen = host.Screen;
        Assert.Equal("No export has named its definition file.", screen.UseExported.Reason);
        screen.Vm = screen.Vms.Single();
        screen.ExportName = "web-1";
        screen.SnapshotName = "left-over";

        await screen.Export.RunAsync();

        var below = Path.Join("web-1", "Virtual Machines", $"{web.Id}.vmcx");
        var definition = Path.Join(host.Exports, below);
        Assert.Contains($"Definition file: {definition}.", screen.ExportResult);
        Assert.True(screen.UseExported.IsEnabled);

        // Offered, not applied: the import fields are the person's until the button is pressed.
        Assert.Equal("", screen.DefinitionName);
        var changed = new List<string?>();
        screen.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await screen.UseExported.RunAsync();

        Assert.Equal(host.Exports, screen.DefinitionRoot!.Path);
        Assert.Equal(below, screen.DefinitionName);
        Assert.Equal("", screen.SnapshotName);
        Assert.Contains(nameof(screen.DefinitionName), changed);

        // The fake backend writes nothing, so the file is put there for the import.
        Directory.CreateDirectory(Path.GetDirectoryName(definition)!);
        File.WriteAllText(definition, "x");
        await screen.Import.RunAsync();
        Assert.StartsWith("Imported ", screen.ImportResult);
        Assert.Equal(2, host.Backend.ListVms().Count);
    });

    [Fact]
    public void AnExportThatCannotNameItsDefinitionSaysSoAndOffersNothing() => UiThread.Run(async () =>
    {
        await using var host = new Host(Vm("web"));
        await host.ConnectAsync();
        var screen = host.Screen;
        screen.Vm = screen.Vms.Single();
        screen.ExportName = "first";
        await screen.Export.RunAsync();
        Assert.True(screen.UseExported.IsEnabled);

        // The path of an earlier export does not stay on offer.
        host.Backend.ExportDefinitionUnknown = true;
        screen.ExportName = "second";
        await screen.Export.RunAsync();

        Assert.Contains("The definition file it wrote could not be identified.", screen.ExportResult);
        Assert.False(screen.UseExported.IsEnabled);
        Assert.Equal("No export has named its definition file.", screen.UseExported.Reason);
    });

    [Fact]
    public void ACallerThatMayNotImportIsNotOfferedThePath() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var host = new Host(web) { Scope = web.Id };
        await host.ConnectAsync();
        var screen = host.Screen;
        screen.Vm = screen.Vms.Single();
        screen.ExportName = "out";
        await screen.Export.RunAsync();

        Assert.Equal("Not offered to an account with a VM scope.", screen.UseExported.Reason);
    });

    private sealed class Host : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly string _dir = TestTemp.Create("hw-gui-exportdef");
        private readonly string _pipe = "hw-gui-" + Guid.NewGuid().ToString("N");
        private Task _server = Task.CompletedTask;

        public Host(params VmInfo[] vms)
        {
            Backend = new InMemoryBackend(vms);
            Directory.CreateDirectory(Exports);
            Main = new MainViewModel(
                new GuiOptions(_pipe) { RetryDelay = TimeSpan.FromMilliseconds(100), PollInterval = TimeSpan.FromMilliseconds(200) },
                new FakePrompts(),
                new FakeStarter(),
                null);
        }

        public Guid? Scope { get; init; }

        public string Exports => Path.Combine(_dir, "exports");

        public InMemoryBackend Backend { get; }

        public MainViewModel Main { get; }

        public ExportImportViewModel Screen => Main.Screens.OfType<ExportImportViewModel>().Single();

        public async Task ConnectAsync()
        {
            var sid = WindowsIdentity.GetCurrent().User!.Value;
            var scope = Scope is null ? "" : $",\"vms\":[\"{Scope}\"]";
            var json = $$"""{"callers":[{"sid":"{{sid}}","tiers":["read","operate","provision"]{{scope}},"export_paths":{{JsonSerializer.Serialize(Exports)}}}]}""";
            var server = new BrokerServer(_pipe, Backend, BrokerConfig.Parse(json));
            _server = Task.Run(() => server.RunAsync(_stop.Token));
            Main.Start();
            await UiThread.Until(
                () => Main.State == ConnectionState.Connected && Main.VirtualMachines.Rows.Count == Backend.ListVms().Count
                    && (Main.VirtualMachines.Status.StartsWith("Live", StringComparison.Ordinal) || Main.VirtualMachines.Status.StartsWith("Refreshed", StringComparison.Ordinal)),
                "the connection");
        }

        public async ValueTask DisposeAsync()
        {
            await Main.DisposeAsync();
            await _stop.CancelAsync();
            await Task.WhenAny(_server, Task.Delay(5000));
            _stop.Dispose();
            TestTemp.Delete(_dir);
        }
    }
}
