using HyperWard.Wmi;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Values taken from Microsoft's Hyper-V WMI v2 pages (read 2026-12-03; see docs/wmi-desk-verification.md). They pin what the
/// pages say, not what a host does: none of this has run on Hyper-V.
/// </summary>
public class WmiDeskVerificationTests
{
    [Theory]
    // Return values 0..6 then 4096 on the page.
    [InlineData("DefineSystem", WmiBackend.MethodFamily.Management)]
    [InlineData("DestroySystem", WmiBackend.MethodFamily.Management)]
    [InlineData("ModifySystemSettings", WmiBackend.MethodFamily.Management)]
    [InlineData("ModifyResourceSettings", WmiBackend.MethodFamily.Management)]
    [InlineData("AddResourceSettings", WmiBackend.MethodFamily.Management)]
    [InlineData("RemoveResourceSettings", WmiBackend.MethodFamily.Management)]
    [InlineData("ModifySecuritySettings", WmiBackend.MethodFamily.Management)]
    // Return values 32768..32779 on the page.
    [InlineData("ImportSystemDefinition", WmiBackend.MethodFamily.Image)]
    [InlineData("RealizePlannedSystem", WmiBackend.MethodFamily.Image)]
    [InlineData("ExportSystemDefinition", WmiBackend.MethodFamily.Image)]
        [InlineData("ModifyServiceSettings", WmiBackend.MethodFamily.Image)]
    [InlineData("GetKeyProtector", WmiBackend.MethodFamily.Image)]
    [InlineData("GetVirtualSystemThumbnailImage", WmiBackend.MethodFamily.Image)]
    public void ReturnValueFamily_MatchesTheMethodPage(string method, WmiBackend.MethodFamily expected) =>
        Assert.Equal(expected, WmiBackend.FamilyOf(method));

    [Fact]
    public void CreateVirtualHardDisk_32779_IsFileNotFound_ButImportSystemDefinition_32779_IsFileInUse()
    {
        Assert.Equal(WmiBackend.MethodFamily.ImageFileNotFound, WmiBackend.FamilyOf("CreateVirtualHardDisk"));
        var create = WmiBackend.MethodFailure("create_vhd", 32779, null, WmiBackend.FamilyOf("CreateVirtualHardDisk"));
        Assert.Equal(ErrorCode.NotFound, create.Code);
        Assert.Contains("file not found", create.Message);

        var import = WmiBackend.MethodFailure("import vm", 32779, null, WmiBackend.FamilyOf("ImportSystemDefinition"));
        Assert.Equal(ErrorCode.InvalidState, import.Code);
        Assert.Contains("a file is in use", import.Message);
    }

