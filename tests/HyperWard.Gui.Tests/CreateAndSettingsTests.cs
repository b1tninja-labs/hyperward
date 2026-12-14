using HyperWard.Core;
using HyperWard.Gui.ViewModels;
using Xunit;
using static HyperWard.Gui.Tests.TestBroker;

namespace HyperWard.Gui.Tests;

/// <summary>Screens 3.4 and 3.5 against an in-process broker on a real pipe with the in-memory backend.</summary>
public sealed class CreateAndSettingsTests
{
    private static CreateVmViewModel Create(Gui gui) => gui.Main.Screens.OfType<CreateVmViewModel>().Single();

    private static VmSettingsViewModel Settings(Gui gui) => gui.Main.Screens.OfType<VmSettingsViewModel>().Single();

    private static async Task<VmSettingsViewModel> Open(Gui gui, string vm)
    {
        gui.Select(vm);
        var settings = Settings(gui);
        settings.Activate();
        await settings.Loading;
        return settings;
    }

    [Fact]
    public void CreateSendsTheFormOnceAndSelectsTheNewVm() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker();
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        var create = Create(gui);
        Assert.Equal("Enter a name.", create.Create.Reason);

        create.Name = "web";
        create.MemoryMb = "4096";
        create.SecureBoot = "Off";
        await create.Create.RunAsync();

        var vm = Assert.Single(broker.Backend.ListVms());
        var made = broker.Backend.GetVmSettings(vm.Id);
        Assert.Equal((2, 4096L, 2, false), (made.Generation, made.MemoryMb, made.ProcessorCount, made.SecureBoot));
        Assert.Equal(vm.Id, gui.Vms.Selected?.Id);
        Assert.StartsWith("Created web (", create.Message);
        Assert.Equal("", create.Name);
        Assert.Empty(gui.Prompts.Confirmations);
        Assert.Empty(gui.Prompts.Notices); // a verified operation: no notice
        Assert.Equal("Done", gui.Main.Activity.Entries.Single(e => e.Operation == "create_vm").Result);

