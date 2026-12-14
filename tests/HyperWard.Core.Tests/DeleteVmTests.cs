using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public sealed class DeleteVmTests
{
    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private static readonly Policy Destructive = Policy.Parse("read,operate,provision,destructive", null);

    private static (InMemoryBackend Backend, Guid Vm) Host(VmState state = VmState.Off)
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("scratch"));
        if (state != VmState.Off)
        {
            backend.SetPower(vm.Id, PowerAction.Start);
            if (state == VmState.Saved)
            {
                backend.SetPower(vm.Id, PowerAction.Save);
            }
            else if (state == VmState.Paused)
            {
                backend.SetPower(vm.Id, PowerAction.Pause);
            }
        }

        return (backend, vm.Id);
    }

    [Fact]
    public void AnOffOrSavedVmIsDeletedWithItsAdaptersAndCheckpoints()
    {
        var (backend, vm) = Host();
        backend.AddNic(vm, new AddNicRequest());
        backend.CreateCheckpoint(vm, "c");
        ConfigOperations.DeleteVm(Destructive, backend, vm, "scratch");
        Assert.Empty(backend.ListVms());
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => backend.GetVmSettings(vm)));

        var (saved, savedVm) = Host(VmState.Saved);
        ConfigOperations.DeleteVm(Destructive, saved, savedVm, "scratch");
        Assert.Empty(saved.ListVms());
    }

    [Fact]
    public void ARunningOrPausedVmIsRefusedAndStays()
    {
        foreach (var state in new[] { VmState.Running, VmState.Paused })
        {
            var (backend, vm) = Host(state);
            Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.DeleteVm(Destructive, backend, vm, "scratch")));
            Assert.Single(backend.ListVms());
        }
    }

    [Fact]
    public void TheConfirmationNameMustMatchExactly()
    {
        var (backend, vm) = Host();
        foreach (var wrong in new string?[] { null, "", "Scratch", "scratch ", "other" })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.DeleteVm(Destructive, backend, vm, wrong)));
        }

        Assert.Single(backend.ListVms());
    }

    [Fact]
    public void TheDestructiveTierAndVmScopeAreCheckedBeforeAnythingElse()
    {
        var (backend, vm) = Host();
        var other = backend.CreateVm(new CreateVmRequest("other"));
        var provisionOnly = Policy.Parse("read,operate,provision", null);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.DeleteVm(provisionOnly, backend, vm, "scratch")));
        var scoped = Policy.Parse("read,destructive", vm.ToString());
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.DeleteVm(scoped, backend, other.Id, "other")));
        Assert.Equal(2, backend.ListVms().Count);
        ConfigOperations.DeleteVm(scoped, backend, vm, "scratch");
        Assert.Single(backend.ListVms());
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => ConfigOperations.DeleteVm(Destructive, backend, Guid.NewGuid(), "x")));
    }
}
