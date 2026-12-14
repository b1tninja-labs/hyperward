using System.Security.Principal;
using System.Text.Json;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Core.Tests;
using HyperWard.Gui.ViewModels;
using Xunit;
using static HyperWard.Gui.Tests.TestBroker;

namespace HyperWard.Gui.Tests;

/// <summary>Screen 3.8 against an in-process broker on a real pipe with the in-memory backend.</summary>
public sealed class ExportImportTests
{
    [Fact]
    public void AnExportIsSentWithoutADialogAndItsInfoIsShown() => UiThread.Run(async () =>
    {
        await using var host = new Host(Vm("web"));
        await host.ConnectAsync();
        var screen = host.Screen;
        Assert.True(screen.IsBuilt);
        Assert.Equal("Select a virtual machine.", screen.Export.Reason);
        screen.Vm = Assert.Single(screen.Vms);
        Assert.Equal("Enter a name for the new folder.", screen.Export.Reason);
        Assert.Equal(host.Exports, Assert.Single(screen.ExportRoots).Path);
        Assert.True(screen.CopyStorage);
        Assert.False(screen.IncludeCheckpoints);
        screen.ExportName = "web-1";

        await screen.Export.RunAsync();

        Assert.Empty(host.Prompts.Confirmations);
        Assert.Empty(host.Prompts.Notices);
        var entry = Assert.Single(host.Main.Activity.Entries);
        Assert.Equal(("export_vm", "web", "Done"), (entry.Operation, entry.Target, entry.Result));
        Assert.Contains(Path.Join(host.Exports, "web-1"), screen.ExportResult);
        Assert.Contains("Storage copied: yes. Checkpoints included: no.", screen.ExportResult);

        // The same folder again: the broker's refusal, verbatim, and the notice is not repeated.
        await screen.Export.RunAsync();
        Assert.StartsWith("Rejected (ALREADY_EXISTS): ", screen.ExportResult);
        Assert.Empty(host.Prompts.Notices);
    });

    [Fact]
    public void ExportNeedsAnOffOrSavedVmAndSendsTheStateThatWasSeen() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var host = new Host(web);
        await host.ConnectAsync();
        var screen = host.Screen;
        screen.Vm = screen.Vms.Single();
        screen.ExportName = "out";

        // Saved can also be exported, so only expect_state can refuse this. No await between the change and the click.
        host.Backend.SetPower(web.Id, PowerAction.Start);
        host.Backend.SetPower(web.Id, PowerAction.Save);
        await screen.Export.RunAsync();
        Assert.Equal(ErrorCode.InvalidState, host.Main.Activity.Entries.Single(e => e.Operation == "export_vm").Code);

