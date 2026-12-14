using HyperWard.Core;
using HyperWard.Wmi;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// The opt-in HYPERWARD_TPM_KEY_PROTECTOR=wmi route, through fakes of the two host interfaces. The real calls have never run on a
/// host, and the real HGS client (HgsWmiClient) is covered only by HgsWmiTests, which stops short of the provider (see docs/provision-design.md).
/// </summary>
public sealed class TpmWmiRouteTests
{
    private static readonly byte[] Secret = [0x11, 0x22, 0x33, 0x44];

    private sealed class FakeHgs : IHgsClient
    {
        public bool Exists;
        public byte[]? Blob = [0x11, 0x22, 0x33, 0x44];
        public bool ThrowOnCreate;
        public bool ThrowOnNew;
        public List<string> Calls { get; } = [];
        public byte[]? Issued;

        public bool GuardianExists(string name)
        {
            Calls.Add("exists:" + name);
            return Exists;
        }

        public void CreateGuardian(string name)
        {
            Calls.Add("create:" + name);
            if (ThrowOnCreate)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, "guardian refused");
            }
        }

        public byte[] NewKeyProtector(string guardianName)
        {
            Calls.Add("new:" + guardianName);
            if (ThrowOnNew)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, "protector refused");
            }

            Issued = Blob;
            return Blob!;
        }
    }

    private sealed class FakeHost : ITpmSecurityHost
    {
        public int? Length;
        public bool? Enabled = false;
        public bool ThrowOnSet;
        public bool ThrowOnEnable;
        public bool ThrowOnDisable;
        public bool EnableDoesNotStick;
        public bool SetDoesNotStick;
        public byte[]? SeenBlob;
        public List<string> Calls { get; } = [];

        public int? KeyProtectorLength()
        {
            Calls.Add("length");
            return Length;
        }

        public void SetKeyProtector(byte[] keyProtector)
        {
            Calls.Add("setkp");
            SeenBlob = keyProtector.ToArray();
            if (ThrowOnSet)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, "set refused");
            }

            if (!SetDoesNotStick)
            {
                Length = keyProtector.Length;
            }
        }

        public void SetTpmEnabled(bool enabled)
        {
            Calls.Add("tpm:" + enabled);
            if (enabled && ThrowOnEnable)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, "enable refused");
            }

            if (!enabled && ThrowOnDisable)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, "disable refused");
            }

            if (!(enabled && EnableDoesNotStick))
            {
                Enabled = enabled;
            }
        }

        public bool? ReadTpmEnabled()
        {
            Calls.Add("read");
            return Enabled;
        }
    }

    private static HyperWardException Fails(FakeHgs hgs, FakeHost host) =>
        Assert.Throws<HyperWardException>(() => TpmLogic.EnableTpm(hgs, host));

    // ---- The switch ----

    [Theory]
    [InlineData(null, TpmKeyProtectorMode.PowerShell)]
    [InlineData("", TpmKeyProtectorMode.PowerShell)]
    [InlineData("  ", TpmKeyProtectorMode.PowerShell)]
    [InlineData("powershell", TpmKeyProtectorMode.PowerShell)]
    [InlineData("PowerShell", TpmKeyProtectorMode.PowerShell)]
    [InlineData("wmi", TpmKeyProtectorMode.Wmi)]
    [InlineData(" WMI ", TpmKeyProtectorMode.Wmi)]
    public void TheSwitchDefaultsToPowerShellAndOnlyWmiOptsIn(string? text, TpmKeyProtectorMode expected) =>
        Assert.Equal(expected, TpmLogic.ParseMode(text));

    [Theory]
    [InlineData("1")]
    [InlineData("hgs")]
    [InlineData("wmi;powershell")]
    public void AnyOtherSwitchValueIsRefused(string text) =>
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => TpmLogic.ParseMode(text)).Code);

    // ---- Return codes ----

    [Fact]
    public void OnlyReturnValueZeroIsSuccess()
    {
        TpmLogic.RequireSuccess(0u, "x");
        TpmLogic.RequireSuccess(0, "x");
        TpmLogic.RequireSuccess((ushort)0, "x");
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(4096u)]
    [InlineData(32768u)]
    public void AnyOtherReturnValueFailsAndNamesIt(uint code)
    {
        var ex = Assert.Throws<HyperWardException>(() => TpmLogic.RequireSuccess(code, "set key protector"));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains(code.ToString(), ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not a number")]
    [InlineData(-1)]
    public void AMissingOrUnusableReturnValueFails(object? value) =>
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => TpmLogic.RequireSuccess(value, "x")).Code);

    // ---- The sequence ----

    [Fact]
    public void WithNoGuardianItMakesTheGuardianThenTheProtectorAppliesItEnablesAndReadsBack()
    {
        var hgs = new FakeHgs();
        var host = new FakeHost();

        TpmLogic.EnableTpm(hgs, host);

        Assert.Equal(["exists:UntrustedGuardian", "create:UntrustedGuardian", "new:UntrustedGuardian"], hgs.Calls);
        Assert.Equal(["length", "setkp", "tpm:True", "read", "length"], host.Calls);
        Assert.Equal(Secret, host.SeenBlob);
        Assert.True(host.Enabled);
    }

    [Fact]
    public void AnExistingGuardianIsReusedNotRecreated()
    {
        var hgs = new FakeHgs { Exists = true };
        TpmLogic.EnableTpm(hgs, new FakeHost());
        Assert.Equal(["exists:UntrustedGuardian", "new:UntrustedGuardian"], hgs.Calls);
    }

    [Fact]
    public void AKeyProtectorTheVmAlreadyHasIsKeptAndTheHgsIsNotAsked()
    {
        var hgs = new FakeHgs();
        var host = new FakeHost { Length = 120 };

        TpmLogic.EnableTpm(hgs, host);

        Assert.Empty(hgs.Calls);
        Assert.DoesNotContain("setkp", host.Calls);
        Assert.True(host.Enabled);
    }

    [Fact]
    public void TheBlobIsZeroedAfterItIsApplied()
    {
        var hgs = new FakeHgs();
        TpmLogic.EnableTpm(hgs, new FakeHost());
        Assert.All(hgs.Issued!, b => Assert.Equal(0, b));
    }

    [Fact]
    public void TheBlobIsZeroedEvenWhenApplyingItFails()
    {
        var hgs = new FakeHgs();
        var host = new FakeHost { ThrowOnSet = true };

        Assert.Equal(ErrorCode.BackendFailure, Fails(hgs, host).Code);

        Assert.All(hgs.Issued!, b => Assert.Equal(0, b));
    }

    // ---- Fail closed ----

    [Fact]
    public void AGuardianThatCannotBeMadeLeavesTheVmUntouched()
    {
        var hgs = new FakeHgs { ThrowOnCreate = true };
        var host = new FakeHost();

        Fails(hgs, host);

        Assert.Equal(["length"], host.Calls);
    }

    [Fact]
    public void AProtectorThatCannotBeMadeLeavesTheVmUntouched()
    {
        var hgs = new FakeHgs { ThrowOnNew = true };
        var host = new FakeHost();

        Fails(hgs, host);

        Assert.Equal(["length"], host.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEmptyOrMissingBlobIsRefusedBeforeAnythingIsApplied(bool empty)
    {
        var hgs = new FakeHgs { Blob = empty ? Array.Empty<byte>() : null };
        var host = new FakeHost();

        var ex = Fails(hgs, host);

        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Equal(["length"], host.Calls);
    }

    [Fact]
    public void ARefusedSetKeyProtectorNeverEnablesTheTpm()
    {
        var host = new FakeHost { ThrowOnSet = true };

        Fails(new FakeHgs(), host);

        Assert.DoesNotContain("tpm:True", host.Calls);
        Assert.False(host.Enabled);
    }

    [Fact]
    public void ARefusedEnableTurnsTheTpmOffAndSaysTheProtectorStays()
    {
        var host = new FakeHost { ThrowOnEnable = true };

        var ex = Fails(new FakeHgs(), host);

        Assert.Contains("enable refused", ex.Message);
        Assert.Contains("turned off again", ex.Message);
        Assert.Contains("key protector that was applied stays", ex.Message);
        Assert.Equal("tpm:False", host.Calls[^1]);
        Assert.False(host.Enabled);
    }

    [Fact]
    public void AnEnableThatDoesNotShowOnReadBackIsRolledBack()
    {
        var host = new FakeHost { EnableDoesNotStick = true };

        var ex = Fails(new FakeHgs(), host);

        Assert.Contains("not enabled", ex.Message);
        Assert.Equal("tpm:False", host.Calls[^1]);
    }

    [Fact]
    public void AnUnreadableTpmStateIsAFailureNotASuccess()
    {
        var host = new FakeHost { Enabled = null, EnableDoesNotStick = true };
        Assert.Equal(ErrorCode.BackendFailure, Fails(new FakeHgs(), host).Code);
    }

    [Fact]
    public void AProtectorThatDoesNotShowOnReadBackIsRolledBack()
    {
        var host = new FakeHost { SetDoesNotStick = true };

        var ex = Fails(new FakeHgs(), host);

        Assert.Contains("no key protector", ex.Message);
        Assert.Equal("tpm:False", host.Calls[^1]);
        Assert.False(host.Enabled);
    }

    [Fact]
    public void AFailedRollbackIsReportedAndKeepsTheFirstError()
    {
        var host = new FakeHost { EnableDoesNotStick = true, ThrowOnDisable = true };

        var ex = Fails(new FakeHgs(), host);

        Assert.Contains("not enabled", ex.Message);
        Assert.Contains("also failed", ex.Message);
    }

    [Fact]
    public void ARollbackWithNoProtectorAppliedDoesNotClaimOne()
    {
        var host = new FakeHost { Length = 64, EnableDoesNotStick = true };

        var ex = Fails(new FakeHgs(), host);

        Assert.DoesNotContain("stays on the VM", ex.Message);
    }

    [Fact]
    public void NoMessageCarriesTheBlob()
    {
        var host = new FakeHost { EnableDoesNotStick = true, ThrowOnDisable = true };

        var ex = Fails(new FakeHgs(), host);

        Assert.DoesNotContain(Convert.ToBase64String(Secret), ex.Message);
        Assert.DoesNotContain(Convert.ToHexString(Secret), ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- The real backend's default ----

    [Fact]
    public void TheBackendBuiltWithoutAnHgsClientStaysOnThePowerShellRoute()
    {
        var backend = new WmiBackend(new NoCallProvisioner(), new SecureBootTemplateMap(null));
        Assert.NotNull(backend);
    }

    private sealed class NoCallProvisioner : IKeyProtectorProvisioner
    {
        public void EnsureLocalKeyProtector(Guid vmId) => throw new InvalidOperationException("the PowerShell route must not run");
    }
}
