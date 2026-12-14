using System.Text.Json;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public sealed class ConfigTests
{
    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private static (InMemoryBackend Backend, Guid Vm) Host(VmState state = VmState.Off, int generation = 2)
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("cfg", generation));
        if (state != VmState.Off)
        {
            backend.SetPower(vm.Id, PowerAction.Start);
        }

        return (backend, vm.Id);
    }

    private static Policy Provision(string? vms = null, string? limits = null) => Policy.Parse("read,provision", vms, limits);

    [Fact]
    public void AllowedFieldsChangeAndAreReadBack()
    {
        var (backend, vm) = Host();
        var after = ConfigOperations.ModifyVm(
            Provision(), backend, vm, new VmPatch(4096, 3, false, "microsoft-uefi-ca", "hvsocket"));
        Assert.Equal(4096, after.MemoryMb);
        Assert.Equal(3, after.ProcessorCount);
        Assert.False(after.SecureBoot);
        Assert.Equal("microsoft-uefi-ca", after.SecureBootTemplate);
        Assert.Equal("hvsocket", after.EnhancedSessionTransport);
        Assert.Equal(after, backend.GetVmSettings(vm));
    }

    [Fact]
    public void OnlyTheNamedFieldsChange()
    {
        var (backend, vm) = Host();
        var before = backend.GetVmSettings(vm);
        var after = ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Processors: 1));
        Assert.Equal(before with { ProcessorCount = 1 }, after);
    }

    [Fact]
    public void ABadPatchIsRefusedBeforeTheBackendRuns()
    {
        var (backend, vm) = Host();
        var policy = Provision();
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch())));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(MemoryMb: 8))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(Processors: 0))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(SecureBootTemplate: "bogus"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(EnhancedSessionTransport: "rdp"))));
        Assert.Equal(2048, backend.GetVmSettings(vm).MemoryMb);
    }

    [Fact]
    public void ThePolicyCapsApplyToChanges()
    {
        var (backend, vm) = Host();
        var policy = Provision(limits: "memory_mb=4096,processors=2");
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(MemoryMb: 4097))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(Processors: 3))));
        Assert.Equal(4096, ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(MemoryMb: 4096)).MemoryMb);
    }

    [Fact]
    public void TheTierAndVmScopeAreCheckedOnTheVm()
    {
        var (backend, vm) = Host();
        var other = backend.CreateVm(new CreateVmRequest("other"));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.ModifyVm(Policy.ReadOnly, backend, vm, new VmPatch(Processors: 1))));
        var scoped = Provision(vms: vm.ToString());
        ConfigOperations.ModifyVm(scoped, backend, vm, new VmPatch(Processors: 1));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.ModifyVm(scoped, backend, other.Id, new VmPatch(Processors: 1))));
    }

    [Fact]
    public void MemoryProcessorsAndSecureBootNeedAnOffVmButTheTransportDoesNot()
    {
        var (backend, vm) = Host(VmState.Running);
        var policy = Provision();
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(MemoryMb: 1024))));
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(SecureBoot: false))));
        Assert.Equal("hvsocket", ConfigOperations.ModifyVm(policy, backend, vm, new VmPatch(EnhancedSessionTransport: "hvsocket")).EnhancedSessionTransport);
    }

    [Fact]
    public void SecureBootIsAGenerationTwoSetting()
    {
        var (backend, vm) = Host(generation: 1);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(SecureBoot: true))));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, Guid.NewGuid(), new VmPatch(Processors: 1))));
    }

    [Fact]
    public void AChangeTheHostDidNotApplyIsAFailureNotASuccess()
    {
        var (backend, vm) = Host();
        var lying = new Lying(backend);
        var ex = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), lying, vm, new VmPatch(MemoryMb: 4096)));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("memory_mb", ex.Message);
    }

    [Fact]
    public void TheHostSettingIsReadAndFlippedUnderTheRightTiers()
    {
        var (backend, vm) = Host();
        Assert.False(ConfigOperations.GetHost(Policy.ReadOnly, backend).EnhancedSessionMode);
        Assert.True(ConfigOperations.SetHost(Provision(), backend, new HostPatch(true)).EnhancedSessionMode);
        Assert.True(ConfigOperations.GetHost(Policy.ReadOnly, backend).EnhancedSessionMode);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.SetHost(Policy.ReadOnly, backend, new HostPatch(false))));

        // A host-wide change names no VM, so a VM scope refuses it.
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.SetHost(Provision(vms: vm.ToString()), backend, new HostPatch(false))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.SetHost(Provision(), backend, new HostPatch())));
        Assert.True(backend.GetHostSettings().EnhancedSessionMode);
    }

    [Fact]
    public void ThePatchIsAnAllowListSoDangerousFieldsAreRefused()
    {
        foreach (var field in new[] { "allow_full_scsi_command_set", "debug_port", "bios_guid", "automatic_startup_action", "console_mode" })
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize($$"""{"{{field}}":true}""", HyperWardJsonContext.Default.VmPatch));
        }

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"default_vm_path":"C:\\x"}""", HyperWardJsonContext.Default.HostPatch));
        var ok = JsonSerializer.Deserialize("""{"memory_mb":512,"enhanced_session_transport":"vmbus"}""", HyperWardJsonContext.Default.VmPatch)!;
        Assert.Equal(512, ok.MemoryMb);
    }

    // A backend that reports success without changing anything.
    private sealed class Lying(InMemoryBackend inner) : IHyperVBackend
    {
        public VmSettings ModifyVm(Guid vmId, VmPatch patch) => inner.GetVmSettings(vmId);

        public IReadOnlyList<VmInfo> ListVms() => inner.ListVms();
        public void SetPower(Guid vmId, PowerAction action) => inner.SetPower(vmId, action);
        public IReadOnlyList<CheckpointInfo> ListCheckpoints(Guid vmId) => inner.ListCheckpoints(vmId);
        public CheckpointInfo CreateCheckpoint(Guid vmId, string? name) => inner.CreateCheckpoint(vmId, name);
        public void ApplyCheckpoint(Guid vmId, Guid checkpointId) => inner.ApplyCheckpoint(vmId, checkpointId);
        public void DeleteCheckpoint(Guid vmId, Guid checkpointId) => inner.DeleteCheckpoint(vmId, checkpointId);
        public VmInfo CreateVm(CreateVmRequest request) => inner.CreateVm(request);
        public VmSettings GetVmSettings(Guid vmId) => inner.GetVmSettings(vmId);
        public void DeleteVm(Guid vmId) => inner.DeleteVm(vmId);
        public HostSettings GetHostSettings() => inner.GetHostSettings();
        public HostSettings SetHostSettings(HostPatch patch) => inner.SetHostSettings(patch);
        public DiskInfo CreateVhd(CreateVhdRequest request) => inner.CreateVhd(request);
        public IReadOnlyList<DiskInfo> ListDisks(Guid vmId) => inner.ListDisks(vmId);
        public DiskInfo AttachDisk(Guid vmId, AttachDiskRequest request) => inner.AttachDisk(vmId, request);
        public void DetachDisk(Guid vmId, string diskId) => inner.DetachDisk(vmId, diskId);
        public IReadOnlyList<DvdDriveInfo> ListDvdDrives(Guid vmId) => inner.ListDvdDrives(vmId);
        public DvdDriveInfo AddDvdDrive(Guid vmId, AddDvdDriveRequest request) => inner.AddDvdDrive(vmId, request);
        public DvdDriveInfo InsertDvd(Guid vmId, string driveId, string isoPath) => inner.InsertDvd(vmId, driveId, isoPath);
        public DvdDriveInfo EjectDvd(Guid vmId, string driveId) => inner.EjectDvd(vmId, driveId);
        public void RemoveDvdDrive(Guid vmId, string driveId) => inner.RemoveDvdDrive(vmId, driveId);
        public ExportInfo ExportVm(Guid vmId, ExportRequest request) => inner.ExportVm(vmId, request);
        public ImportPlan PlanImport(ImportRequest request) => inner.PlanImport(request);
        public VmInfo RealizeImport(string planId) => inner.RealizeImport(planId);
        public void DiscardImport(string planId) => inner.DiscardImport(planId);
        public IReadOnlyList<SwitchInfo> ListSwitches() => inner.ListSwitches();
        public SwitchInfo CreateSwitch(CreateSwitchRequest request) => inner.CreateSwitch(request);
        public void DeleteSwitch(Guid switchId) => inner.DeleteSwitch(switchId);
        public IReadOnlyList<NicInfo> ListNics(Guid vmId) => inner.ListNics(vmId);
        public GuestInfoRaw GetGuestInfo(Guid vmId) => inner.GetGuestInfo(vmId);

        public void CopyFileToGuest(Guid vmId, GuestCopyRequest request) => inner.CopyFileToGuest(vmId, request);

        public ThumbnailRaw GetThumbnail(Guid vmId, int width, int height) => inner.GetThumbnail(vmId, width, height);
        public NicInfo AddNic(Guid vmId, AddNicRequest request) => inner.AddNic(vmId, request);
        public void ConnectNic(Guid vmId, string nicId, Guid? switchId) => inner.ConnectNic(vmId, nicId, switchId);
        public void RemoveNic(Guid vmId, string nicId) => inner.RemoveNic(vmId, nicId);
        public ScreenResolution GetScreenResolution(Guid vmId) => inner.GetScreenResolution(vmId);
        public void TypeText(Guid vmId, string text) => inner.TypeText(vmId, text);
        public void PressKeys(Guid vmId, IReadOnlyList<int> keyCodes) => inner.PressKeys(vmId, keyCodes);
        public void PressCtrlAltDel(Guid vmId) => inner.PressCtrlAltDel(vmId);
        public void TypeScancodes(Guid vmId, byte[] scancodes) => inner.TypeScancodes(vmId, scancodes);
        public void MoveMouse(Guid vmId, int x, int y) => inner.MoveMouse(vmId, x, y);
        public void ClickMouse(Guid vmId, int button) => inner.ClickMouse(vmId, button);
        public void ScrollMouse(Guid vmId, int delta) => inner.ScrollMouse(vmId, delta);
    }
}
