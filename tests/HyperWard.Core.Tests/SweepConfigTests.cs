using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>An <see cref="IHyperVBackend"/> that forwards everything to an in-memory one; a test overrides the one call it needs to change.</summary>
public class ForwardingBackend(InMemoryBackend inner) : IHyperVBackend
{
    public InMemoryBackend Inner { get; } = inner;

    public virtual IReadOnlyList<VmInfo> ListVms() => Inner.ListVms();
    public virtual void SetPower(Guid vmId, PowerAction action) => Inner.SetPower(vmId, action);
    public virtual IReadOnlyList<CheckpointInfo> ListCheckpoints(Guid vmId) => Inner.ListCheckpoints(vmId);
    public virtual CheckpointInfo CreateCheckpoint(Guid vmId, string? name) => Inner.CreateCheckpoint(vmId, name);
    public virtual void ApplyCheckpoint(Guid vmId, Guid checkpointId) => Inner.ApplyCheckpoint(vmId, checkpointId);
    public virtual void DeleteCheckpoint(Guid vmId, Guid checkpointId) => Inner.DeleteCheckpoint(vmId, checkpointId);
    public virtual VmInfo CreateVm(CreateVmRequest request) => Inner.CreateVm(request);
    public virtual VmSettings GetVmSettings(Guid vmId) => Inner.GetVmSettings(vmId);
    public virtual VmSettings ModifyVm(Guid vmId, VmPatch patch) => Inner.ModifyVm(vmId, patch);
    public virtual void DeleteVm(Guid vmId) => Inner.DeleteVm(vmId);
    public virtual HostSettings GetHostSettings() => Inner.GetHostSettings();
    public virtual HostSettings SetHostSettings(HostPatch patch) => Inner.SetHostSettings(patch);
    public virtual DiskInfo CreateVhd(CreateVhdRequest request) => Inner.CreateVhd(request);
    public virtual IReadOnlyList<DiskInfo> ListDisks(Guid vmId) => Inner.ListDisks(vmId);
    public virtual DiskInfo AttachDisk(Guid vmId, AttachDiskRequest request) => Inner.AttachDisk(vmId, request);
    public virtual void DetachDisk(Guid vmId, string diskId) => Inner.DetachDisk(vmId, diskId);
    public virtual IReadOnlyList<DvdDriveInfo> ListDvdDrives(Guid vmId) => Inner.ListDvdDrives(vmId);
    public virtual DvdDriveInfo AddDvdDrive(Guid vmId, AddDvdDriveRequest request) => Inner.AddDvdDrive(vmId, request);
    public virtual DvdDriveInfo InsertDvd(Guid vmId, string driveId, string isoPath) => Inner.InsertDvd(vmId, driveId, isoPath);
    public virtual DvdDriveInfo EjectDvd(Guid vmId, string driveId) => Inner.EjectDvd(vmId, driveId);
    public virtual void RemoveDvdDrive(Guid vmId, string driveId) => Inner.RemoveDvdDrive(vmId, driveId);
    public virtual ExportInfo ExportVm(Guid vmId, ExportRequest request) => Inner.ExportVm(vmId, request);
    public virtual ImportPlan PlanImport(ImportRequest request) => Inner.PlanImport(request);
    public virtual VmInfo RealizeImport(string planId) => Inner.RealizeImport(planId);
    public virtual void DiscardImport(string planId) => Inner.DiscardImport(planId);
    public virtual IReadOnlyList<SwitchInfo> ListSwitches() => Inner.ListSwitches();
    public virtual SwitchInfo CreateSwitch(CreateSwitchRequest request) => Inner.CreateSwitch(request);
    public virtual void DeleteSwitch(Guid switchId) => Inner.DeleteSwitch(switchId);
    public virtual IReadOnlyList<NicInfo> ListNics(Guid vmId) => Inner.ListNics(vmId);
    public virtual GuestInfoRaw GetGuestInfo(Guid vmId) => Inner.GetGuestInfo(vmId);

    public virtual void CopyFileToGuest(Guid vmId, GuestCopyRequest request) => Inner.CopyFileToGuest(vmId, request);

