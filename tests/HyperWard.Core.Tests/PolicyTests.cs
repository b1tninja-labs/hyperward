using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public class PolicyTests
{
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    [Fact]
    public void ReadOnly_AllowsReadAndNothingElse()
    {
        var policy = Policy.ReadOnly;
        Assert.True(policy.Allows(Tier.Read, null));
        foreach (var tier in new[] { Tier.Operate, Tier.Provision, Tier.GuestExec, Tier.Destructive })
        {
            Assert.False(policy.Allows(tier, A));
            var ex = Assert.Throws<HyperWardException>(() => policy.Require(tier, A, "do_thing"));
            Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
            Assert.Contains("do_thing", ex.Message);
            Assert.Contains(TierNames.ToName(tier), ex.Message);
        }
    }

    [Theory]
    [InlineData("guest-exec", Tier.GuestExec)]
    [InlineData("guest_exec", Tier.GuestExec)]
    [InlineData("GuestExec", Tier.GuestExec)]
    [InlineData("READ", Tier.Read)]
    [InlineData(" destructive ", Tier.Destructive)]
    public void TierNames_ParseVariants(string text, Tier expected)
    {
        Assert.True(TierNames.TryParse(text.Trim(), out var tier));
        Assert.Equal(expected, tier);
        Assert.True(TierNames.TryParse(TierNames.ToName(expected), out var roundTrip));
        Assert.Equal(expected, roundTrip);
    }

    [Fact]
    public void Parse_IsExactWhenGiven_AndReadOnlyWhenEmpty()
    {
        Assert.Equal([Tier.Read], Policy.Parse(null, null).Granted);
        Assert.Equal([Tier.Read], Policy.Parse("  ", null).Granted);
        Assert.Equal([Tier.Read, Tier.GuestExec], Policy.Parse("read, guest-exec", null).Granted.Order());

        // No magic: guest-exec alone does not bring read with it.
        var onlyExec = Policy.Parse("guest-exec", null);
        Assert.False(onlyExec.Allows(Tier.Read, null));
    }

    [Fact]
    public void Parse_RejectsUnknownTiersAndBadVmIds()
    {
        var tier = Assert.Throws<HyperWardException>(() => Policy.Parse("read,guest-exex", null));
        Assert.Equal(ErrorCode.InvalidArgument, tier.Code);
        Assert.Contains("guest-exex", tier.Message);

        var vm = Assert.Throws<HyperWardException>(() => Policy.Parse("read", "not-a-guid"));
        Assert.Equal(ErrorCode.InvalidArgument, vm.Code);
        Assert.Contains("HYPERWARD_POLICY_VMS", vm.Message);
    }

    [Fact]
    public void VmScope_LimitsEveryTierAboveRead()
    {
        var policy = Policy.Parse("read,operate,guest-exec", A.ToString());
        Assert.True(policy.Allows(Tier.GuestExec, A));
        Assert.True(policy.Allows(Tier.Operate, A));
        Assert.False(policy.Allows(Tier.GuestExec, B));
        Assert.True(policy.Allows(Tier.Read, B)); // Read is inventory; it is never scoped.
        Assert.True(policy.Allows(Tier.Read, null));

        var ex = Assert.Throws<HyperWardException>(() => policy.Require(Tier.GuestExec, B, "guest_open"));
        Assert.Contains(B.ToString(), ex.Message);
    }

    [Fact]
    public void VmScope_RefusesOperationsThatNameNoVm()
    {
        // Creating a VM has no existing id to check, so a scoped policy can't show it is inside scope.
        Assert.False(Policy.Parse("read,provision", A.ToString()).Allows(Tier.Provision, null));
        Assert.True(Policy.Parse("read,provision", null).Allows(Tier.Provision, null));
    }

    [Fact]
    public void Narrow_NeverWidens()
    {
        var policy = Policy.ReadOnly.Narrow([Tier.Read, Tier.GuestExec], null);
        Assert.Equal([Tier.Read], policy.Granted);

        var granted = Policy.Parse("read,operate,guest-exec", null);
        Assert.Equal([Tier.Read], granted.Narrow([Tier.Read], null).Granted);
        Assert.Equal([Tier.Operate], granted.Narrow([Tier.Operate, Tier.Destructive], null).Granted);
        Assert.Equal(granted.Granted.Order(), granted.Narrow(null, null).Granted.Order());
    }

    [Fact]
    public void Narrow_VmScope_SetsThenIntersects()
    {
        var any = Policy.Parse("read,guest-exec", null);
        var scoped = any.Narrow(null, [A, B]);
        Assert.Equal(2, scoped.VmScope!.Count);

        var narrower = scoped.Narrow(null, [A, Guid.NewGuid()]);
        Assert.Equal([A], narrower.VmScope!);

        Assert.Empty(narrower.Narrow(null, []).VmScope!);
        Assert.False(narrower.Narrow(null, []).Allows(Tier.GuestExec, A));
    }

    [Fact]
    public void Policy_IsImmutable()
    {
        var policy = Policy.Parse("read", null);
        var narrowed = policy.Narrow([], null);
        Assert.True(policy.Allows(Tier.Read, null));
        Assert.False(narrowed.Allows(Tier.Read, null));
    }
}
