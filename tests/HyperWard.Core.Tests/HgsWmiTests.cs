using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// What can be checked about the HGS client WMI calls without an HGS provider: the WQL text, the parameter sets (built with the real
/// mi.dll and read back through its snapshot) and the reading of the output. The calls themselves (InvokeStatic against
/// root/Microsoft/Windows/Hgs) are not tested: this host has no such provider and MiSession cannot be faked.
/// </summary>
public sealed class HgsWmiTests
{
    [Fact]
    public void GuardianQuery_EscapesTheNameAsAWqlString()
    {
        Assert.Equal("SELECT * FROM MSFT_HgsGuardian WHERE Name = 'UntrustedGuardian'", HgsWmi.GuardianQuery("UntrustedGuardian"));
        Assert.Equal(@"SELECT * FROM MSFT_HgsGuardian WHERE Name = 'a\'b\\c'", HgsWmi.GuardianQuery(@"a'b\c"));
    }

    [Fact]
    public void Names_AreTheDocumentedOnes()
    {
        Assert.Equal("root/Microsoft/Windows/Hgs", HgsWmi.Namespace);
        Assert.Equal("MSFT_HgsGuardian", HgsWmi.GuardianClass);
        Assert.Equal("NewByGenerateCertificates", HgsWmi.NewGuardianMethod);
        Assert.Equal("MSFT_HgsKeyProtector", HgsWmi.KeyProtectorClass);
        Assert.Equal("NewByGuardians", HgsWmi.NewKeyProtectorMethod);
    }

    [Fact]
    public void NewGuardianParameters_AreNameAndGenerateCertificatesTrue()
    {
        using var app = MiApplication.Initialize();
        using var parameters = HgsWmi.NewGuardianParameters(app, TpmLogic.GuardianName);
        var set = parameters.Snapshot();
        Assert.Equal(TpmLogic.GuardianName, set["Name"]);
        Assert.Equal(true, set["GenerateCertificates"]);
        Assert.Equal(2, set.Properties.Count);
    }

    [Fact]
    public void NewKeyProtectorParameters_AreAllowUntrustedRootAndTheGuardianAsEmbeddedOwner()
    {
        using var app = MiApplication.Initialize();
        using var guardian = app.NewInstance("MSFT_HgsGuardian");
        guardian.AddString("Name", TpmLogic.GuardianName);
        using var parameters = HgsWmi.NewKeyProtectorParameters(app, guardian);

        var set = parameters.Snapshot();
        Assert.Equal(true, set["AllowUntrustedRoot"]);
        var owner = Assert.IsType<CimInstance>(set["Owner"]);
        Assert.Equal("MSFT_HgsGuardian", owner.ClassName);
        Assert.Equal(TpmLogic.GuardianName, owner["Name"]);
        Assert.Equal(2, set.Properties.Count);

        // The source stays the caller's: the set holds a copy.
        guardian.Dispose();
        Assert.Equal(TpmLogic.GuardianName, Assert.IsType<CimInstance>(parameters.Snapshot()["Owner"])["Name"]);
    }

    [Fact]
    public void RawDataOf_ReturnsTheSnapshotsOwnArray_SoZeroingItClearsTheBlob()
    {
        byte[] blob = [1, 2, 3, 4];
        var output = new CimInstance("__PARAMETERS", new Dictionary<string, object?>
        {
            ["ReturnValue"] = 0u,
            ["cmdletOutput"] = new CimInstance("MSFT_HgsKeyProtector", new Dictionary<string, object?> { ["RawData"] = blob }),
        });

        var raw = HgsWmi.RawDataOf(output);
        Assert.Same(blob, raw);
        Array.Clear(raw);
        Assert.All(blob, b => Assert.Equal(0, b));
    }

    [Fact]
    public void RawDataOf_FailsClosedWithoutALeak_WhenTheOutputHasNoByteArray()
    {
        CimInstance[] outputs =
        [
            new("__PARAMETERS", new Dictionary<string, object?> { ["ReturnValue"] = 0u }),
            new("__PARAMETERS", new Dictionary<string, object?> { ["cmdletOutput"] = null }),
            new("__PARAMETERS", new Dictionary<string, object?> { ["cmdletOutput"] = new CimInstance("MSFT_HgsKeyProtector", new Dictionary<string, object?>()) }),
            new("__PARAMETERS", new Dictionary<string, object?>
            {
                ["cmdletOutput"] = new CimInstance("MSFT_HgsKeyProtector", new Dictionary<string, object?> { ["RawData"] = "not bytes" }),
            }),
        ];
        foreach (var output in outputs)
        {
            var ex = Assert.Throws<HyperWardException>(() => HgsWmi.RawDataOf(output));
            Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        }
    }
}