    public virtual ThumbnailRaw GetThumbnail(Guid vmId, int width, int height) => Inner.GetThumbnail(vmId, width, height);
    public virtual NicInfo AddNic(Guid vmId, AddNicRequest request) => Inner.AddNic(vmId, request);
    public virtual void ConnectNic(Guid vmId, string nicId, Guid? switchId) => Inner.ConnectNic(vmId, nicId, switchId);
    public virtual void RemoveNic(Guid vmId, string nicId) => Inner.RemoveNic(vmId, nicId);
    public virtual ScreenResolution GetScreenResolution(Guid vmId) => Inner.GetScreenResolution(vmId);
    public virtual void TypeText(Guid vmId, string text) => Inner.TypeText(vmId, text);
    public virtual void PressKeys(Guid vmId, IReadOnlyList<int> keyCodes) => Inner.PressKeys(vmId, keyCodes);
    public virtual void PressCtrlAltDel(Guid vmId) => Inner.PressCtrlAltDel(vmId);
    public virtual void TypeScancodes(Guid vmId, byte[] scancodes) => Inner.TypeScancodes(vmId, scancodes);
    public virtual void MoveMouse(Guid vmId, int x, int y) => Inner.MoveMouse(vmId, x, y);
    public virtual void ClickMouse(Guid vmId, int button) => Inner.ClickMouse(vmId, button);
    public virtual void ScrollMouse(Guid vmId, int delta) => Inner.ScrollMouse(vmId, delta);
}

/// <summary>Tests added by the mutation sweep (docs/mutation-sweep.md) for <see cref="ConfigOperations"/>, <see cref="NetworkOperations"/> and the rules in <see cref="ProvisionRules"/>.</summary>
public sealed class SweepConfigTests
{
    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private static readonly Policy Destructive = Policy.Parse("read,operate,provision,destructive", null);

    private static Policy Provision(string? limits = null) => Policy.Parse("read,provision", null, limits);

