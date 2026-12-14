using System.Xml.Linq;
using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;
using static HyperWard.Core.Tests.WmiStorageLogicTests;

namespace HyperWard.Core.Tests;

/// <summary>The internal and external switch logic of the WMI backend on hand-made rows. Nothing here runs against Hyper-V.</summary>
public class WmiSwitchLogicTests
{
    private const string DeviceId = "Microsoft:2B5F0A18-33EE-4C0B-8E9C-6A5B2D4F7A11\\8D0E";

    private static CimInstance Adapter(string name, string deviceId = DeviceId) =>
        Row("Msvm_ExternalEthernetPort", ("Name", name), ("DeviceID", deviceId), ("SystemCreationClassName", "Msvm_ComputerSystem"), ("SystemName", "HOST1"));

    private static CimInstance Host() => Row("Msvm_ComputerSystem", ("Name", "HOST1"), ("Caption", "Hosting Computer System"));

    private static CimInstance PortTo(string path, string id = "p") =>
        Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", id), ("HostResource", new string?[] { path }));

    private static string HostPath => SwitchLogic.HostPath(Host());

    private static string AdapterPath(CimInstance? a = null) => SwitchLogic.ExternalPortPath(a ?? Adapter("Ethernet 2"));

    // ---- paths ----

    [Theory]
    [InlineData("\\\\HOST\\root\\virtualization\\v2:Msvm_ComputerSystem.CreationClassName=\"Msvm_ComputerSystem\",Name=\"H\"", "Msvm_ComputerSystem")]
    [InlineData("\\\\.\\root\\virtualization\\v2:Msvm_ExternalEthernetPort.DeviceID=\"x\"", "Msvm_ExternalEthernetPort")]
    [InlineData("Msvm_ComputerSystem", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ClassOfPathReadsTheClassBeforeTheKeys(string? path, string expected) => Assert.Equal(expected, SwitchLogic.ClassOfPath(path));

    [Fact]
    public void ThePathsThisBackendBuildsReadBackAsTheirClass()
    {
        Assert.Equal("Msvm_ComputerSystem", SwitchLogic.ClassOfPath(HostPath));
        Assert.Equal("Msvm_ExternalEthernetPort", SwitchLogic.ClassOfPath(AdapterPath()));
        Assert.Contains("Name=\"HOST1\"", HostPath);
        Assert.Contains("DeviceID=\"Microsoft:2B5F0A18-33EE-4C0B-8E9C-6A5B2D4F7A11\\\\8D0E\"", AdapterPath());
    }

    [Fact]
    public void APathNeedsItsKeys()
    {
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.HostPath(Row("Msvm_ComputerSystem"))).Code);
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.ExternalPortPath(Row("Msvm_ExternalEthernetPort", ("Name", "x")))).Code);
    }

    // ---- kinds ----

    [Fact]
    public void AHostResourceNamesTheKindOfPort()
    {
        Assert.Equal("internal", SwitchLogic.KindOfPort(PortTo(HostPath)));
        Assert.Equal("external", SwitchLogic.KindOfPort(PortTo(AdapterPath())));
        Assert.Null(SwitchLogic.KindOfPort(PortTo("\\\\.\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.Name=\"a\"")));
        Assert.Null(SwitchLogic.KindOfPort(Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "x"))));
        Assert.Null(SwitchLogic.KindOfPort(Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "x"), ("HostResource", new string?[] { }))));
    }

    // ---- the embedded port setting ----

    [Fact]
    public void ThePortXmlIsWellFormedAndCarriesTheHostResource()
    {
        var xml = SwitchLogic.PortXml("lab <&\"> _External", AdapterPath());
        var root = XElement.Parse(xml);
        Assert.Equal("Msvm_EthernetPortAllocationSettingData", (string?)root.Attribute("CLASSNAME"));
        string Prop(string n) => root.Elements().Single(e => (string?)e.Attribute("NAME") == n).Value;
        Assert.Equal("33", Prop("ResourceType"));
        Assert.Equal("Microsoft:Hyper-V:Ethernet Connection", Prop("ResourceSubType"));
        Assert.Equal("lab <&\"> _External", Prop("ElementName"));
        Assert.Equal(AdapterPath(), Prop("HostResource"));
        Assert.Equal("PROPERTY.ARRAY", root.Elements().Single(e => (string?)e.Attribute("NAME") == "HostResource").Name.LocalName);
    }

    // ---- finding the adapter ----

    [Fact]
    public void AnAdapterIsFoundByNameIgnoringCase()
    {
        var found = SwitchLogic.FindAdapter([Adapter("Wi-Fi", "a"), Adapter("Ethernet 2", "b")], "ETHERNET 2");
        Assert.Equal("b", found["DeviceID"]);
    }

    [Fact]
    public void AnAdapterThatIsNotThereIsNotFoundAndAnAmbiguousNameIsRefused()
    {
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => SwitchLogic.FindAdapter([Adapter("Wi-Fi")], "Ethernet 2")).Code);
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => SwitchLogic.FindAdapter([Adapter("Ethernet 22")], "Ethernet 2")).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => SwitchLogic.FindAdapter([Adapter("E", "a"), Adapter("e", "b")], "E")).Code);
    }

    [Fact]
    public void AnAdapterAnotherSwitchUsesIsRefused()
    {
        var a = Adapter("Ethernet 2");
        SwitchLogic.RequireAdapterFree(a, []);
        SwitchLogic.RequireAdapterFree(a, [PortTo(HostPath), PortTo(AdapterPath(Adapter("Wi-Fi", "Microsoft:other\\1")))]);
        var ex = Assert.Throws<HyperWardException>(() => SwitchLogic.RequireAdapterFree(a, [PortTo(HostPath), PortTo(AdapterPath(a))]));
        Assert.Equal(ErrorCode.InvalidState, ex.Code);
    }

    // ---- the read-back ----

    [Fact]
    public void APrivateSwitchMustAddNoHostConnection()
    {
        SwitchLogic.VerifyCreated("private", null, []);
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated("private", null, [PortTo(HostPath)])).Code);
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated("private", null, [PortTo(AdapterPath())])).Code);
    }

    [Fact]
    public void AnInternalSwitchMustAddExactlyOneConnectionToTheHost()
    {
        SwitchLogic.VerifyCreated("internal", null, [PortTo(HostPath)]);
        foreach (var bad in new List<CimInstance>[] { [], [PortTo(AdapterPath())], [PortTo(HostPath), PortTo(HostPath, "q")], [PortTo(HostPath), PortTo(AdapterPath(), "q")] })
        {
            Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated("internal", null, bad)).Code);
        }
    }

    [Fact]
    public void AnExternalSwitchMustAddExactlyOneConnectionToTheNamedAdapter()
    {
        var a = Adapter("Ethernet 2");
        SwitchLogic.VerifyCreated("external", a, [PortTo(AdapterPath(a))]);

        var other = Adapter("Wi-Fi", "Microsoft:other\\1");
        foreach (var bad in new List<CimInstance>[] { [], [PortTo(HostPath)], [PortTo(AdapterPath(other))], [PortTo(AdapterPath(a)), PortTo(HostPath, "q")], [PortTo(AdapterPath(a)), PortTo(AdapterPath(a), "q")] })
        {
            Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated("external", a, bad)).Code);
        }

        // No adapter to compare with is never a pass.
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated("external", null, [PortTo(AdapterPath(a))])).Code);
    }

    [Fact]
    public void ATypeNobodyAskedForNeverVerifies() =>
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated("wifi", null, [])).Code);
}
