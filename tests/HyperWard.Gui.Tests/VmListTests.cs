using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Gui.ViewModels;
using Xunit;
using static HyperWard.Gui.Tests.TestBroker;

namespace HyperWard.Gui.Tests;

/// <summary>The view models against an in-process broker on a real pipe with the in-memory backend.</summary>
public sealed class VmListTests
{
    [Fact]
    public void TheListIsLiveThroughSubscribe() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();

        Assert.Equal("Live.", gui.Vms.Status);
        var row = Assert.Single(gui.Vms.Rows);
        Assert.Equal(VmState.Off, row.State);
        gui.Vms.Selected = row;

        // A change made behind the GUI's back arrives as an event, and the same row object is updated in place.
        broker.Backend.SetPower(web.Id, PowerAction.Start);
        await UiThread.Until(() => row.State == VmState.Running, "the state event");
        Assert.Same(row, gui.Vms.Selected);
        Assert.True(gui.Vms.Shutdown.IsEnabled);

        broker.Backend.CreateVm(new CreateVmRequest("api"));
        await UiThread.Until(() => gui.Vms.Rows.Select(r => r.RawName).SequenceEqual(["api", "web"]), "the added event");
    });

    [Fact]
    public void AScopedCallerSeesEveryVmAndPollsForTheOnesEventsDoNotCover() => UiThread.Run(async () =>
    {
        var mine = Vm("mine");
        var other = Vm("other");
        await using var broker = new TestBroker(mine, other);
        broker.Start(scope: mine.Id);
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();

        Assert.Equal(2, gui.Vms.Rows.Count);
        var row = gui.Select("other");
        Assert.False(gui.Vms.Start.IsEnabled);
        Assert.Equal("This VM is not in your scope.", gui.Vms.Start.Reason);
        Assert.Equal("Not offered to an account with a VM scope.", gui.Vms.NewVm.Reason);

        broker.Backend.SetPower(other.Id, PowerAction.Start);
        await UiThread.Until(() => row.State == VmState.Running, "the poll");

        gui.Select("mine");
        Assert.True(gui.Vms.Start.IsEnabled);
    });

    [Fact]
    public void EnablementFollowsTiersAndState() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("web"));
        broker.Start("\"read\"");
        await using var gui = new Gui(broker);
        Assert.Equal("Not connected to the broker.", gui.Vms.Start.Reason);
        await gui.ConnectAsync();
        Assert.Equal("Select a virtual machine.", gui.Vms.Start.Reason);
        gui.Select("web");

        Assert.Equal("Needs tier operate.", gui.Vms.Start.Reason);
        Assert.Equal("Needs tier destructive.", gui.Vms.Delete.Reason);
        Assert.Equal("Needs tier provision.", gui.Vms.NewVm.Reason);
        Assert.Contains("Tiers: read.", gui.Main.PolicySummary);
        Assert.Contains("Tiers: read", gui.Main.PolicyAndAudit.Policy);
        var create = gui.Main.Screens.Single(s => s.Section == "3.4");
        Assert.Equal(["create_vm: Needs tier provision."], create.Availability);
        Assert.Equal("", create.Badge); // create_vm is verified
        Assert.Contains(gui.Main.Screens, s => s.Badge == "Not yet verified on a real host.");
        Assert.True(create.IsBuilt);
    });

    [Fact]
    public void ACallerWithoutReadIsToldSo() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("web"));
        broker.Start("\"operate\"");
        await using var gui = new Gui(broker);
        gui.Main.Start();
        await UiThread.Until(() => gui.Vms.Status == "Needs tier read.", "the reason");
        Assert.Empty(gui.Vms.Rows);
        Assert.Equal(ConnectionState.Connected, gui.Main.State);
    });

    [Fact]
    public void AStartIsSentOnceWithoutADialog() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        var row = gui.Select("web");
        Assert.Equal("The VM must be paused.", gui.Vms.Resume.Reason);

        await gui.Vms.Start.RunAsync();

        Assert.Equal(VmState.Running, row.State);
        Assert.Empty(gui.Prompts.Confirmations);
        var entry = Assert.Single(gui.Main.Activity.Entries);
        Assert.Equal(("vm_power start", "web", "Done"), (entry.Operation, entry.Target, entry.Result));
        Assert.Equal("vm_power start web: Done.", entry.AccessibleName);
    });

    [Fact]
    public void AStalePictureChangesNothingBecauseOfExpectState() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        gui.Select("web");

        // Saved is also a state Start works from, so only expect_state can refuse this. No await between the change and the click.
        broker.Backend.SetPower(web.Id, PowerAction.Start);
        broker.Backend.SetPower(web.Id, PowerAction.Save);
        await gui.Vms.Start.RunAsync();

        Assert.Equal(VmState.Saved, broker.Backend.ListVms().Single().State);
        var entry = gui.Main.Activity.Entries.Single(e => e.Operation == "vm_power start");
        Assert.Equal(ErrorCode.InvalidState, entry.Code);
        Assert.Equal("Wrong state (INVALID_STATE)", entry.Result);
        Assert.Contains("expect_state was Off", entry.Message);
    });

    [Fact]
    public void TurnOffAsksAndCancelSendsNothing() => UiThread.Run(async () =>
    {
        var web = Vm("web", VmState.Running);
        await using var broker = new TestBroker(web);
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        gui.Select("web");

        await gui.Vms.TurnOff.RunAsync();
        Assert.Equal(VmState.Running, broker.Backend.ListVms().Single().State);
        var ask = Assert.Single(gui.Prompts.Confirmations);
        Assert.Equal(("Turn off virtual machine", "Turn off", false), (ask.Title, ask.ActionLabel, ask.NeedsText));
        Assert.Contains("Running state is lost.", ask.Body);
        Assert.Contains("web", ask.Body);

        gui.Prompts.Answer = _ => true;
        await gui.Vms.TurnOff.RunAsync();
        Assert.Equal(VmState.Off, broker.Backend.ListVms().Single().State);
    });

    [Fact]
    public void AChangeBeforeTheDialogStopsTheAction() => UiThread.Run(async () =>
    {
        var web = Vm("web", VmState.Running);
        await using var broker = new TestBroker(web);
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        gui.Select("web");
        gui.Prompts.Answer = _ => true;

        broker.Backend.SetPower(web.Id, PowerAction.Pause);
        await gui.Vms.TurnOff.RunAsync();

        Assert.Empty(gui.Prompts.Confirmations);
        Assert.Equal(VmState.Paused, broker.Backend.ListVms().Single().State);
        Assert.Contains("now Paused", Assert.Single(gui.Prompts.Notices));
        Assert.Equal("Not sent", gui.Main.Activity.Entries.Single(e => e.Operation == "vm_power turn_off").Result);
    });

    [Fact]
    public void DeleteNeedsTheExactNameTyped() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("Web"));
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        gui.Select("Web");

        // A view that said yes without the name typed still sends nothing.
        gui.Prompts.Answer = ask =>
        {
            ask.TypedText = "web";
            Assert.False(ask.CanConfirm);
            return true;
        };
        await gui.Vms.Delete.RunAsync();
        Assert.Single(broker.Backend.ListVms());

        gui.Prompts.Answer = ask =>
        {
            ask.TypedText = "Web";
            return ask.CanConfirm;
        };
        await gui.Vms.Delete.RunAsync();

        Assert.Empty(broker.Backend.ListVms());
        Assert.Empty(gui.Vms.Rows);
        Assert.Null(gui.Vms.Selected);

        // The never-run-on-Hyper-V notice appears once, and does not replace the confirmation.
        Assert.Empty(gui.Prompts.Notices); // a verified operation: no notice
        Assert.Equal(2, gui.Prompts.Confirmations.Count);
    });

    [Fact]
    public void DeleteIsNotOfferedForARunningVmOrAHiddenName() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("busy", VmState.Running), Vm("evil\u202egnp.exe"));
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();

        gui.Select("busy");
        Assert.Equal("The VM must be off or saved. Turn it off first.", gui.Vms.Delete.Reason);

        var hidden = gui.Select("evil\u202egnp.exe");
        Assert.Equal(@"evil\u202egnp.exe", hidden.Name);
        Assert.Equal(@"evil\u202egnp.exe, Off", hidden.AccessibleName);
        Assert.Equal(hidden.AccessibleName, hidden.ToString()); // a combo box item's accessible name
        Assert.False(gui.Vms.Delete.IsEnabled);

        // The name is cleaned in the activity pane too, while the request still names the right VM.
        await gui.Vms.Start.RunAsync();
        Assert.Equal(@"evil\u202egnp.exe", gui.Main.Activity.Entries[0].Target);
        Assert.Equal(VmState.Running, hidden.State);
    });

    [Fact]
    public void TurnOffFirstIsOfferedWhenTheStateBlocksDeleteAndDoesNotChainIt() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("busy", VmState.Running), Vm("idle"));
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        Assert.False(gui.Vms.OfferTurnOffFirst);
        gui.Select("idle");
        Assert.False(gui.Vms.OfferTurnOffFirst);

        var busy = gui.Select("busy");
        Assert.True(gui.Vms.OfferTurnOffFirst);
        gui.Prompts.Answer = _ => true;
        await gui.Vms.TurnOffFirst.RunAsync();
        Assert.Equal("Turn off virtual machine", Assert.Single(gui.Prompts.Confirmations).Title);
        Assert.Equal(VmState.Off, busy.State);
        Assert.False(gui.Vms.OfferTurnOffFirst);
        Assert.True(gui.Vms.Delete.IsEnabled);
        Assert.Equal(2, broker.Backend.ListVms().Count);
    });

    [Fact]
    public void TurnOffFirstIsNotOfferedToACallerWhoCannotDelete() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("busy", VmState.Running));
        broker.Start("\"read\",\"operate\"");
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        gui.Select("busy");
        Assert.False(gui.Vms.OfferTurnOffFirst);
    });

    [Fact]
    public void AHeldRequestShowsTheApprovalIdAndIsNotRetried() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("web"));
        broker.Start(approval: "\"vm_power\"");
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        gui.Select("web");

        await gui.Vms.Start.RunAsync();

        var entry = Assert.Single(gui.Main.Activity.Entries);
        Assert.Equal("Waiting for an operator (APPROVAL_REQUIRED)", entry.Result);
        Assert.Contains("approval id", entry.Message);
        Assert.Equal(VmState.Off, broker.Backend.ListVms().Single().State);
    });

    [Fact]
    public void StoppingReleasesTheSubscription() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("web"));
        broker.Start();

        // The cap is two per account: more rounds than that only work if each stop gives its slot back.
        for (var round = 0; round < 5; round++)
        {
            await using var gui = new Gui(broker);
            await gui.ConnectAsync();
            await UiThread.Until(() => gui.Vms.Status == "Live.", "a free subscription slot");
        }
    });

    [Fact]
    public void ReconnectPressedTwiceLeavesOneSubscription() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("web"));
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();

        await Task.WhenAll(gui.Main.Reconnect.RunAsync(), gui.Main.Reconnect.RunAsync());
        await UiThread.Until(() => gui.Vms.Status == "Live.", "the new connection");

        // The cap is two per account, so a second slot is free only if one loop holds one subscription.
        using var other = new BrokerClient(new BrokerClientOptions(broker.Pipe));
        await UiThread.Until(() =>
        {
            try
            {
                other.SubscribeAsync().GetAwaiter().GetResult();
                return true;
            }
            catch (BrokerException ex) when (ex.Code == ErrorCode.PolicyDenied)
            {
                return false;
            }
        }, "the second slot");
    });

    [Fact]
    public void ABrokerThatIsNotThereIsReportedAndFoundLater() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("web"));
        await using var gui = new Gui(broker);
        gui.Main.Start();
        await UiThread.Until(() => gui.Main.State == ConnectionState.BrokerNotRunning, "no broker");
        Assert.False(gui.Vms.Refresh.IsEnabled);

        broker.Start();
        await UiThread.Until(() => gui.Main.State == ConnectionState.Connected && gui.Vms.Rows.Count == 1, "the broker");
        gui.Select("web");
        Assert.True(gui.Vms.Start.IsEnabled);

        await broker.StopAsync();
        await UiThread.Until(() => gui.Main.State == ConnectionState.BrokerNotRunning, "the lost broker");
        Assert.False(gui.Vms.Start.IsEnabled);
        Assert.Equal("", gui.Main.PolicySummary);
    });
}
