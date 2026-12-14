using System.Security.Principal;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Core.Tests;
using HyperWard.Gui.ViewModels;
using Xunit;
using static HyperWard.Gui.Tests.TestBroker;

namespace HyperWard.Gui.Tests;

/// <summary>Screens 3.6 and 3.7 against an in-process broker on a real pipe with the in-memory backend.</summary>
public sealed class DisksAndNetworkTests
{
    [Fact]
    public void ADiskIsMadeAttachedAndDetachedUnderAnAllowedRoot() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var rig = await Rig.StartAsync([web]);
        var disks = rig.Disks;
        await rig.ChooseAsync(disks, "web");
        Assert.Equal(rig.Root, disks.Root?.Value, ignoreCase: true);

        disks.FileName = "data";
        await disks.Create.RunAsync();
        Assert.Equal(("create_vhd", "Done"), (rig.Last.Operation, rig.Last.Result));
        Assert.Empty(rig.Gui.Prompts.Notices); // verified operations: no notice

        disks.FileName = "system.vhdx";
        disks.CreateOnAttach = true;
        await disks.Attach.RunAsync();
        var row = Assert.Single(disks.Disks);
        Assert.EndsWith(@"\system.vhdx", row.Info.Path);
        Assert.Empty(rig.Gui.Prompts.Confirmations);

        disks.Selected = row;
        await disks.Detach.RunAsync();
        Assert.Equal("Cancelled.", rig.Last.Message);
        Assert.Single(rig.Broker.Backend.ListDisks(web.Id));

