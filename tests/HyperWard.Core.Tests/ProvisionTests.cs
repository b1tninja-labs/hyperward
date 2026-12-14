using System.Text.Json;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public class ProvisionTests
{
    private static readonly PolicyLimits Limits = PolicyLimits.Default;

    private static CreateVmRequest Req(string name = "vm", int generation = 2, long memory = 1024, int processors = 1, bool? secureBoot = null, string? template = null, bool? tpm = null) =>
        new(name, generation, memory, processors, secureBoot, template, tpm);

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    [Fact]
    public void AValidRequestPasses()
    {
        ProvisionRules.ValidateCreate(Req(), Limits);
        ProvisionRules.ValidateCreate(Req(generation: 2, secureBoot: true, template: "microsoft-uefi-ca"), Limits);
        ProvisionRules.ValidateCreate(Req(generation: 1), Limits);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("tab\there")]
    [InlineData("line\nbreak")]
    public void BadNamesAreInvalid(string name) =>
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateCreate(Req(name), Limits)));

    [Fact]
    public void ANameOver100CharactersIsInvalidAndExactly100Passes()
    {
        ProvisionRules.ValidateCreate(Req(new string('a', 100)), Limits);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateCreate(Req(new string('a', 101)), Limits)));
    }

    [Fact]
    public void ShapeErrorsAreInvalidArgument()
    {
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateCreate(Req(generation: 3), Limits)));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateCreate(Req(generation: 1, secureBoot: true), Limits)));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateCreate(Req(generation: 1, template: "microsoft-windows"), Limits)));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateCreate(Req(template: "made-up"), Limits)));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateCreate(Req(memory: 0), Limits)));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateCreate(Req(processors: 0), Limits)));
    }

    [Fact]
    public void ATpmRequestIsAPolicyDenialUnlessAllowTpmIsSet()
    {
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ProvisionRules.ValidateCreate(Req(tpm: true), Limits)));
        ProvisionRules.ValidateCreate(Req(tpm: false), Limits);
        ProvisionRules.ValidateCreate(Req(tpm: true), Limits with { AllowTpm = true });
    }

    [Fact]
    public void LimitsAreAPolicyDenialNotAnInvalidArgument()
    {
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ProvisionRules.ValidateCreate(Req(memory: Limits.MemoryMb + 1), Limits)));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ProvisionRules.ValidateCreate(Req(processors: Limits.Processors + 1), Limits)));
        ProvisionRules.ValidateCreate(Req(memory: Limits.MemoryMb, processors: Limits.Processors), Limits);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ProvisionRules.RequireRoomForAnotherVm(Limits.Vms, Limits)));
        ProvisionRules.RequireRoomForAnotherVm(Limits.Vms - 1, Limits);
    }

    [Fact]
    public void LimitsParseOverrideTheDefaultsAndFailClosed()
    {
        var parsed = PolicyLimits.Parse("memory_mb=16384, processors=8");
        Assert.Equal(new PolicyLimits(16384, 8, Limits.Vms), parsed);
        Assert.Equal(Limits, PolicyLimits.Parse(null));
        Assert.Equal(Limits, PolicyLimits.Parse("  "));
        foreach (var bad in new[] { "memory_mb", "memory_mb=0", "memory_mb=-1", "memory_mb=x", "ram=4", "vms=1;bogus=2" })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => PolicyLimits.Parse(bad)));
        }
    }

    [Fact]
    public void NarrowingKeepsTheLimitsAndParseCarriesThem()
    {
        var policy = Policy.Parse("read,provision", null, "vms=3");
        Assert.Equal(3, policy.Limits.Vms);
        Assert.Equal(3, policy.Narrow([Tier.Read], null).Limits.Vms);
        Assert.Equal(Limits, Policy.ReadOnly.Limits);
    }

    [Fact]
    public void CreatingNeedsProvisionAndAVmScopeRefusesIt()
    {
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Policy.ReadOnly.Require(Tier.Provision, null, "create_vm")));
        var scoped = new Policy([Tier.Read, Tier.Provision], [Guid.NewGuid()]);
        var ex = Assert.Throws<HyperWardException>(() => scoped.Require(Tier.Provision, null, "create_vm"));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("names none", ex.Message);
        new Policy([Tier.Provision]).Require(Tier.Provision, null, "create_vm");
    }

    [Fact]
    public void TheRequestJsonRefusesUnknownFieldsAndTakesSnakeCase()
    {
        var ok = JsonSerializer.Deserialize("""{"name":"x","memory_mb":512,"processor_count":3,"secure_boot":false}""", HyperWardJsonContext.Default.CreateVmRequest)!;
        Assert.Equal(new CreateVmRequest("x", 2, 512, 3, false), ok);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"name":"x","secureboot":true}""", HyperWardJsonContext.Default.CreateVmRequest));
        // A missing name is not a JSON error (the record's parameter is left null), so the rules are what refuse it.
        var nameless = JsonSerializer.Deserialize("""{"memory_mb":512}""", HyperWardJsonContext.Default.CreateVmRequest)!;
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateCreate(nameless, Limits)));
    }

    [Fact]
    public void TheInMemoryBackendCreatesAVmAndReadsItsSettingsBack()
    {
        var backend = new InMemoryBackend([]);
        var created = backend.CreateVm(Req("new-vm", memory: 4096, processors: 2, secureBoot: false));
        Assert.Contains(backend.ListVms(), v => v.Id == created.Id && v.Name == "new-vm" && v.State == VmState.Off);
        var settings = backend.GetVmSettings(created.Id);
        Assert.Equal((2, 4096L, 2, false), (settings.Generation, settings.MemoryMb, settings.ProcessorCount, settings.SecureBoot));
        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(() => backend.CreateVm(Req("new-vm"))));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => backend.GetVmSettings(Guid.NewGuid())));
        var gen1 = backend.GetVmSettings(backend.CreateVm(Req("old-vm", generation: 1)).Id);
        Assert.Null(gen1.SecureBoot);
    }
}