    [Fact]
    public void ReturnValueFamily_RefusesAMethodWithNoRecordedTable() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => WmiBackend.FamilyOf("NoSuchMethod"));

    [Fact]
    public void ExportSettings_CopySnapshotConfigurationIsUint8_AllSnapshotsIs0_NoSnapshotsIs1()
    {
        var none = WmiBackend.ExportSettingXml(copyStorage: true, includeCheckpoints: false);
        var all = WmiBackend.ExportSettingXml(copyStorage: false, includeCheckpoints: true);

        Assert.Contains("<PROPERTY NAME=\"CopySnapshotConfiguration\" TYPE=\"uint8\"><VALUE>1</VALUE></PROPERTY>", none);
        Assert.Contains("<PROPERTY NAME=\"CopySnapshotConfiguration\" TYPE=\"uint8\"><VALUE>0</VALUE></PROPERTY>", all);
        Assert.DoesNotContain("uint16", none);
        Assert.Contains("<PROPERTY NAME=\"CopyVmStorage\" TYPE=\"boolean\"><VALUE>true</VALUE></PROPERTY>", none);
        Assert.Contains("<PROPERTY NAME=\"CopyVmStorage\" TYPE=\"boolean\"><VALUE>false</VALUE></PROPERTY>", all);
        Assert.Contains("NAME=\"CopyVmRuntimeInformation\" TYPE=\"boolean\"><VALUE>false<", none);
        Assert.Contains("NAME=\"CreateVmExportSubdirectory\" TYPE=\"boolean\"><VALUE>false<", none);
        Assert.StartsWith("<INSTANCE CLASSNAME=\"Msvm_VirtualSystemExportSettingData\">", none);
    }

    [Fact]
    public void ResourceTypesAndSubtypes_MatchTheStoragePages()
    {
        // Msvm_StorageAllocationSettingData / Msvm_ResourceAllocationSettingData ResourceType list: 5 IDE, 6 Parallel SCSI HBA,
        // 17 Disk Drive, 31 Logical Disk; the virtual hard disk subtype is quoted on the HostResource note.
        Assert.Equal(5, StorageLogic.ResourceTypeIde);
        Assert.Equal(6, StorageLogic.ResourceTypeScsi);
        Assert.Equal(17, StorageLogic.ResourceTypeDrive);
        Assert.Equal(31, StorageLogic.ResourceTypeLogicalDisk);
        Assert.Equal("Microsoft:Hyper-V:Virtual Hard Disk", StorageLogic.DiskSubType);
        Assert.Equal("Microsoft:Hyper-V:Synthetic Disk Drive", StorageLogic.DriveSubType);
    }

    [Fact]
    public void SwitchPort_IsResourceType33_WithHostResourceAsAStringArray()
    {
        // Msvm_EthernetPortAllocationSettingData: ResourceType is always 33; only HostResource[0] is used.
        var xml = SwitchLogic.PortXml("s_Internal", "Msvm_ComputerSystem.CreationClassName=\"Msvm_ComputerSystem\",Name=\"H\"");
        Assert.Contains("NAME=\"ResourceType\" TYPE=\"uint16\"><VALUE>33<", xml);
        Assert.Contains("<PROPERTY.ARRAY NAME=\"HostResource\" TYPE=\"string\"><VALUE.ARRAY><VALUE>", xml);
        Assert.StartsWith("<INSTANCE CLASSNAME=\"Msvm_EthernetPortAllocationSettingData\">", xml);
    }

    [Fact]
    public void DifferencingDisk_IsType4_Format3_WithParentPath()
    {
        // Msvm_VirtualHardDiskSettingData: Type Fixed 2, Dynamic 3, Differencing 4 (uint16); Format VHD 2, VHDX 3 (uint16).
        Assert.Equal(4, WmiBackend.VhdTypeDifferencing);
        var xml = WmiBackend.DifferencingXml("child.vhdx", "parent.vhdx");
        Assert.Contains("NAME=\"Type\" TYPE=\"uint16\"><VALUE>4<", xml);
        Assert.Contains("NAME=\"Format\" TYPE=\"uint16\"><VALUE>3<", xml);
        Assert.Contains("NAME=\"ParentPath\" TYPE=\"string\">", xml);
        Assert.DoesNotContain("MaxInternalSize", xml);
    }

    // ---- Path text written into Parent / HostResource (docs/wmi-desk-verification.md, "Object-path rows") ----
    // Microsoft's Networking samples write ManagementObject.Path.Path, the full path the provider itself reports, into both
    // properties, and read it back with new ManagementPath(text).ClassName. The class name is the leading token after the namespace.

    private static readonly Guid Sw = Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb");
    private const string Port = "Microsoft:6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77\\11111111-1111-1111-1111-111111111111";

    private static NativeCim.CimInstance Connection(string? hostResource) => new(
        "Msvm_EthernetPortAllocationSettingData",
        new Dictionary<string, object?>
        {
            ["InstanceID"] = "c1",
            ["Parent"] = "\\\\.\\root\\virtualization\\v2:Msvm_SyntheticEthernetPortSettingData.InstanceID=\"" + Port.Replace("\\", "\\\\") + "\"",
            ["HostResource"] = hostResource is null ? null : new string?[] { hostResource },
        });

    private static string SwitchPathText(Guid id) =>
        $"\\\\.\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.CreationClassName=\"Msvm_VirtualEthernetSwitch\",Name=\"{id:D}\"";

    [Fact]
    public void WrittenSwitchPath_StartsWithHostNamespaceAndClass_LikeTheSamplesPathPath()
    {
        var path = SwitchPathText(Sw);
        Assert.Equal("Msvm_VirtualEthernetSwitch", SwitchLogic.ClassOfPath(path));
        Assert.Equal(Sw, NetworkLogic.SwitchIdOf(Connection(path)));
    }

    [Fact]
    public void ConnectReadBack_AcceptsExactlyOneConnectionNamingTheRequestedSwitch() =>
        NetworkLogic.RequireConnectedTo([Connection(SwitchPathText(Sw))], Port, Sw);

    [Theory]
    [InlineData("none")]
    [InlineData("other switch")]
    [InlineData("unreadable path")]
    [InlineData("two")]
    public void ConnectReadBack_RefusesWhatWasNotAskedFor(string kind)
    {
        var other = Guid.Parse("cccccccc-1111-2222-3333-dddddddddddd");
        var rows = kind switch
        {
            "none" => new List<NativeCim.CimInstance>(),
            "other switch" => [Connection(SwitchPathText(other))],
            "unreadable path" => [Connection("\\\\.\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.InstanceID=\"Microsoft:x\"")],
            _ => [Connection(SwitchPathText(Sw)), Connection(SwitchPathText(Sw))],
        };
        var ex = Assert.Throws<HyperWard.Core.HyperWardException>(() => NetworkLogic.RequireConnectedTo(rows, Port, Sw));
        Assert.Equal(HyperWard.Core.ErrorCode.BackendFailure, ex.Code);
    }
}