        rig.Gui.Prompts.Answer = _ => true;
        await disks.Detach.RunAsync();
        Assert.Contains("The disk file stays.", rig.Gui.Prompts.Confirmations[^1].Body);
        Assert.Equal("Done", rig.Last.Result);
        Assert.Empty(disks.Disks);
    });

    [Fact]
    public void ADvdDriveIsAddedFilledEjectedAndRemoved() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var rig = await Rig.StartAsync([web]);
        File.WriteAllBytes(Path.Combine(rig.Root, "setup.iso"), []);
        var disks = rig.Disks;
        await rig.ChooseAsync(disks, "web");
        Assert.Equal("The VM has no DVD drives.", disks.DvdStatus);

        await disks.AddDvd.RunAsync();
        Assert.Equal(("add_vm_dvd_drive", "Done"), (rig.Last.Operation, rig.Last.Result));
        disks.SelectedDvd = Assert.Single(disks.Dvds);
        Assert.Equal("empty", disks.SelectedDvd.Media);
        Assert.Equal("The drive is already empty.", disks.Eject.Reason);

        foreach (var name in new[] { @"..\x", @"C:\x", "a/.. /x" })
        {
            disks.IsoName = name;
            Assert.False(disks.Insert.IsEnabled, name);
        }

        disks.IsoName = "setup";
        await disks.Insert.RunAsync();
        Assert.Equal("Done", rig.Last.Result);
        Assert.EndsWith(@"\setup.iso", Assert.Single(disks.Dvds).Info.IsoPath);
        Assert.Empty(rig.Gui.Prompts.Confirmations);
        Assert.Equal("The drive is not empty; eject what is in it first.", disks.Insert.Reason);

        await disks.Eject.RunAsync();
        Assert.Equal("Cancelled.", rig.Last.Message);
        Assert.NotNull(Assert.Single(rig.Broker.Backend.ListDvdDrives(web.Id)).IsoPath);

        rig.Gui.Prompts.Answer = _ => true;
        await disks.Eject.RunAsync();
        Assert.Contains("The ISO file stays.", rig.Gui.Prompts.Confirmations[^1].Body);
        Assert.Null(Assert.Single(disks.Dvds).Info.IsoPath);

        // A change behind the person's back stops the action before the dialog.
        var asked = rig.Gui.Prompts.Confirmations.Count;
        rig.Broker.Backend.InsertDvd(web.Id, disks.SelectedDvd!.Info.Id, Path.Combine(rig.Root, "setup.iso"));
        await disks.RemoveDvd.RunAsync();
        Assert.Equal("The DVD drive changed while you were looking.", rig.Last.Message);
        Assert.Equal(asked, rig.Gui.Prompts.Confirmations.Count);

        disks.SelectedDvd = Assert.Single(disks.Dvds);
        await disks.RemoveDvd.RunAsync();
        Assert.Contains("the ISO file stays", rig.Gui.Prompts.Confirmations[^1].Body);
        Assert.Empty(disks.Dvds);

        // Every change carries expect_state.
        rig.Broker.Backend.SetPower(web.Id, PowerAction.Start);
        await disks.AddDvd.RunAsync();
        Assert.Equal(ErrorCode.InvalidState, rig.Last.Code);
        Assert.Contains("expect_state", rig.Last.Message);
    });

    [Fact]
    public void DvdControlsFollowTheTierAndTheStateAndTheBrokerChecksThePath() => UiThread.Run(async () =>
    {
        await using var rig = await Rig.StartAsync([Vm("web"), Vm("busy", VmState.Running)]);
        var disks = rig.Disks;
        await rig.ChooseAsync(disks, "busy");
        Assert.Equal("The VM must be off.", disks.AddDvd.Reason);

        await rig.ChooseAsync(disks, "web");
        await disks.AddDvd.RunAsync();
        disks.SelectedDvd = Assert.Single(disks.Dvds);
        disks.IsoName = "missing";
        await disks.Insert.RunAsync();
        Assert.Equal(ErrorCode.NotFound, rig.Last.Code);
    });

    [Fact]
    public void TheNameStaysRelativeAndTheFormFollowsThePolicy() => UiThread.Run(async () =>
    {
        await using var rig = await Rig.StartAsync([Vm("web"), Vm("busy", VmState.Running)]);
        var disks = rig.Disks;
        await rig.ChooseAsync(disks, "web");

        foreach (var name in new[] { @"..\x", @"C:\x", @"\x", "a/../x", "a/.. /x" })
        {
            disks.FileName = name;
            Assert.False(disks.Create.IsEnabled, name);
            Assert.False(disks.Attach.IsEnabled, name);
        }

        disks.FileName = @"team\x";
        Assert.True(disks.Create.IsEnabled);
        disks.SizeGb = "100000";
        Assert.StartsWith("Your policy allows at most", disks.Create.Reason);
        Assert.False(disks.CanChooseFixed);
        Assert.False(disks.CanChooseReadOnly);

        await rig.ChooseAsync(disks, "busy");
        Assert.Equal("The VM must be off.", disks.Attach.Reason);
    });

    [Fact]
    public void WithoutAnAllowedDirectoryOrTierTheControlsSayWhy() => UiThread.Run(async () =>
    {
        await using var rig = await Rig.StartAsync([Vm("web")], tiers: ["read"], roots: false);
        await rig.ChooseAsync(rig.Disks, "web");
        await rig.ChooseAsync(rig.Network, "web");

        Assert.Equal("Needs tier provision.", rig.Disks.Attach.Reason);
        Assert.Equal("Needs tier provision.", rig.Disks.AddDvd.Reason);
        Assert.Equal("Needs tier provision.", rig.Disks.Insert.Reason);
        Assert.Equal("The VM has no DVD drives.", rig.Disks.DvdStatus);
        Assert.Equal("No allowed directory is configured.", rig.Disks.PathPreview);
        Assert.Equal("Needs tier provision.", rig.Network.CreateSwitch.Reason);
        Assert.Equal("Needs tier destructive.", rig.Network.DeleteSwitch.Reason);
        Assert.Equal("Needs tier provision.", rig.Network.AddNic.Reason);
    });

    [Fact]
    public void AStaleStateChangesNothingBecauseOfExpectState() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var rig = await Rig.StartAsync([web]);
        await rig.ChooseAsync(rig.Network, "web");

        // Nothing awaits between the start and the click, so the screen still shows the VM as off.
        rig.Broker.Backend.SetPower(web.Id, PowerAction.Start);
        await rig.Network.AddNic.RunAsync();

        Assert.Equal(ErrorCode.InvalidState, rig.Last.Code);
        Assert.Contains("expect_state", rig.Last.Message);
        Assert.Empty(rig.Broker.Backend.ListNics(web.Id));
    });

    [Fact]
    public void AdaptersConnectDisconnectAndGoWithAConfirmation() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var rig = await Rig.StartAsync([web]);
        rig.Broker.Backend.CreateSwitch(new CreateSwitchRequest("lab", "private"));
        rig.Broker.Backend.CreateSwitch(new CreateSwitchRequest("outside", "internal"));
        var network = rig.Network;
        await rig.ChooseAsync(network, "web");

        // Only switches the policy allows are offered.
        Assert.Equal("", network.SwitchNote);
        Assert.Equal(["Allowed", "Not allowed"], network.Switches.Select(s => s.Connecting));
        Assert.StartsWith("lab", Assert.Single(network.Targets).Label);

        await network.AddNic.RunAsync();
        network.SelectedNic = Assert.Single(network.Nics);
        Assert.Equal("The adapter is not connected.", network.DisconnectNic.Reason);

        rig.Gui.Prompts.Answer = _ => true;
        network.Target = network.Targets[0];
        await network.ConnectNic.RunAsync();
        Assert.Equal("lab", Assert.Single(network.Nics).Switch);
        // There was no connection to replace.
        Assert.DoesNotContain("replaced", rig.Gui.Prompts.Confirmations[^1].Body);

        await network.DisconnectNic.RunAsync();
        Assert.Null(Assert.Single(rig.Broker.Backend.ListNics(web.Id)).SwitchId);

        // A change behind the person's back stops the action before the dialog.
        var asked = rig.Gui.Prompts.Confirmations.Count;
        rig.Broker.Backend.ConnectNic(web.Id, network.SelectedNic!.Info.Id, rig.Broker.Backend.ListSwitches()[0].Id);
        await network.RemoveNic.RunAsync();
        Assert.Equal("The adapter changed while you were looking.", rig.Last.Message);
        Assert.Equal(asked, rig.Gui.Prompts.Confirmations.Count);

        network.SelectedNic = Assert.Single(network.Nics);
        await network.RemoveNic.RunAsync();
        Assert.Empty(rig.Broker.Backend.ListNics(web.Id));
    });

    [Fact]
    public void DeletingASwitchNeedsItsExactNameAndIsRefusedWhileInUse() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var rig = await Rig.StartAsync([web]);
        var network = rig.Network;
        await network.RefreshAsync();
        Assert.Equal("There are no virtual switches on this host.", network.SwitchNote);
        network.NewSwitchName = "lab";
        await network.CreateSwitch.RunAsync();
        Assert.Contains("has not been verified", Assert.Single(rig.Gui.Prompts.Notices)); // create_vswitch is still written
        network.SelectedSwitch = Assert.Single(network.Switches);
        rig.Broker.Backend.AddNic(web.Id, new AddNicRequest(SwitchId: network.SelectedSwitch.Info.Id));

        rig.Gui.Prompts.Answer = c =>
        {
            Assert.False(c.CanConfirm);
            c.TypedText = "LAB";
            return true;
        };
        await network.DeleteSwitch.RunAsync();
        Assert.Equal("Cancelled.", rig.Last.Message);

        rig.Gui.Prompts.Answer = c =>
        {
            c.TypedText = "lab";
            return true;
        };
        await network.DeleteSwitch.RunAsync();
        Assert.Equal(ErrorCode.InvalidState, rig.Last.Code);
        Assert.Single(rig.Broker.Backend.ListSwitches());

        rig.Broker.Backend.RemoveNic(web.Id, rig.Broker.Backend.ListNics(web.Id)[0].Id);
        await network.DeleteSwitch.RunAsync();
        Assert.Equal("Done", rig.Last.Result);
        Assert.Empty(network.Switches);
    });

    [Fact]
    public void HostTextIsEscapedAndAnUntypableSwitchCannotBeDeleted() => UiThread.Run(async () =>
    {
        await using var rig = await Rig.StartAsync([Vm("web")]);
        rig.Broker.Backend.CreateSwitch(new CreateSwitchRequest("a\u202eb", "private"));
        await rig.Network.RefreshAsync();

        var row = Assert.Single(rig.Network.Switches);
        Assert.Equal(@"a\u202eb", row.Name);
        rig.Network.SelectedSwitch = row;
        Assert.False(rig.Network.DeleteSwitch.IsEnabled);
    });

    /// <summary>A broker whose caller has a disk directory, which <see cref="TestBroker.Start"/> does not set.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly string _dir = TestTemp.Create("hw-gui-devices");
        private readonly AuditLog _audit;
        private Task _server = Task.CompletedTask;

        private Rig(VmInfo[] vms)
        {
            Broker = new TestBroker(vms);
            Gui = new Gui(Broker);
            Root = Directory.CreateDirectory(Path.Combine(_dir, "disks")).FullName;
            _audit = new AuditLog(Path.Combine(_dir, "audit.jsonl"));
        }

        public TestBroker Broker { get; }

        public Gui Gui { get; }

        public string Root { get; }

        public DisksViewModel Disks => Gui.Main.Screens.OfType<DisksViewModel>().Single();

        public NetworkViewModel Network => Gui.Main.Screens.OfType<NetworkViewModel>().Single();

        public ActivityEntry Last => Gui.Main.Activity.Entries[0];

        public static async Task<Rig> StartAsync(VmInfo[] vms, string[]? tiers = null, bool roots = true)
        {
            var rig = new Rig(vms);
            var caller = new JsonObject
            {
                ["sid"] = WindowsIdentity.GetCurrent().User!.Value,
                ["tiers"] = new JsonArray([.. (tiers ?? ["read", "operate", "provision", "destructive"]).Select(t => (JsonNode)t)]),
            };
            if (roots)
            {
                caller["paths"] = rig.Root;
            }

            var config = BrokerConfig.Parse(new JsonObject { ["callers"] = new JsonArray(caller) }.ToJsonString());
            var server = new BrokerServer(rig.Broker.Pipe, rig.Broker.Backend, config, auditLog: rig._audit);
            rig._server = Task.Run(() => server.RunAsync(rig._stop.Token));
            await rig.Gui.ConnectAsync();
            return rig;
        }

        public async Task ChooseAsync(DeviceScreenViewModel screen, string vm)
        {
            screen.Machine = screen.Machines.Single(r => r.RawName == vm);
            await screen.RefreshAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Gui.DisposeAsync();
            await _stop.CancelAsync();
            await Task.WhenAny(_server, Task.Delay(5000));
            _stop.Dispose();
            _audit.Dispose();
            await Broker.DisposeAsync();
            TestTemp.Delete(_dir);
        }
    }
}
