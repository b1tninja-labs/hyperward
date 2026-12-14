using System.Reflection;
using HyperWard.Core;
using HyperWard.Wmi;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// The virtual TPM and the named secure boot template: the checks every backend gets from <see cref="ConfigOperations"/>, and the
/// parts of the real backend that need no Hyper-V (the template id pins, and the refusals made before any WMI call). The WMI
/// sequence itself has never run on a host.
/// </summary>
public sealed class TpmAndTemplateTests
{
    private const string Windows = "1734c6e8-0000-0000-0000-000000000001";
    private const string UefiCa = "272e7447-0000-0000-0000-000000000002";

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private static Policy Provision(string? limits = "allow_tpm=1") => Policy.Parse("read,provision", null, limits);

    private static (InMemoryBackend Backend, Guid Vm) Host(int generation = 2, VmState state = VmState.Off)
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("tpm-host", generation));
        if (state != VmState.Off)
        {
            backend.SetPower(vm.Id, PowerAction.Start);
        }

        return (backend, vm.Id);
    }

    // ---- The policy flag ----

    [Fact]
    public void TheFlagIsOffByDefaultAndOnlyAllowTpmOneTurnsItOn()
    {
        Assert.False(PolicyLimits.Default.AllowTpm);
        Assert.False(PolicyLimits.Parse("memory_mb=1024").AllowTpm);
        Assert.True(PolicyLimits.Parse("allow_tpm=1").AllowTpm);
        Assert.True(PolicyLimits.Parse("allow_tpm=1,vms=3").AllowTpm);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => PolicyLimits.Parse("allow_tpm=2")));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => PolicyLimits.Parse("allow_tpm=0")));
    }

    // ---- Create ----

    [Fact]
    public void CreatingWithATpmIsDeniedWithoutTheFlagAndNothingIsCreated()
    {
        var backend = new InMemoryBackend([]);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.CreateVm(Provision(null), backend, new CreateVmRequest("t", Tpm: true))));
        Assert.Empty(backend.ListVms());
    }

    [Fact]
    public void CreatingAGenerationOneVmWithATpmIsRefusedEvenWithTheFlag()
    {
        var backend = new InMemoryBackend([]);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.CreateVm(Provision(), backend, new CreateVmRequest("t", 1, Tpm: true))));
        Assert.Empty(backend.ListVms());
    }

    [Fact]
    public void CreatingWithATpmUnderTheFlagYieldsAnEnabledTpm()
    {
        var backend = new InMemoryBackend([]);
        var vm = ConfigOperations.CreateVm(Provision(), backend, new CreateVmRequest("t", Tpm: true, SecureBootTemplate: "microsoft-uefi-ca"));
        var settings = backend.GetVmSettings(vm.Id);
        Assert.True(settings.Tpm);
        Assert.Equal("microsoft-uefi-ca", settings.SecureBootTemplate);
    }

    [Fact]
    public void AVmCreatedWithoutATpmReportsNoneAndAGenerationOneVmReportsNull()
    {
        var backend = new InMemoryBackend([]);
        var two = ConfigOperations.CreateVm(Provision(), backend, new CreateVmRequest("two"));
        var one = ConfigOperations.CreateVm(Provision(), backend, new CreateVmRequest("one", 1));
        Assert.False(backend.GetVmSettings(two.Id).Tpm);
        Assert.Null(backend.GetVmSettings(one.Id).Tpm);
    }

    // ---- Modify ----

    [Fact]
    public void ModifyEnablesATpmUnderTheFlagAndReadsItBack()
    {
        var (backend, vm) = Host();
        var after = ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Tpm: true));
        Assert.True(after.Tpm);
        Assert.Equal(after, backend.GetVmSettings(vm));
    }

    [Fact]
    public void ModifyDeniesATpmWithoutTheFlag()
    {
        var (backend, vm) = Host();
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.ModifyVm(Provision(null), backend, vm, new VmPatch(Tpm: true))));
        Assert.False(backend.GetVmSettings(vm).Tpm);
    }

    [Fact]
    public void ModifyNeedsTheProvisionTierOnTheVmBeforeAnythingElse()
    {
        var (backend, vm) = Host();
        var readOnly = Policy.Parse("read", null, "allow_tpm=1");
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.ModifyVm(readOnly, backend, vm, new VmPatch(Tpm: true))));
        var otherVm = Policy.Parse("read,provision", Guid.NewGuid().ToString(), "allow_tpm=1");
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.ModifyVm(otherVm, backend, vm, new VmPatch(Tpm: true))));
    }

    [Fact]
    public void ModifyRefusesAGenerationOneVmAndARunningVm()
    {
        var (gen1, vm1) = Host(generation: 1);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), gen1, vm1, new VmPatch(Tpm: true))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), gen1, vm1, new VmPatch(SecureBootTemplate: "microsoft-windows"))));

        var (running, vm2) = Host(state: VmState.Running);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.ModifyVm(Provision(), running, vm2, new VmPatch(Tpm: true))));
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.ModifyVm(Provision(), running, vm2, new VmPatch(SecureBootTemplate: "microsoft-windows"))));
        Assert.False(running.GetVmSettings(vm2).Tpm);
    }

    [Fact]
    public void ATpmIsNeverTurnedOffThroughAPatch()
    {
        var (backend, vm) = Host();
        ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Tpm: true));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Tpm: false))));
        Assert.True(backend.GetVmSettings(vm).Tpm);
    }

    [Fact]
    public void ATpmOnlyPatchIsAPatchAndOtherFieldsLeaveItAlone()
    {
        var (backend, vm) = Host();
        ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Tpm: true));
        var after = ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Processors: 1));
        Assert.True(after.Tpm);
    }

    // ---- Read-back: a host that says yes and does nothing ----

    private class Forgetful : DispatchProxy
    {
        public IHyperVBackend Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(Inner, args);
            return result switch
            {
                VmSettings s => s with { Tpm = false, SecureBootTemplate = "microsoft-windows" },
                _ => result,
            };
        }
    }

    [Fact]
    public void AModifyTheHostDidNotApplyIsABackendFailureNotSuccess()
    {
        var (inner, vm) = Host();
        var proxy = DispatchProxy.Create<IHyperVBackend, Forgetful>();
        ((Forgetful)(object)proxy).Inner = inner;
        var tpm = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), proxy, vm, new VmPatch(Tpm: true)));
        Assert.Equal(ErrorCode.BackendFailure, tpm.Code);
        Assert.Contains("tpm", tpm.Message);
        var template = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), proxy, vm, new VmPatch(SecureBootTemplate: "microsoft-uefi-ca")));
        Assert.Equal(ErrorCode.BackendFailure, template.Code);
        Assert.Contains("secure_boot_template", template.Message);
    }

    [Fact]
    public void ACreateTheHostDidNotApplyIsABackendFailureNamingTheVm()
    {
        var proxy = DispatchProxy.Create<IHyperVBackend, Forgetful>();
        ((Forgetful)(object)proxy).Inner = new InMemoryBackend([]);
        var ex = Assert.Throws<HyperWardException>(() => ConfigOperations.CreateVm(Provision(), proxy, new CreateVmRequest("t", Tpm: true)));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("get_vm_settings", ex.Message);
    }

    // ---- The template id pins ----

    [Fact]
    public void PinsParseWordEqualsGuidAndNothingIsPinnedByDefault()
    {
        var map = new SecureBootTemplateMap($"microsoft-windows={Windows}; microsoft-uefi-ca = {UefiCa}");
        Assert.Equal(Guid.Parse(Windows), map.IdOf("microsoft-windows"));
        Assert.Equal("microsoft-uefi-ca", map.WordOf(UefiCa));
        Assert.Equal("microsoft-windows", map.WordOf(Windows.ToUpperInvariant()));
        Assert.Null(map.WordOf(Guid.NewGuid().ToString()));
        Assert.Null(map.WordOf(null));
        Assert.Null(map.WordOf("not a guid"));

        var none = new SecureBootTemplateMap(null);
        var refusal = Assert.Throws<HyperWardException>(() => none.IdOf("microsoft-windows"));
        Assert.Equal(ErrorCode.NotImplemented, refusal.Code);
        Assert.Contains(SecureBootTemplateMap.EnvironmentVariable, refusal.Message);
    }

    [Theory]
    [InlineData("made-up=1734c6e8-0000-0000-0000-000000000001")]
    [InlineData("microsoft-windows=nope")]
    [InlineData("microsoft-windows=00000000-0000-0000-0000-000000000000")]
    [InlineData("microsoft-windows")]
    [InlineData("microsoft-windows=1734c6e8-0000-0000-0000-000000000001;microsoft-windows=272e7447-0000-0000-0000-000000000002")]
    public void AMalformedPinIsRefusedOnUseButDoesNotBreakReading(string text)
    {
        var map = new SecureBootTemplateMap(text);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => SecureBootTemplateMap.Parse(text)));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => map.IdOf("microsoft-windows")));
        Assert.Null(map.WordOf(Windows));
    }

    // ---- The real backend, up to its first WMI call ----

    private sealed class RecordingProvisioner : IKeyProtectorProvisioner
    {
        public List<Guid> Calls { get; } = [];

        public void EnsureLocalKeyProtector(Guid vmId) => Calls.Add(vmId);
    }

    [Fact]
    public void TheRealBackendRefusesAnUnpinnedTemplateBeforeTouchingTheHost()
    {
        var provisioner = new RecordingProvisioner();
        var backend = new WmiBackend(provisioner, new SecureBootTemplateMap(null));
        Assert.Equal(ErrorCode.NotImplemented, CodeOf(() => backend.CreateVm(new CreateVmRequest("t", SecureBootTemplate: "microsoft-windows"))));
        Assert.Equal(ErrorCode.NotImplemented, CodeOf(() => backend.ModifyVm(Guid.NewGuid(), new VmPatch(SecureBootTemplate: "microsoft-uefi-ca"))));
        Assert.Empty(provisioner.Calls);
    }

        [Fact]
    public void TheKeyProtectorCommandNamesTheVmBecauseTheCmdletHasNoVmIdParameter()
    {
        // The host's Hyper-V module (2.0.0.0, read 2026-12-06) has no -VMId on Set-VMKeyProtector, so a command that passes one
        // fails at parameter binding and makes no protector. This pins -VMName, and that nothing else is on the command line.
        var command = TpmKeyProtector.KeyProtectorCommand("lab-vm-1");
        Assert.Contains("-VMName 'lab-vm-1'", command, StringComparison.Ordinal);
        Assert.DoesNotContain("-VMId", command, StringComparison.Ordinal);
        Assert.Contains("-NewLocalKeyProtector", command, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", command, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a'b")]
    [InlineData("a\"b")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    public void ANameThatCannotBePutOnACommandLineIsRefusedRatherThanEscaped(string name) =>
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => TpmKeyProtector.KeyProtectorCommand(name)));

    [Fact]
    public void KeyProtectorLengthIsOnlyReportedForANonEmptyByteArray()
    {
        Assert.Null(TpmKeyProtector.LengthOf(null));
        Assert.Null(TpmKeyProtector.LengthOf(Array.Empty<byte>()));
        Assert.Null(TpmKeyProtector.LengthOf("not bytes"));
        Assert.Null(TpmKeyProtector.LengthOf(new ushort[] { 1, 2 }));
        Assert.Equal(3, TpmKeyProtector.LengthOf(new byte[] { 1, 2, 3 }));
    }

    [Fact]
    public void AKeyProtectorTheHostAlreadyHasIsKeptAndOnlyAMissingOneIsCreated()
    {
        var created = 0;
        Assert.False(TpmKeyProtector.EnsureExists(() => 12, () => created++));
        Assert.Equal(0, created);
        Assert.True(TpmKeyProtector.EnsureExists(() => null, () => created++));
        Assert.True(TpmKeyProtector.EnsureExists(() => 0, () => created++));
        Assert.Equal(2, created);
    }

    [Fact]
    public void ACreationFailureIsNotSwallowedByTheExistenceCheck()
    {
        var ex = Assert.Throws<HyperWardException>(() => TpmKeyProtector.EnsureExists(
            () => null, () => throw new HyperWardException(ErrorCode.BackendFailure, "cmdlet failed")));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
    }

    [Fact]
    public void TheRealBackendNeverTurnsATpmOff()
    {
        var provisioner = new RecordingProvisioner();
        var backend = new WmiBackend(provisioner, new SecureBootTemplateMap(null));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => backend.ModifyVm(Guid.NewGuid(), new VmPatch(Tpm: false))));
        Assert.Empty(provisioner.Calls);
    }
}
