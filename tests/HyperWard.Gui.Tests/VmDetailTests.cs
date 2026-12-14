using HyperWard.Core;
using HyperWard.Gui.ViewModels;
using Xunit;
using static HyperWard.Gui.Tests.TestBroker;

namespace HyperWard.Gui.Tests;

/// <summary>Screen 3.3 against an in-process broker on a real pipe with the in-memory backend.</summary>
public sealed class VmDetailTests
{
    private static VmDetailViewModel Detail(Gui gui) => gui.Main.Screens.OfType<VmDetailViewModel>().Single();

    /// <summary>Connects, selects the VM and shows the screen.</summary>
    private static async Task<VmDetailViewModel> OpenAsync(Gui gui, string vm)
    {
        await gui.ConnectAsync();
        var detail = Detail(gui);
        gui.Select(vm);
        detail.IsShown = true;
        await detail.RefreshAsync();
        return detail;
    }

    [Fact]
    public void SettingsAndTheCheckpointTreeAreShownForTheSelectedVm() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web, Vm("db"));
        var first = broker.Backend.CreateCheckpoint(web.Id, "first");
        broker.Backend.CreateCheckpoint(web.Id, "second\u202e");
        broker.Start();
        await using var gui = new Gui(broker);
        var detail = await OpenAsync(gui, "web");

        Assert.True(detail.IsBuilt);
        Assert.Contains("Generation: 2", detail.Settings);
        var root = Assert.Single(detail.Checkpoints);
        Assert.Equal(first.Id, root.Id);
        var child = Assert.Single(root.Children);
        Assert.Equal(@"second\u202e", child.Name);
        Assert.StartsWith(@"second\u202e, created 1970-01-01", child.AccessibleName);

        Assert.Equal("Select a checkpoint.", detail.Apply.Reason);
        detail.SelectedCheckpoint = child;
        Assert.True(detail.Apply.IsEnabled);
        Assert.Equal("The name cannot be shown or typed. Delete it with another tool.", detail.Delete.Reason);

        gui.Select("db");
        await UiThread.Until(() => detail.Status == "No checkpoints.", "the other VM");
        Assert.Empty(detail.Checkpoints);
        Assert.Null(detail.SelectedCheckpoint);
    });

    [Fact]
    public void NothingIsReadUntilTheScreenIsShownAndNoVmMeansNoActions() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        broker.Backend.CreateCheckpoint(web.Id, "first");
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        var detail = Detail(gui);
        Assert.Equal("Select a virtual machine.", detail.Create.Reason);

        gui.Select("web");
        Assert.Empty(detail.Checkpoints);
        detail.IsShown = true;
        await UiThread.Until(() => detail.Checkpoints.Count == 1 && detail.Settings.Count > 0, "the reads");
    });

    [Fact]
    public void CreateSendsTheNameAndRefusesABadOne() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        broker.Start();
        await using var gui = new Gui(broker);
        var detail = await OpenAsync(gui, "web");

        foreach (var bad in new[] { new string('a', 101), "a\nb", " padded", "x\u202e" })
        {
            detail.NewName = bad;
            Assert.False(detail.Create.IsEnabled);
            Assert.Equal(detail.NameError, detail.Create.Reason);
        }

        detail.NewName = "before update";
        await detail.Create.RunAsync();

        Assert.Equal("before update", Assert.Single(broker.Backend.ListCheckpoints(web.Id)).Name);
        Assert.Equal("before update", Assert.Single(detail.Checkpoints).Name);
        Assert.Equal("", detail.NewName);
        Assert.Empty(gui.Prompts.Confirmations);
        var entry = Assert.Single(gui.Main.Activity.Entries);
        Assert.Equal(("create_checkpoint", "web", "Done"), (entry.Operation, entry.Target, entry.Result));

        // No name is no name: the host chooses one.
        await detail.Create.RunAsync();
        Assert.Equal(2, broker.Backend.ListCheckpoints(web.Id).Count);
    });

    [Fact]
    public void AStalePictureCreatesNothingBecauseOfExpectState() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        broker.Start();
        await using var gui = new Gui(broker);
        var detail = await OpenAsync(gui, "web");

        // No await between the change and the click, so the GUI still believes the VM is off.
        broker.Backend.SetPower(web.Id, PowerAction.Start);
        await detail.Create.RunAsync();

        Assert.Empty(broker.Backend.ListCheckpoints(web.Id));
        var entry = gui.Main.Activity.Entries.Single(e => e.Operation == "create_checkpoint");
        Assert.Equal(ErrorCode.InvalidState, entry.Code);
        Assert.Contains("expect_state was Off", entry.Message);
    });

    [Fact]
    public void ApplyAsksOnceAndCancelSendsNothing() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        broker.Backend.CreateCheckpoint(web.Id, "off");
        broker.Backend.SetPower(web.Id, PowerAction.Start);
        broker.Start();
        await using var gui = new Gui(broker);
        var detail = await OpenAsync(gui, "web");
        detail.SelectedCheckpoint = detail.Checkpoints.Single();

        await detail.Apply.RunAsync();
        Assert.Equal(VmState.Running, broker.Backend.ListVms().Single().State);
        var ask = Assert.Single(gui.Prompts.Confirmations);
        Assert.Equal(("Apply checkpoint", "Apply", false), (ask.Title, ask.ActionLabel, ask.NeedsText));
        Assert.Contains("The VM is turned off first and the running state is lost.", ask.Body);

        gui.Prompts.Answer = _ => true;
        await detail.Apply.RunAsync();
        Assert.Equal(VmState.Off, broker.Backend.ListVms().Single().State);
        Assert.Equal(VmState.Off, gui.Vms.Selected!.State);
        Assert.Equal("Done", gui.Main.Activity.Entries[0].Result);
    });

    [Fact]
    public void DeleteNeedsTheCheckpointNameTypedAndReparentsTheTree() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        broker.Backend.CreateCheckpoint(web.Id, "First (x)");
        var second = broker.Backend.CreateCheckpoint(web.Id, "second");
        broker.Start();
        await using var gui = new Gui(broker);
        var detail = await OpenAsync(gui, "web");
        detail.SelectedCheckpoint = detail.Checkpoints.Single();

        gui.Prompts.Answer = ask =>
        {
            ask.TypedText = "first (x)";
            Assert.False(ask.CanConfirm);
            return true;
        };
        await detail.Delete.RunAsync();
        Assert.Equal(2, broker.Backend.ListCheckpoints(web.Id).Count);

        gui.Prompts.Answer = ask =>
        {
            Assert.Contains("Changes merge into the next checkpoint.", ask.Body);
            ask.TypedText = "First (x)";
            return ask.CanConfirm;
        };
        await detail.Delete.RunAsync();

        Assert.Equal(second.Id, Assert.Single(broker.Backend.ListCheckpoints(web.Id)).Id);
        Assert.Equal(second.Id, Assert.Single(detail.Checkpoints).Id);
        Assert.Null(detail.SelectedCheckpoint);
    });

    [Fact]
    public void ACheckpointThatWentAwayStopsTheActionBeforeTheDialog() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        var only = broker.Backend.CreateCheckpoint(web.Id, "only");
        broker.Start();
        await using var gui = new Gui(broker);
        var detail = await OpenAsync(gui, "web");
        detail.SelectedCheckpoint = detail.Checkpoints.Single();
        gui.Prompts.Answer = _ => true;

        broker.Backend.DeleteCheckpoint(web.Id, only.Id);
        await detail.Apply.RunAsync();

        Assert.Empty(gui.Prompts.Confirmations);
        Assert.Equal("The checkpoint no longer exists.", Assert.Single(gui.Prompts.Notices));
        Assert.Equal("Not sent", gui.Main.Activity.Entries[0].Result);
        Assert.Empty(detail.Checkpoints);
    });

    [Fact]
    public void EnablementFollowsTiersAndScope() => UiThread.Run(async () =>
    {
        var mine = Vm("mine");
        var other = Vm("other");
        await using var broker = new TestBroker(mine, other);
        broker.Backend.CreateCheckpoint(other.Id, "theirs");
        broker.Start("\"read\",\"operate\"", scope: mine.Id);
        await using var gui = new Gui(broker);
        var detail = await OpenAsync(gui, "other");

        // Reads are never limited by a scope; changes are.
        detail.SelectedCheckpoint = detail.Checkpoints.Single();
        Assert.Equal("This VM is not in your scope.", detail.Create.Reason);
        Assert.Equal("This VM is not in your scope.", detail.Apply.Reason);
        Assert.Equal("Needs tier destructive.", detail.Delete.Reason);
        Assert.Contains(gui.Vms.Start, detail.PowerActions);

        gui.Select("mine");
        Assert.True(detail.Create.IsEnabled);
    });

    [Fact]
    public void AHeldRequestShowsTheApprovalIdAndKeepsTheName() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        broker.Start(approval: "\"create_checkpoint\"");
        await using var gui = new Gui(broker);
        var detail = await OpenAsync(gui, "web");
        detail.NewName = "held";

        await detail.Create.RunAsync();

        var entry = Assert.Single(gui.Main.Activity.Entries);
        Assert.Equal("Waiting for an operator (APPROVAL_REQUIRED)", entry.Result);
        Assert.Contains("approval id", entry.Message);
        Assert.Equal("held", detail.NewName);
        Assert.Empty(broker.Backend.ListCheckpoints(web.Id));
    });
}