    private static (InMemoryBackend Backend, Guid Vm) Host(VmState state = VmState.Off)
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("cfg"));
        if (state != VmState.Off)
        {
            backend.SetPower(vm.Id, PowerAction.Start);
            if (state == VmState.Paused)
            {
                backend.SetPower(vm.Id, PowerAction.Pause);
            }
        }

        return (backend, vm.Id);
    }

    // ---- DeleteVm -------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(VmState.Running)]
    [InlineData(VmState.Paused)]
    public void TheCoreRefusesToDeleteABusyVmItselfWithoutRelyingOnTheBackend(VmState state)
    {
        var (backend, vm) = Host(state);
        var ex = Assert.Throws<HyperWardException>(() => ConfigOperations.DeleteVm(Destructive, backend, vm, "cfg"));
        Assert.Equal(ErrorCode.InvalidState, ex.Code);
        Assert.Contains("Turn it off first", ex.Message);
    }

    [Fact]
    public void TheNameIsCheckedBeforeTheStateAndTheTierBeforeTheLookupAndTheConfirmationBeforeTheLookupToo()
    {
        var (backend, vm) = Host(VmState.Running);
        // Wrong name on a running VM: the name is what is reported.
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.DeleteVm(Destructive, backend, vm, "wrong")));
        // No destructive tier and a VM that does not exist: the policy is what is reported, so nothing is learnt about the VM.
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.DeleteVm(Policy.Parse("read,provision", null), backend, Guid.NewGuid(), "x")));
        // A missing confirmation on a VM that does not exist: the confirmation is what is reported.
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.DeleteVm(Destructive, backend, Guid.NewGuid(), null)));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => ConfigOperations.DeleteVm(Destructive, backend, Guid.NewGuid(), "x")));
    }

    // ---- ModifyVm read-back ---------------------------------------------------------------------------------------------

    private sealed class Reporting(InMemoryBackend inner, Func<VmSettings, VmSettings> alter) : ForwardingBackend(inner)
    {
        public override VmSettings ModifyVm(Guid vmId, VmPatch patch) => alter(base.ModifyVm(vmId, patch));
    }

    [Theory]
    [InlineData("memory_mb", 4096, 8192)]
    [InlineData("memory_mb", 4096, 2048)]
    [InlineData("processors", 2, 3)]
    [InlineData("processors", 3, 2)]
    public void ANumberTheHostReportsDifferentlyInEitherDirectionIsAFailure(string field, int asked, int reported)
    {
        var (backend, vm) = Host();
        var lying = new Reporting(backend, s => field == "memory_mb" ? s with { MemoryMb = reported } : s with { ProcessorCount = reported });
        var patch = field == "memory_mb" ? new VmPatch(MemoryMb: asked) : new VmPatch(Processors: asked);
        var ex = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), lying, vm, patch));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains(field, ex.Message);
    }

    [Fact]
    public void ASecureBootOrTransportTheHostDidNotApplyIsAFailureAndEachMissIsListed()
    {
        var (backend, vm) = Host();
        var lyingBoot = new Reporting(backend, s => s with { SecureBoot = !s.SecureBoot });
        var boot = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), lyingBoot, vm, new VmPatch(SecureBoot: false)));
        Assert.Contains("secure_boot", boot.Message);

        var lyingTransport = new Reporting(backend, s => s with { EnhancedSessionTransport = "vmbus" });
        var transport = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), lyingTransport, vm, new VmPatch(EnhancedSessionTransport: "hvsocket")));
        Assert.Contains("enhanced_session_transport", transport.Message);

        var lyingTwo = new Reporting(backend, s => s with { MemoryMb = 1, ProcessorCount = 1 });
        var two = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), lyingTwo, vm, new VmPatch(MemoryMb: 4096, Processors: 3)));
        Assert.Contains("memory_mb", two.Message);
        Assert.Contains("processors", two.Message);
    }

    [Fact]
    public void OneMissIsEnoughToFail()
    {
        var (backend, vm) = Host();
        var lying = new Reporting(backend, s => s with { ProcessorCount = 1 });
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => ConfigOperations.ModifyVm(Provision(), lying, vm, new VmPatch(MemoryMb: 4096, Processors: 3))));
    }

    private sealed class HostNotChanged(InMemoryBackend inner) : ForwardingBackend(inner)
    {
        public override HostSettings SetHostSettings(HostPatch patch) => GetHostSettings();
    }

    [Fact]
    public void AHostSettingTheHostDidNotApplyIsAFailure()
    {
        var (backend, _) = Host();
        var ex = Assert.Throws<HyperWardException>(() => ConfigOperations.SetHost(Provision(), new HostNotChanged(backend), new HostPatch(true)));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("enhanced_session_mode", ex.Message);
    }

    [Fact]
    public void GetHostNeedsTheReadTier()
    {
        var (backend, _) = Host();
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.GetHost(Policy.Parse("provision", null), backend)));
    }

    // ---- Validate -------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(31, false)]
    [InlineData(32, true)]
    [InlineData(33, true)]
    public void AMemoryChangeNeedsAtLeastThirtyTwoMegabytes(long memory, bool allowed)
    {
        var (backend, vm) = Host();
        if (allowed)
        {
            Assert.Equal(memory, ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(MemoryMb: memory)).MemoryMb);
        }
        else
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(MemoryMb: memory))));
        }
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void AProcessorChangeMayEqualTheCapAndNotExceedIt(int processors, bool allowed)
    {
        var (backend, vm) = Host();
        var policy = Provision("processors=4");
        if (allowed)
        {
            Assert.Equal(processors, ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(Processors: processors)).ProcessorCount);
        }
        else
        {
            Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(Processors: processors))));
        }
    }

    [Fact]
    public void ATemplateOnlyOrATransportOnlyOrASecureBootOnlyPatchIsAChange()
    {
        var (backend, vm) = Host();
        ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(SecureBootTemplate: "microsoft-uefi-ca"));
        ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(EnhancedSessionTransport: "hvsocket"));
        ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(SecureBoot: false));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch())));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(SecureBootTemplate: "nonsense"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(EnhancedSessionTransport: "carrier-pigeon"))));
    }

    // ---- the VM cap under parallel creation, through a slow count ---------------------------------------------------------

    private sealed class SlowCount(InMemoryBackend inner) : ForwardingBackend(inner)
    {
        public override IReadOnlyList<VmInfo> ListVms()
        {
            var vms = base.ListVms();
            Thread.Sleep(40);
            return vms;
        }
    }

    [Fact]
    public void ParallelCreationsCannotExceedTheVmCapEvenWhenCountingIsSlow()
    {
        var backend = new SlowCount(new InMemoryBackend([]));
        var policy = Policy.Parse("read,provision", null, "vms=3");
        var results = Enumerable.Range(0, 12).AsParallel().WithDegreeOfParallelism(12).Select(i =>
        {
            try
            {
                ConfigOperations.CreateVm(policy, backend, new CreateVmRequest($"vm{i}"));
                return true;
            }
            catch (HyperWardException e) when (e.Code == ErrorCode.PolicyDenied)
            {
                return false;
            }
        }).ToList();
        Assert.Equal(3, results.Count(r => r));
        Assert.Equal(3, backend.Inner.ListVms().Count);
    }

    // ---- network --------------------------------------------------------------------------------------------------------

    [Fact]
    public void ASwitchTypeIsAcceptedInAnyCaseAndStoredLowerCase()
    {
        var (backend, _) = Host();
        var made = NetworkOperations.CreateSwitch(Provision(), backend, new CreateSwitchRequest("sw", "PRIVATE"));
        Assert.Equal("private", made.Type);
    }

    // ---- ProvisionRules -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(31, false)]
    [InlineData(32, true)]
    [InlineData(33, true)]
    public void ANewVmNeedsAtLeastThirtyTwoMegabytes(long memory, bool allowed)
    {
        var request = new CreateVmRequest("m" + memory, MemoryMb: memory);
        if (allowed)
        {
            ProvisionRules.ValidateCreate(request, PolicyLimits.Default);
        }
        else
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateCreate(request, PolicyLimits.Default)));
        }
    }

    [Theory]
    [InlineData("ide", 0, true)]
    [InlineData("ide", 1, true)]
    [InlineData("ide", 2, false)]
    [InlineData("scsi", 63, true)]
    [InlineData("scsi", 64, false)]
    [InlineData(null, 63, true)]
    [InlineData(null, 64, false)]
    [InlineData("scsi", -1, false)]
    public void ControllerSlotsRunFromZeroToTheirLastSlot(string? controller, int location, bool allowed)
    {
        var request = new AttachDiskRequest(@"C:\x.vhdx", Controller: controller, Location: location);
        if (allowed)
        {
            ProvisionRules.ValidateAttach(request);
        }
        else
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateAttach(request)));
        }
    }

    [Fact]
    public void ABlankSwitchSettingIsThePrivateOnlyDefault()
    {
        foreach (var blank in new string?[] { null, "", "  ", "\t" })
        {
            Assert.Equal(["private"], SwitchPolicy.Parse(blank).AllowedTypes);
        }
    }

    [Fact]
    public void ADefaultVmCapIsTwentyOfFourProcessorsAndEightGibAndADiskCapIsOneTwentyEight()
    {
        var limits = PolicyLimits.Default;
        Assert.Equal((8192L, 4, 20, 128L, false), (limits.MemoryMb, limits.Processors, limits.Vms, limits.DiskGb, limits.AllowFixedDisks));
    }

    [Fact]
    public void LimitKeysAreCaseInsensitiveAndZeroOrNegativeValuesAreRefused()
    {
        Assert.Equal(1024, PolicyLimits.Parse("MEMORY_MB=1024").MemoryMb);
        Assert.Equal(1, PolicyLimits.Parse("vms=1").Vms);
        Assert.True(PolicyLimits.Parse("Disk_GB=5").AllowFixedDisks);
        foreach (var bad in new[] { "vms=0", "vms=-1", "vms=x", "colour=3", "vms" })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => PolicyLimits.Parse(bad)));
        }
    }
}