        // A taken name is a form error with the broker's code.
        create.Name = "web";
        await create.Create.RunAsync();
        Assert.Contains("ALREADY_EXISTS", create.Message);
        Assert.Equal("web", create.Name);
    });

    [Fact]
    public void CreateIsCheckedAgainstTheCapsBeforeAnythingIsSent() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker([.. Enumerable.Range(0, 19).Select(i => Vm("vm" + i))]);
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        var create = Create(gui);
        create.Name = "web";
        Assert.True(create.Create.IsEnabled);

        create.MemoryMb = "8193";
        Assert.Contains("over the limit of 8192 MB", create.Error);
        Assert.False(create.Create.IsEnabled);
        create.MemoryMb = "lots";
        Assert.Equal("Memory is a whole number of megabytes.", create.Error);
        create.MemoryMb = "1024";
        create.Processors = "5";
        Assert.Contains("over the limit of 4", create.Error);
        create.Processors = "1";
        create.Name = "web\u202e";
        Assert.Contains("no control or invisible formatting", create.Error);
        create.Name = "web";

        create.Generation = 1;
        create.SecureBoot = "On";
        Assert.Equal("Secure boot is a generation 2 setting.", create.SecureBootGate.Reason);
        Assert.True(create.Create.IsEnabled);

        broker.Backend.CreateVm(new CreateVmRequest("twentieth"));
        await UiThread.Until(() => !create.Create.IsEnabled, "the VM cap");
        Assert.Contains("the limit is 20", create.Create.Reason);
        Assert.Empty(gui.Main.Activity.Entries);
    });

    [Fact]
    public void CreateAndTheHostToggleAreNotOfferedUnderAScope() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        broker.Start(scope: web.Id);
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();

        Assert.Equal("Not offered to an account with a VM scope.", Create(gui).Create.Reason);
        Assert.False(Create(gui).FormGate.IsEnabled);
        var settings = await Open(gui, "web");
        Assert.False(settings.IsHostToggleVisible);
        Assert.True(settings.TransportGate.IsEnabled);
    });

    [Fact]
    public void OnlyChangedFieldsAreSentAndTheReturnedSettingsAreShown() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker();
        var vm = broker.Backend.CreateVm(new CreateVmRequest("web"));
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        var settings = await Open(gui, "web");

        Assert.Equal(("2048", "2", true, "vmbus", "ipv4"), (settings.MemoryMb, settings.Processors, settings.SecureBoot, settings.Transport, settings.NetworkBootProtocol));
        Assert.Equal("Not available on this host for a generation 2 VM.", settings.BootOrderGate.Reason);
        Assert.Equal("Nothing has been changed.", settings.Apply.Reason);

        // Someone else changes the processors: an unchanged field is not sent back over that.
        broker.Backend.ModifyVm(vm.Id, new VmPatch(Processors: 3));
        settings.MemoryMb = "4096";
        await settings.Apply.RunAsync();

        var now = broker.Backend.GetVmSettings(vm.Id);
        Assert.Equal((4096L, 3), (now.MemoryMb, now.ProcessorCount));
        Assert.Equal(("4096", "3"), (settings.MemoryMb, settings.Processors));
        Assert.Empty(gui.Prompts.Confirmations);
        Assert.Equal("Nothing has been changed.", settings.Apply.Reason);

        // The broker's cap is the broker's to enforce; its message is shown and the form is kept.
        settings.MemoryMb = "9000";
        await settings.Apply.RunAsync();
        Assert.Contains("POLICY_DENIED", settings.Message);
        Assert.Equal("9000", settings.MemoryMb);
    });

    [Fact]
    public void AGeneration1BootOrderIsMergedByTheBroker() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker();
        broker.Backend.CreateVm(new CreateVmRequest("old", Generation: 1));
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        var settings = await Open(gui, "old");

        Assert.Equal("floppy, cd, ide, pxe", settings.BootOrder);
        Assert.Equal("Secure boot is a generation 2 setting.", settings.SecureBootGate.Reason);
        Assert.False(settings.NetworkBootGate.IsEnabled);
        settings.BootOrder = "pxe";
        await settings.Apply.RunAsync();
        Assert.Equal("pxe, floppy, cd, ide", settings.BootOrder);
    });

    [Fact]
    public void OffOnlyFieldsFollowTheStateAndAStalePictureChangesNothing() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker();
        var vm = broker.Backend.CreateVm(new CreateVmRequest("web"));
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        var settings = await Open(gui, "web");
        settings.Transport = "hvsocket";
        gui.Prompts.Answer = _ => true;

        // No await between the change and the click, so only the re-read can notice.
        broker.Backend.SetPower(vm.Id, PowerAction.Start);
        await settings.Apply.RunAsync();
        Assert.Empty(gui.Prompts.Confirmations);
        Assert.Equal("vmbus", broker.Backend.GetVmSettings(vm.Id).EnhancedSessionTransport);

        Assert.Equal("The VM must be off.", settings.MemoryGate.Reason);
        Assert.True(settings.TransportGate.IsEnabled);

        // A level 0 change on a stale picture is refused by expect_state.
        broker.Backend.SetPower(vm.Id, PowerAction.TurnOff);
        await gui.Vms.RefreshAsync();
        Assert.True(settings.MemoryGate.IsEnabled);
        settings.Transport = "vmbus";
        settings.MemoryMb = "4096";
        broker.Backend.SetPower(vm.Id, PowerAction.Start);
        await settings.Apply.RunAsync();
        var entry = gui.Main.Activity.Entries[0];
        Assert.Equal(ErrorCode.InvalidState, entry.Code);
        Assert.Contains("expect_state was Off", entry.Message);
        Assert.Equal(2048, broker.Backend.GetVmSettings(vm.Id).MemoryMb);
    });

    [Fact]
    public void ATransportChangeAndTheHostSettingAskFirst() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker();
        var vm = broker.Backend.CreateVm(new CreateVmRequest("web"));
        broker.Start();
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        var settings = await Open(gui, "web");

        settings.Transport = "hvsocket";
        await settings.Apply.RunAsync();
        Assert.Equal("vmbus", broker.Backend.GetVmSettings(vm.Id).EnhancedSessionTransport);

        Assert.True(settings.AllowEnhancedSession.IsEnabled);
        Assert.False(settings.ForbidEnhancedSession.IsEnabled);
        await settings.AllowEnhancedSession.RunAsync();
        Assert.False(broker.Backend.GetHostSettings().EnhancedSessionMode);

        gui.Prompts.Answer = _ => true;
        await settings.Apply.RunAsync();
        await settings.AllowEnhancedSession.RunAsync();

        Assert.Equal("hvsocket", broker.Backend.GetVmSettings(vm.Id).EnhancedSessionTransport);
        Assert.True(broker.Backend.GetHostSettings().EnhancedSessionMode);
        Assert.Equal("Enhanced session mode on the host: allowed.", settings.HostMode);
        Assert.Equal(4, gui.Prompts.Confirmations.Count);
        Assert.Contains("every VM on the host", gui.Prompts.Confirmations[^1].Body);
    });

    [Fact]
    public void WithoutProvisionTheSettingsAreReadOnlyAndNamesAreCleaned() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("evil\u202egnp.exe"));
        broker.Start("\"read\"");
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        var settings = await Open(gui, "evil\u202egnp.exe");

        Assert.StartsWith(@"evil\u202egnp.exe (", settings.Heading);
        Assert.Equal("Needs tier provision.", settings.MemoryGate.Reason);
        Assert.Equal("Needs tier provision.", settings.Apply.Reason);
        Assert.Equal("Needs tier provision.", settings.AllowEnhancedSession.Reason);
        Assert.Equal("Needs tier provision.", Create(gui).Create.Reason);
    });
}
