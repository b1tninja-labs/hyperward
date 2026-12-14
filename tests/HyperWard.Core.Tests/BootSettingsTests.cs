using System.Text.Json;
using HyperWard.Wmi;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// network_boot_protocol (generation 2) and boot_order (generation 1) on modify_vm. The device codes, the protocol values and the
/// four-distinct-values rule are Microsoft's Msvm_VirtualSystemSettingData page; the state rule and the generation split are
/// hyperward's and are recorded as such in docs/wmi-desk-verification.md. Nothing here has run on Hyper-V.
/// </summary>
public sealed class BootSettingsTests
{
    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private static Policy Provision(string? vms = null) => Policy.Parse("read,provision", vms, null);

    private static (InMemoryBackend Backend, Guid Vm) Host(int generation, VmState state = VmState.Off)
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("boot", generation));
        if (state != VmState.Off)
        {
            backend.SetPower(vm.Id, PowerAction.Start);
        }

        return (backend, vm.Id);
    }

    private static VmPatch Order(params string[] devices) => new(BootOrder: devices);

    // ---- the device table ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("floppy", 0)]
    [InlineData("cd", 1)]
    [InlineData("ide", 2)]
    [InlineData("pxe", 3)]
    [InlineData("network", 3)]
    [InlineData("scsi", 4)]
    public void TheWordsAreMicrosoftsDeviceCodes(string word, int code)
    {
        Assert.True(BootDevices.TryCode(word, out var found));
        Assert.Equal(code, found);
        Assert.Equal(4, BootDevices.Slots);
    }

    [Theory]
    [InlineData("PXE")]
    [InlineData("")]
    [InlineData("usb")]
    [InlineData("code5")]
    [InlineData(null)]
    public void AnythingElseIsNotAWordARequestMayUse(string? word) => Assert.False(BootDevices.TryCode(word, out _));

    [Fact]
    public void AReservedCodeSurvivesAReadAndIsNeverAcceptedFromARequest()
    {
        Assert.Equal("code5", BootDevices.NameOf(5));
        Assert.True(BootDevices.TryCodeOfReported("code5", out var code));
        Assert.Equal(5, code);
        Assert.False(BootDevices.TryCodeOfReported("code3", out _));
        Assert.False(BootDevices.TryCodeOfReported("code05", out _));
        Assert.False(BootDevices.TryCodeOfReported("code", out _));
        Assert.False(BootDevices.TryCodeOfReported("code99999", out _));
    }

    [Fact]
    public void MergeKeepsTheRequestedFirstAndTheRestInTheirCurrentOrder()
    {
        string[] current = ["floppy", "cd", "ide", "pxe"];
        Assert.Equal(["pxe", "floppy", "cd", "ide"], BootDevices.Merge(current, ["pxe"]));
        Assert.Equal(["ide", "pxe", "floppy", "cd"], BootDevices.Merge(current, ["ide", "pxe"]));
        Assert.Equal(["scsi", "pxe", "ide", "cd"], BootDevices.Merge(current, ["scsi", "pxe", "ide", "cd"]));
        Assert.Equal(["floppy", "cd", "ide", "pxe"], BootDevices.Merge(current, ["floppy", "cd", "ide", "pxe"]));
    }

    [Fact]
    public void NamingTheDeviceThatIsNotInTheListPushesTheLastOneOut()
    {
        // The host holds four of the five devices; the default has no SCSI hard drive.
        Assert.Equal(["scsi", "floppy", "cd", "ide"], BootDevices.Merge(["floppy", "cd", "ide", "pxe"], ["scsi"]));
        Assert.Equal(["cd", "scsi", "floppy", "ide"], BootDevices.Merge(["floppy", "cd", "ide", "pxe"], ["cd", "scsi"]));
    }

    [Fact]
    public void MergeRefusesACurrentOrderThatIsNotFourDistinctDevices()
    {
        foreach (string[]? bad in new string[]?[] { null, ["floppy", "cd", "ide"], ["floppy", "floppy", "ide", "pxe"], ["floppy", "cd", "ide", "tape"] })
        {
            Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => BootDevices.Merge(bad, ["pxe"])));
        }
    }

    [Fact]
    public void CanonicalRefusesDuplicatesUnknownsAndWrongCounts()
    {
        Assert.Equal(["pxe", "cd"], BootDevices.Canonical(["network", "cd"]));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => BootDevices.Canonical([])));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => BootDevices.Canonical(["floppy", "cd", "ide", "pxe", "scsi"])));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => BootDevices.Canonical(["cd", "cd"])));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => BootDevices.Canonical(["pxe", "network"])));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => BootDevices.Canonical(["usb"])));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => BootDevices.Canonical([null])));
    }

    // ---- generation 1 boot_order ---------------------------------------------------------------------------------------

    [Fact]
    public void AGenerationOneVmStartsWithMicrosoftsDefaultOrder()
    {
        var (backend, vm) = Host(1);
        Assert.Equal(["floppy", "cd", "ide", "pxe"], backend.GetVmSettings(vm).BootOrder);
        Assert.Null(backend.GetVmSettings(vm).NetworkBootProtocol);
    }

    [Fact]
    public void PxeFirstIsWrittenReadModifyWriteAndReadBack()
    {
        var (backend, vm) = Host(1);
        var after = ConfigOperations.ModifyVm(Provision(), backend, vm, Order("pxe"));
        Assert.Equal(["pxe", "floppy", "cd", "ide"], after.BootOrder);
        Assert.Equal(after, backend.GetVmSettings(vm));

        // A second request starts from what is there now, not from the default.
        var again = ConfigOperations.ModifyVm(Provision(), backend, vm, Order("network", "ide"));
        Assert.Equal(["pxe", "ide", "floppy", "cd"], again.BootOrder);
    }

    [Fact]
    public void AFullOrderIsWrittenAsGiven()
    {
        var (backend, vm) = Host(1);
        var after = ConfigOperations.ModifyVm(Provision(), backend, vm, Order("scsi", "pxe", "cd", "floppy"));
        Assert.Equal(["scsi", "pxe", "cd", "floppy"], after.BootOrder);
    }

    [Fact]
    public void OnlyTheBootOrderChanges()
    {
        var (backend, vm) = Host(1);
        var before = backend.GetVmSettings(vm);
        var after = ConfigOperations.ModifyVm(Provision(), backend, vm, Order("pxe"));
        Assert.Equal(before with { BootOrder = after.BootOrder }, after);
    }

    [Fact]
    public void ABadBootOrderIsRefusedAndChangesNothing()
    {
        var (backend, vm) = Host(1);
        var before = backend.GetVmSettings(vm);
        foreach (var bad in new[] { Order(), Order("usb"), Order("cd", "cd"), Order("pxe", "network"), Order("floppy", "cd", "ide", "pxe", "scsi"), Order("PXE") })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, bad)));
        }

        Assert.Equal(before, backend.GetVmSettings(vm));
    }

    [Fact]
    public void ABootOrderNeedsAnOffVm()
    {
        var (backend, vm) = Host(1, VmState.Running);
        var before = backend.GetVmSettings(vm);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, Order("pxe"))));
        Assert.Equal(before, backend.GetVmSettings(vm));

        backend.SetPower(vm, PowerAction.TurnOff);
        Assert.Equal(["pxe", "floppy", "cd", "ide"], ConfigOperations.ModifyVm(Provision(), backend, vm, Order("pxe")).BootOrder);
    }

    [Fact]
    public void ASavedVmIsNotOffEither()
    {
        var (backend, vm) = Host(1, VmState.Running);
        backend.SetPower(vm, PowerAction.Save);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, Order("pxe"))));
        var (gen2, vm2) = Host(2, VmState.Running);
        gen2.SetPower(vm2, PowerAction.Save);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.ModifyVm(Provision(), gen2, vm2, new VmPatch(NetworkBootProtocol: "ipv6"))));
    }

    [Fact]
    public void AGenerationTwoBootOrderIsNotImplementedAndSaysWhy()
    {
        var (backend, vm) = Host(2);
        var before = backend.GetVmSettings(vm);
        var ex = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, Order("pxe")));
        Assert.Equal(ErrorCode.NotImplemented, ex.Code);
        Assert.Contains("BootSourceOrder", ex.Message, StringComparison.Ordinal);
        Assert.Contains("unconfirmed", ex.Message, StringComparison.Ordinal);
        Assert.Equal(before, backend.GetVmSettings(vm));

        // Refused whole: a protocol change in the same patch is not applied either.
        Assert.Equal(
            ErrorCode.NotImplemented,
            CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(NetworkBootProtocol: "ipv6", BootOrder: ["pxe"]))));
        Assert.Equal(before, backend.GetVmSettings(vm));
    }

    [Fact]
    public void ABackendAlsoRefusesWhatTheCoreAlreadyRefuses()
    {
        var (gen2, vm2) = Host(2);
        Assert.Equal(ErrorCode.NotImplemented, CodeOf(() => gen2.ModifyVm(vm2, Order("floppy", "cd", "ide", "pxe"))));
        var (gen1, vm1) = Host(1);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => gen1.ModifyVm(vm1, new VmPatch(NetworkBootProtocol: "ipv6"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => gen1.ModifyVm(vm1, Order("pxe"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => gen1.ModifyVm(vm1, Order("pxe", "pxe", "cd", "ide"))));
    }

    // ---- network_boot_protocol -----------------------------------------------------------------------------------------

    [Fact]
    public void AGenerationTwoVmPrefersIpv4UntilToldOtherwise()
    {
        var (backend, vm) = Host(2);
        Assert.Equal("ipv4", backend.GetVmSettings(vm).NetworkBootProtocol);
        Assert.Null(backend.GetVmSettings(vm).BootOrder);
        var after = ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(NetworkBootProtocol: "ipv6"));
        Assert.Equal("ipv6", after.NetworkBootProtocol);
        Assert.Equal("ipv4", ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(NetworkBootProtocol: "ipv4")).NetworkBootProtocol);
    }

    [Fact]
    public void TheProtocolIsAGenerationTwoSettingAndNeedsAnOffVm()
    {
        var (gen1, vm1) = Host(1);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), gen1, vm1, new VmPatch(NetworkBootProtocol: "ipv6"))));
        var (running, vm2) = Host(2, VmState.Running);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.ModifyVm(Provision(), running, vm2, new VmPatch(NetworkBootProtocol: "ipv6"))));
        Assert.Equal("ipv4", running.GetVmSettings(vm2).NetworkBootProtocol);
    }

    [Theory]
    [InlineData("IPv6")]
    [InlineData("ipv5")]
    [InlineData("")]
    [InlineData("4096")]
    public void AnUnknownProtocolIsRefused(string word)
    {
        var (backend, vm) = Host(2);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(NetworkBootProtocol: word))));
    }

    // ---- policy, read-back, shape --------------------------------------------------------------------------------------

    [Fact]
    public void TheTierAndTheVmScopeApplyToBootSettings()
    {
        var (backend, vm) = Host(1);
        var other = backend.CreateVm(new CreateVmRequest("other", 1));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.ModifyVm(Policy.ReadOnly, backend, vm, Order("pxe"))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConfigOperations.ModifyVm(Provision(vms: vm.ToString()), backend, other.Id, Order("pxe"))));
        Assert.Equal(["pxe", "floppy", "cd", "ide"], ConfigOperations.ModifyVm(Provision(vms: vm.ToString()), backend, vm, Order("pxe")).BootOrder);
        Assert.Equal(["floppy", "cd", "ide", "pxe"], backend.GetVmSettings(other.Id).BootOrder);
    }

    private sealed class Reporting(InMemoryBackend inner, Func<VmSettings, VmSettings> alter) : ForwardingBackend(inner)
    {
        public override VmSettings ModifyVm(Guid vmId, VmPatch patch) => alter(base.ModifyVm(vmId, patch));
    }

    [Fact]
    public void AnOrderOrProtocolTheHostDidNotApplyIsAFailure()
    {
        var (backend, vm) = Host(1);
        var wrongOrder = new Reporting(backend, s => s with { BootOrder = ["floppy", "cd", "ide", "pxe"] });
        var ex = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), wrongOrder, vm, Order("pxe")));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("boot_order is floppy,cd,ide,pxe", ex.Message, StringComparison.Ordinal);

        var silent = new Reporting(backend, s => s with { BootOrder = null });
        Assert.Contains("boot_order is unreported", Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), silent, vm, Order("cd"))).Message, StringComparison.Ordinal);

        var (gen2, vm2) = Host(2);
        var wrongProtocol = new Reporting(gen2, s => s with { NetworkBootProtocol = "ipv4" });
        Assert.Contains("network_boot_protocol is ipv4", Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), wrongProtocol, vm2, new VmPatch(NetworkBootProtocol: "ipv6"))).Message, StringComparison.Ordinal);
        var unreported = new Reporting(gen2, s => s with { NetworkBootProtocol = null });
        Assert.Contains("network_boot_protocol is unreported", Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), unreported, vm2, new VmPatch(NetworkBootProtocol: "ipv6"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACurrentOrderTheHostCannotReportIsNotWrittenOver()
    {
        var (backend, vm) = Host(1);
        var mute = new MuteOrder(backend);
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => ConfigOperations.ModifyVm(Provision(), mute, vm, Order("pxe"))));
        Assert.Equal(["floppy", "cd", "ide", "pxe"], backend.GetVmSettings(vm).BootOrder);
    }

    private sealed class MuteOrder(InMemoryBackend inner) : ForwardingBackend(inner)
    {
        public override VmSettings GetVmSettings(Guid vmId) => base.GetVmSettings(vmId) with { BootOrder = null };
    }

    [Fact]
    public void ThePatchAndTheSettingsRoundTripThroughJsonWithTheNewNames()
    {
        var patch = JsonSerializer.Deserialize(
            """{"network_boot_protocol":"ipv6","boot_order":["pxe","cd"]}""", HyperWardJsonContext.Default.VmPatch)!;
        Assert.Equal("ipv6", patch.NetworkBootProtocol);
        Assert.Equal(["pxe", "cd"], patch.BootOrder);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"boot_source_order":["x"]}""", HyperWardJsonContext.Default.VmPatch));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"boot_order":"pxe"}""", HyperWardJsonContext.Default.VmPatch));

        var (backend, vm) = Host(1);
        var json = JsonSerializer.Serialize(backend.GetVmSettings(vm), HyperWardJsonContext.Default.VmSettings);
        Assert.Contains("\"boot_order\":[\"floppy\",\"cd\",\"ide\",\"pxe\"]", json, StringComparison.Ordinal);
        Assert.Contains("\"network_boot_protocol\":null", json, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCatalogNamesTheUnimplementedGenerationTwoOrder()
    {
        var op = OpCatalog.All.Single(o => o.Op == "modify_vm");
        Assert.Equal(OpStatus.Written, op.Status);
        Assert.Contains("boot_order_generation_2", op.Unimplemented);
    }

    // ---- the WMI side, without a host ----------------------------------------------------------------------------------

    [Fact]
    public void TheProtocolValuesAreMicrosoftsAndNothingElseIsWritten()
    {
        Assert.Equal(4096, WmiBackend.NetworkBootProtocolCode("ipv4"));
        Assert.Equal(4097, WmiBackend.NetworkBootProtocolCode("ipv6"));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => WmiBackend.NetworkBootProtocolCode("IPv6")));
        Assert.Equal("ipv4", WmiBackend.NetworkBootProtocolWord(4096));
        Assert.Equal("ipv6", WmiBackend.NetworkBootProtocolWord(4097));
        Assert.Null(WmiBackend.NetworkBootProtocolWord(0));
        Assert.Null(WmiBackend.NetworkBootProtocolWord(4098));
    }

    [Fact]
    public void BootOrderCodesAreFourDistinctValues()
    {
        Assert.Equal<ushort>([3, 0, 1, 2], WmiBackend.BootOrderCodes(["pxe", "floppy", "cd", "ide"]));
        Assert.Equal<ushort>([4, 5, 1, 3], WmiBackend.BootOrderCodes(["scsi", "code5", "cd", "pxe"]));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => WmiBackend.BootOrderCodes(["pxe", "cd", "ide"])));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => WmiBackend.BootOrderCodes(["pxe", "pxe", "cd", "ide"])));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => WmiBackend.BootOrderCodes(["pxe", "cd", "ide", "usb"])));
    }

    [Fact]
    public void TheFirmwareInstanceIsHandWrittenCimXmlWithAUint16Array()
    {
        var xml = WmiBackend.FirmwareXml("Microsoft:abc\\1", 4097, [3, 0, 1, 2]);
        Assert.StartsWith("<INSTANCE CLASSNAME=\"Msvm_VirtualSystemSettingData\">", xml, StringComparison.Ordinal);
        Assert.EndsWith("</INSTANCE>", xml, StringComparison.Ordinal);
        Assert.Contains("<PROPERTY NAME=\"InstanceID\" TYPE=\"string\"><VALUE>Microsoft:abc\\1</VALUE></PROPERTY>", xml, StringComparison.Ordinal);
        Assert.Contains("<PROPERTY NAME=\"NetworkBootPreferredProtocol\" TYPE=\"uint16\"><VALUE>4097</VALUE></PROPERTY>", xml, StringComparison.Ordinal);
        Assert.Contains(
            "<PROPERTY.ARRAY NAME=\"BootOrder\" TYPE=\"uint16\"><VALUE.ARRAY><VALUE>3</VALUE><VALUE>0</VALUE><VALUE>1</VALUE><VALUE>2</VALUE></VALUE.ARRAY></PROPERTY.ARRAY>",
            xml,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AnOmittedValueIsNotWritten()
    {
        var onlyOrder = WmiBackend.FirmwareXml("id", null, [0, 1, 2, 3]);
        Assert.DoesNotContain("NetworkBootPreferredProtocol", onlyOrder, StringComparison.Ordinal);
        var onlyProtocol = WmiBackend.FirmwareXml("id", 4096, null);
        Assert.DoesNotContain("BootOrder", onlyProtocol, StringComparison.Ordinal);
        Assert.DoesNotContain("SecureBoot", onlyProtocol, StringComparison.Ordinal);
    }

    [Fact]
    public void TheInstanceIdIsEscaped()
    {
        Assert.Contains("a&lt;b&amp;c", WmiBackend.FirmwareXml("a<b&c", 4096, null), StringComparison.Ordinal);
    }

    [Fact]
    public void ABootOrderIsReadFromWhateverArrayTheHostGives()
    {
        Assert.Equal(["pxe", "cd", "ide", "floppy"], WmiBackend.ReadBootOrder(new ushort[] { 3, 1, 2, 0 }));
        Assert.Equal(["scsi", "code7", "cd", "pxe"], WmiBackend.ReadBootOrder(new object[] { (ushort)4, (ushort)7, 1, 3L }));
        Assert.Null(WmiBackend.ReadBootOrder(null));
        Assert.Null(WmiBackend.ReadBootOrder("3,1,2,0"));
    }
}