        host.Backend.SetPower(web.Id, PowerAction.Start);
        await UiThread.Until(() => screen.Vm?.State == VmState.Running, "the state");
        Assert.Equal("The VM must be off or saved.", screen.Export.Reason);
        Assert.False(screen.Export.IsEnabled);
    });

    [Fact]
    public void ThePathPolicyIsTheBrokersAndItsRefusalIsShown() => UiThread.Run(async () =>
    {
        await using var host = new Host(Vm("web"));
        await host.ConnectAsync();
        var screen = host.Screen;
        screen.Vm = screen.Vms.Single();
        screen.ExportName = @"..\..\outside";
        Assert.True(screen.Export.IsEnabled);

        await screen.Export.RunAsync();

        var entry = Assert.Single(host.Main.Activity.Entries);
        Assert.NotEqual(ErrorCode.Ok, entry.Code);
        Assert.Contains(entry.Message, screen.ExportResult);
    });

    [Fact]
    public void AnImportMakesANewVm() => UiThread.Run(async () =>
    {
        await using var host = new Host();
        File.WriteAllText(Path.Combine(host.Exports, "copy.xml"), "<x/>");
        host.Backend.PlannedMemoryMb = 1024;
        host.Backend.PlannedProcessors = 1;
        await host.ConnectAsync();
        var screen = host.Screen;
        Assert.Equal([host.Exports, host.Disks], screen.ImportRoots.Select(r => r.Path));
        Assert.Equal("Enter the definition file below the directory.", screen.Import.Reason);
        screen.DefinitionName = "copy.xml";

        await screen.Import.RunAsync();

        Assert.Empty(host.Prompts.Confirmations);
        Assert.Equal("Done", Assert.Single(host.Main.Activity.Entries).Result);
        var vm = Assert.Single(host.Backend.ListVms());
        Assert.Contains(vm.Id.ToString(), screen.ImportResult);
        Assert.Contains(screen.Vms, r => r.Id == vm.Id);
        Assert.True(screen.Import.IsEnabled);
    });

    [Fact]
    public void ADefinitionPointingOutsideTheRootsSaysThePlannedVmWasDiscarded() => UiThread.Run(async () =>
    {
        await using var host = new Host();
        File.WriteAllText(Path.Combine(host.Exports, "evil.xml"), "<x/>");
        host.Backend.PlannedMemoryMb = 1024;
        host.Backend.PlannedProcessors = 1;
        host.Backend.PlannedStoragePaths = [@"C:\Windows\hw-outside.vhdx"];
        await host.ConnectAsync();
        var screen = host.Screen;
        screen.DefinitionName = "evil.xml";

        await screen.Import.RunAsync();

        Assert.Empty(host.Backend.ListVms());
        var entry = Assert.Single(host.Main.Activity.Entries);
        Assert.Equal(ErrorCode.PolicyDenied, entry.Code);
        Assert.Contains(@"C:\Windows\hw-outside.vhdx", entry.Message);
        Assert.Equal($"{entry.Result}: {entry.Message} The planned VM was discarded.", screen.ImportResult);
    });

    [Fact]
    public void AScopedCallerMayExportItsVmButNotImport() => UiThread.Run(async () =>
    {
        var mine = Vm("mine");
        await using var host = new Host(mine, Vm("other")) { Scope = mine.Id };
        await host.ConnectAsync();
        var screen = host.Screen;
        Assert.Equal("Not offered to an account with a VM scope.", screen.Import.Reason);
        screen.Vm = screen.Vms.Single(r => r.RawName == "other");
        Assert.Equal("This VM is not in your scope.", screen.Export.Reason);
        screen.Vm = screen.Vms.Single(r => r.RawName == "mine");
        screen.ExportName = "mine";
        Assert.True(screen.Export.IsEnabled);
    });

    [Fact]
    public void WithoutTheTierOrADirectoryTheActionsSayWhy() => UiThread.Run(async () =>
    {
        await using (var reader = new Host(Vm("web")) { Tiers = "\"read\"" })
        {
            await reader.ConnectAsync();
            Assert.Equal("Needs tier provision.", reader.Screen.Export.Reason);
            Assert.Equal("Needs tier provision.", reader.Screen.Import.Reason);
        }

        await using var bare = new Host(Vm("web")) { WithRoots = false };
        await bare.ConnectAsync();
        Assert.Equal("No allowed directory is configured.", bare.Screen.Export.Reason);
        Assert.Equal("No allowed directory is configured.", bare.Screen.Import.Reason);
    });

    /// <summary><see cref="TestBroker"/> with directories in the caller's policy, and the shell over it.</summary>
    private sealed class Host : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly string _dir = TestTemp.Create("hw-gui-transfer");
        private readonly string _pipe = "hw-gui-" + Guid.NewGuid().ToString("N");
        private Task _server = Task.CompletedTask;

        public Host(params VmInfo[] vms)
        {
            Backend = new InMemoryBackend(vms);
            Directory.CreateDirectory(Exports);
            Directory.CreateDirectory(Disks);
            Main = new MainViewModel(
                new GuiOptions(_pipe) { RetryDelay = TimeSpan.FromMilliseconds(100), PollInterval = TimeSpan.FromMilliseconds(200) },
                Prompts,
                new FakeStarter(),
                null);
        }

        public string Tiers { get; init; } = "\"read\",\"operate\",\"provision\"";

        public Guid? Scope { get; init; }

        public bool WithRoots { get; init; } = true;

        public string Exports => Path.Combine(_dir, "exports");

        public string Disks => Path.Combine(_dir, "disks");

        public InMemoryBackend Backend { get; }

        public FakePrompts Prompts { get; } = new();

        public MainViewModel Main { get; }

        public ExportImportViewModel Screen => Main.Screens.OfType<ExportImportViewModel>().Single();

        public async Task ConnectAsync()
        {
            var sid = WindowsIdentity.GetCurrent().User!.Value;
            var scope = Scope is null ? "" : $",\"vms\":[\"{Scope}\"]";
            var roots = WithRoots ? $",\"paths\":{JsonSerializer.Serialize(Disks)},\"export_paths\":{JsonSerializer.Serialize(Exports)}" : "";
            var json = $$"""{"callers":[{"sid":"{{sid}}","tiers":[{{Tiers}}]{{scope}}{{roots}}}]}""";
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
