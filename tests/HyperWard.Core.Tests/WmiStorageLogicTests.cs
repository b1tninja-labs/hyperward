using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// The disk logic of the WMI backend on hand-made rows. Nothing here talks to Hyper-V: the rows stand in for what
/// Msvm_StorageAllocationSettingData and Msvm_ResourceAllocationSettingData queries return, with the shapes the
/// property types and the Parent/HostResource path strings are documented to have.
/// </summary>
public class WmiStorageLogicTests
{
    private static readonly Guid VmId = Guid.Parse("6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77");
    private static readonly string Prefix = $"Microsoft:{VmId:D}";

    internal static string PathOf(string cls, string id) =>
        $"\\\\.\\root\\virtualization\\v2:{cls}.InstanceID=\"{id.Replace("\\", "\\\\")}\"";

    internal static CimInstance Row(string cls, params (string Name, object? Value)[] props) =>
        new(cls, props.ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase));

    internal static CimInstance Controller(string id, ushort type, int? address = null) =>
        Row("Msvm_ResourceAllocationSettingData", ("InstanceID", id), ("ResourceType", type), ("Address", address?.ToString()));

    internal static CimInstance Drive(string id, string? controllerId, object? slot) =>
        Row(
            "Msvm_ResourceAllocationSettingData",
            ("InstanceID", id),
            ("ResourceType", (ushort)17),
            ("ResourceSubType", StorageLogic.DriveSubType),
            ("Parent", controllerId is null ? null : PathOf("Msvm_ResourceAllocationSettingData", controllerId)),
            ("AddressOnParent", slot));

    internal static CimInstance Disk(string id, string? driveId, string?[]? host, ushort? access = null) =>
        Row(
            "Msvm_StorageAllocationSettingData",
            ("InstanceID", id),
            ("ResourceType", (ushort)31),
            ("ResourceSubType", StorageLogic.DiskSubType),
            ("Parent", driveId is null ? null : PathOf("Msvm_ResourceAllocationSettingData", driveId)),
            ("HostResource", host),
            ("Access", access));

    private static string Ide(int n) => $"{Prefix}\\Controller\\IDE{n}";

    private static string Scsi(int n) => $"{Prefix}\\Controller\\SCSI{n}";

    // ---- MapDisks ----

    [Fact]
    public void MapDisks_JoinsDiskToDriveToController()
    {
        var storage = new[]
        {
            Drive($"{Prefix}\\D\\1", Ide(0), "1"),
            Disk($"{Prefix}\\X\\1", $"{Prefix}\\D\\1", [@"C:\v\a.vhdx"]),
            Drive($"{Prefix}\\D\\2", Scsi(0), "5"),
            Disk($"{Prefix}\\X\\2", $"{Prefix}\\D\\2", [@"C:\v\b.vhdx"], access: 1),
        };
        var controllers = new[] { Controller(Ide(0), 5, 0), Controller(Scsi(0), 6, 0) };

        var disks = StorageLogic.MapDisks(storage, controllers, VmId);

        Assert.Equal(
            [
                new DiskInfo($"{Prefix}\\X\\1", VmId, @"C:\v\a.vhdx", null, null, "ide", 1, false),
                new DiskInfo($"{Prefix}\\X\\2", VmId, @"C:\v\b.vhdx", null, null, "scsi", 5, true),
            ],
            disks);
    }

    [Fact]
    public void MapDisks_DiskWithNoDrive_IsListedWithoutControllerOrSlot()
    {
        var storage = new[] { Disk("d", null, [@"C:\a.vhdx"]) };
        var disk = Assert.Single(StorageLogic.MapDisks(storage, [], VmId));
        Assert.Equal(new DiskInfo("d", VmId, @"C:\a.vhdx", null, null, null, null, false), disk);
    }

    [Fact]
    public void MapDisks_DiskPointingAtAMissingDrive_IsListedWithoutControllerOrSlot()
    {
        var storage = new[] { Disk("d", "ghost-drive", [@"C:\a.vhdx"]) };
        var disk = Assert.Single(StorageLogic.MapDisks(storage, [], VmId));
        Assert.Null(disk.Controller);
        Assert.Null(disk.Location);
    }

    [Fact]
    public void MapDisks_DriveWithNoController_KeepsTheSlotButNotTheKind()
    {
        var storage = new[] { Drive("dr", null, "3"), Disk("d", "dr", [@"C:\a.vhdx"]) };
        var disk = Assert.Single(StorageLogic.MapDisks(storage, [], VmId));
        Assert.Null(disk.Controller);
        Assert.Equal(3, disk.Location);
    }

    [Fact]
    public void MapDisks_DriveOnAControllerOfAnotherType_HasNullKind()
    {
        // Type 1 is not 5 or 6: the slot is still the drive's, the kind unknown.
        var storage = new[] { Drive("dr", "c", "0"), Disk("d", "dr", [@"C:\a.vhdx"]) };
        var disk = Assert.Single(StorageLogic.MapDisks(storage, [Controller("c", 1)], VmId));
        Assert.Null(disk.Controller);
        Assert.Equal(0, disk.Location);
    }

    public static TheoryData<string?[]?> EmptyHosts => new() { null, new string?[0], new string?[] { null }, new string?[] { "" } };

    [Theory]
    [MemberData(nameof(EmptyHosts))]
    public void MapDisks_EmptyHostResource_SkipsTheDisk(string?[]? host)
    {
        var storage = new[] { Drive("dr", "c", "0"), Disk("d", "dr", host) };
        Assert.Empty(StorageLogic.MapDisks(storage, [Controller("c", 6)], VmId));
    }

    [Fact]
    public void MapDisks_OnlyHostResourceZeroIsUsed()
    {
        var storage = new[] { Disk("d", null, [@"C:\first.vhdx", @"C:\second.vhdx"]) };
        Assert.Equal(@"C:\first.vhdx", Assert.Single(StorageLogic.MapDisks(storage, [], VmId)).Path);
    }

    [Fact]
    public void MapDisks_DiskWithoutInstanceId_IsSkipped()
    {
        var disk = Row("Msvm_StorageAllocationSettingData", ("ResourceSubType", StorageLogic.DiskSubType), ("HostResource", new string?[] { "x" }));
        Assert.Empty(StorageLogic.MapDisks([disk], [], VmId));
    }

    [Fact]
    public void MapDisks_DuplicateSlots_ListsBothDisksOnTheSameSlot()
    {
        var storage = new[]
        {
            Drive("d1", "c", "0"), Disk("x1", "d1", ["a"]),
            Drive("d2", "c", "0"), Disk("x2", "d2", ["b"]),
        };
        var disks = StorageLogic.MapDisks(storage, [Controller("c", 6)], VmId);
        Assert.Equal([0, 0], disks.Select(d => d.Location));
        Assert.Equal(["a", "b"], disks.Select(d => d.Path));
    }

    [Theory]
    [InlineData("7", 7)]
    [InlineData("0", 0)]
    [InlineData("", null)]
    [InlineData("x", null)]
    [InlineData(null, null)]
    public void MapDisks_AddressOnParentIsParsedOrNull(string? address, int? expected)
    {
        var storage = new[] { Drive("dr", "c", address), Disk("d", "dr", ["a"]) };
        Assert.Equal(expected, Assert.Single(StorageLogic.MapDisks(storage, [Controller("c", 6)], VmId)).Location);
    }

    [Fact]
    public void MapDisks_ParentComparisonIsCaseInsensitive_AndUnescapesBackslashes()
    {
        // The path form escapes each backslash of the id, as WMI object paths do.
        var storage = new[] { Drive("MICROSOFT:ABC\\D\\0", "ctrl\\1", "2"), Disk("d", "microsoft:abc\\d\\0", ["a"]) };
        var disk = Assert.Single(StorageLogic.MapDisks(storage, [Controller("CTRL\\1", 5)], VmId));
        Assert.Equal("ide", disk.Controller);
        Assert.Equal(2, disk.Location);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData((ushort)1, true)]
    [InlineData((ushort)3, false)]
    [InlineData((ushort)0, false)]
    public void MapDisks_ReadOnlyIsAccessOne(object? access, bool expected)
    {
        var storage = new[] { Disk("d", null, ["a"], access is null ? null : (ushort)access) };
        Assert.Equal(expected, Assert.Single(StorageLogic.MapDisks(storage, [], VmId)).ReadOnly);
    }

    [Fact]
    public void MapDisks_IgnoresRowsThatAreNeitherDrivesNorDisks()
    {
        var other = Row("Msvm_StorageAllocationSettingData", ("InstanceID", "o"), ("ResourceSubType", "Microsoft:Hyper-V:Virtual CD/DVD Disk"), ("HostResource", new string?[] { "x.iso" }));
        Assert.Empty(StorageLogic.MapDisks([other], [], VmId));
    }

    // ---- ControllerName, InstanceIdOf, SameId ----

    [Theory]
    [InlineData((ushort)5, "ide")]
    [InlineData((ushort)6, "scsi")]
    [InlineData((ushort)17, null)]
    public void ControllerName_ReadsResourceType(ushort type, string? expected) =>
        Assert.Equal(expected, StorageLogic.ControllerName(Controller("c", type)));

    [Fact]
    public void ControllerName_NoResourceType_IsNull() =>
        Assert.Null(StorageLogic.ControllerName(Row("x")));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("no key here", null)]
    [InlineData("\\\\.\\root\\virtualization\\v2:Msvm_X.InstanceID=\"a\\\\b\\\\c\"", "a\\b\\c")]
    [InlineData("Msvm_X.InstanceID=\"has \\\"quote\\\"\"", "has \"quote\"")]
    [InlineData("Msvm_X.InstanceID=\"unterminated", null)]
    [InlineData("Msvm_X.InstanceID=\"\"", "")]
    public void InstanceIdOf_ParsesObjectPaths(string? path, string? expected) =>
        Assert.Equal(expected, StorageLogic.InstanceIdOf(path));

    [Fact]
    public void SameId_NeverMatchesNulls()
    {
        Assert.False(StorageLogic.SameId(null, null));
        Assert.False(StorageLogic.SameId("a", null));
        Assert.True(StorageLogic.SameId("A", "a"));
    }

    // ---- PlanAttach ----

    private static StorageLogic.AttachPlan Plan(
        AttachDiskRequest request, int generation = 2, VmState state = VmState.Off, CimInstance[]? storage = null, CimInstance[]? controllers = null) =>
        StorageLogic.PlanAttach(
            state, generation, request, StorageLogic.MapDisks(storage ?? [], controllers ?? [], VmId), storage ?? [], controllers ?? []);

    private static ErrorCode Fails(Action a) => Assert.Throws<HyperWardException>(a).Code;

    [Fact]
    public void PlanAttach_Generation2_DefaultsToScsi_AndNeedsAControllerWhenThereIsNone()
    {
        var plan = Plan(new AttachDiskRequest("a"));
        Assert.Equal("scsi", plan.Kind);
        Assert.Null(plan.Controller);
        Assert.Equal(0, plan.Location);
    }

    [Fact]
    public void PlanAttach_Generation1_DefaultsToIde_OnTheFirstFreeSlotOfTheLowestAddress()
    {
        var c0 = Controller(Ide(0), 5, 0);
        var c1 = Controller(Ide(1), 5, 1);
        // Listed out of order on purpose: Address orders them.
        var plan = Plan(new AttachDiskRequest("a"), generation: 1, controllers: [c1, c0]);
        Assert.Equal("ide", plan.Kind);
        Assert.Same(c0, plan.Controller);
        Assert.Equal(0, plan.Location);
    }

    [Fact]
    public void PlanAttach_ADvdDriveTakesASlotToo()
    {
        var c0 = Controller(Ide(0), 5, 0);
        var dvd = Row(
            "Msvm_StorageAllocationSettingData",
            ("InstanceID", "dvd0"),
            ("ResourceType", (ushort)16),
            ("ResourceSubType", "Microsoft:Hyper-V:Synthetic DVD Drive"),
            ("Parent", PathOf("Msvm_ResourceAllocationSettingData", Ide(0))),
            ("AddressOnParent", "0"));
        var plan = Plan(new AttachDiskRequest("a"), generation: 1, storage: [dvd], controllers: [c0]);
        Assert.Same(c0, plan.Controller);
        Assert.Equal(1, plan.Location);
        Assert.Equal(ErrorCode.InvalidState, Fails(() => Plan(new AttachDiskRequest("a", Location: 0), generation: 1, storage: [dvd], controllers: [c0])));
    }

    [Fact]
    public void PlanAttach_Generation1_SkipsAFullFirstControllerForTheSecond()
    {
        var c0 = Controller(Ide(0), 5, 0);
        var c1 = Controller(Ide(1), 5, 1);
        var storage = new[] { Drive("d0", Ide(0), "0"), Drive("d1", Ide(0), "1") };
        var plan = Plan(new AttachDiskRequest("a"), generation: 1, storage: storage, controllers: [c0, c1]);
        Assert.Same(c1, plan.Controller);
        Assert.Equal(0, plan.Location);
    }

    [Fact]
    public void PlanAttach_PicksTheLowestFreeSlot_NotOnePastTheHighest()
    {
        var c = Controller(Scsi(0), 6, 0);
        var storage = new[] { Drive("d0", Scsi(0), "0"), Drive("d2", Scsi(0), "2") };
        Assert.Equal(1, Plan(new AttachDiskRequest("a"), storage: storage, controllers: [c]).Location);
    }

    [Fact]
    public void PlanAttach_DriveOnAnotherController_DoesNotTakeASlot()
    {
        var c0 = Controller(Scsi(0), 6, 0);
        var c1 = Controller(Scsi(1), 6, 1);
        var storage = new[] { Drive("d0", Scsi(1), "0") };
        var plan = Plan(new AttachDiskRequest("a"), storage: storage, controllers: [c0, c1]);
        Assert.Same(c0, plan.Controller);
        Assert.Equal(0, plan.Location);
    }

    [Fact]
    public void PlanAttach_DriveWithNoController_OrNoAddress_TakesNoSlot()
    {
        var c = Controller(Scsi(0), 6, 0);
        var storage = new[] { Drive("orphan", null, "0"), Drive("noaddr", Scsi(0), null), Drive("junk", Scsi(0), "x") };
        Assert.Equal(0, Plan(new AttachDiskRequest("a"), storage: storage, controllers: [c]).Location);
    }

    [Fact]
    public void PlanAttach_DuplicateSlotsOnOneController_AreTakenOnce()
    {
        var c = Controller(Scsi(0), 6, 0);
        var storage = new[] { Drive("d1", Scsi(0), "0"), Drive("d2", Scsi(0), "0"), Drive("d3", Scsi(0), "1") };
        Assert.Equal(2, Plan(new AttachDiskRequest("a"), storage: storage, controllers: [c]).Location);
    }

    [Fact]
    public void PlanAttach_ControllerWithNoAddress_SortsLast()
    {
        var withAddress = Controller(Scsi(1), 6, 1);
        var without = Controller(Scsi(0), 6, null);
        Assert.Same(withAddress, Plan(new AttachDiskRequest("a"), controllers: [without, withAddress]).Controller);
    }

    [Fact]
    public void PlanAttach_ControllerOfTheOtherKind_IsNotUsed()
    {
        var plan = Plan(new AttachDiskRequest("a", Controller: "scsi"), generation: 1, controllers: [Controller(Ide(0), 5, 0)]);
        Assert.Null(plan.Controller);
    }

    [Fact]
    public void PlanAttach_ExplicitSlot_IsLookedForOnTheFirstControllerOnly()
    {
        var c0 = Controller(Scsi(0), 6, 0);
        var c1 = Controller(Scsi(1), 6, 1);
        var storage = new[] { Drive("d", Scsi(0), "3") };

        Assert.Equal(ErrorCode.InvalidState, Fails(() => Plan(new AttachDiskRequest("a", Location: 3), storage: storage, controllers: [c0, c1])));
        var plan = Plan(new AttachDiskRequest("a", Location: 4), storage: storage, controllers: [c0, c1]);
        Assert.Same(c0, plan.Controller);
        Assert.Equal(4, plan.Location);
    }

    [Fact]
    public void PlanAttach_ExplicitSlotWithNoController_StillPlansANewScsiController()
    {
        var plan = Plan(new AttachDiskRequest("a", Location: 9));
        Assert.Null(plan.Controller);
        Assert.Equal(9, plan.Location);
    }

    [Fact]
    public void PlanAttach_Ide_WithNoController_IsRefused() =>
        Assert.Equal(ErrorCode.InvalidState, Fails(() => Plan(new AttachDiskRequest("a"), generation: 1)));

    [Fact]
    public void PlanAttach_EveryControllerFull_IsRefused()
    {
        var c = Controller(Ide(0), 5, 0);
        var storage = new[] { Drive("d0", Ide(0), "0"), Drive("d1", Ide(0), "1") };
        Assert.Equal(ErrorCode.InvalidState, Fails(() => Plan(new AttachDiskRequest("a"), generation: 1, storage: storage, controllers: [c])));
    }

    [Theory]
    [InlineData("ide", -1)]
    [InlineData("ide", 2)]
    [InlineData("scsi", -1)]
    [InlineData("scsi", 64)]
    public void PlanAttach_SlotOutOfRange_IsInvalidArgument(string controller, int slot) =>
        Assert.Equal(ErrorCode.InvalidArgument, Fails(() => Plan(new AttachDiskRequest("a", Controller: controller, Location: slot))));

    [Theory]
    [InlineData("nvme")]
    [InlineData("SCSI")]
    [InlineData("")]
    public void PlanAttach_UnknownController_IsInvalidArgument(string controller) =>
        Assert.Equal(ErrorCode.InvalidArgument, Fails(() => Plan(new AttachDiskRequest("a", Controller: controller))));

    [Fact]
    public void PlanAttach_PathAlreadyAttached_IsInvalidState_IgnoringCase()
    {
        var storage = new[] { Drive("dr", Scsi(0), "0"), Disk("d", "dr", [@"C:\V\A.vhdx"]) };
        Assert.Equal(
            ErrorCode.InvalidState,
            Fails(() => Plan(new AttachDiskRequest(@"c:\v\a.VHDX"), storage: storage, controllers: [Controller(Scsi(0), 6, 0)])));
    }

    [Fact]
    public void PlanAttach_ReadOnly_IsNotImplemented() =>
        Assert.Equal(ErrorCode.NotImplemented, Fails(() => Plan(new AttachDiskRequest("a", ReadOnly: true))));

    [Theory]
    [InlineData(VmState.Running)]
    [InlineData(VmState.Paused)]
    [InlineData(VmState.Saved)]
    [InlineData(VmState.Transitioning)]
    [InlineData(VmState.Unknown)]
    public void PlanAttach_VmNotOff_IsInvalidState_BeforeAnyOtherCheck(VmState state) =>
        Assert.Equal(ErrorCode.InvalidState, Fails(() => Plan(new AttachDiskRequest("a", Controller: "bogus", ReadOnly: true), state: state)));

    [Fact]
    public void PlanAttach_ChecksRunInOrder_ReadOnlyThenKindThenDuplicateThenRange()
    {
        Assert.Equal(ErrorCode.NotImplemented, Fails(() => Plan(new AttachDiskRequest("a", Controller: "bogus", ReadOnly: true))));
        Assert.Equal(ErrorCode.InvalidArgument, Fails(() => Plan(new AttachDiskRequest("a", Controller: "bogus", Location: 999))));

        var storage = new[] { Drive("dr", Scsi(0), "0"), Disk("d", "dr", ["a"]) };
        Assert.Equal(
            ErrorCode.InvalidState,
            Fails(() => Plan(new AttachDiskRequest("a", Location: 999), storage: storage, controllers: [Controller(Scsi(0), 6, 0)])));
    }

    // ---- Drives are resource settings, media are storage settings (as a host returns them) ----

    [Fact]
    public void DrivesAmongTheResourceSettings_AreJoined_TakeASlot_AndAreDetached()
    {
        var controller = Controller(Scsi(0), 6, 0);
        var drive = Drive("drv", Scsi(0), "0");
        CimInstance[] storage = [Disk("d", "drv", ["a"])];
        CimInstance[] resources = [controller, drive];

        var info = Assert.Single(StorageLogic.MapDisks(storage, resources, VmId));
        Assert.Equal(("scsi", (int?)0), (info.Controller, info.Location));
        Assert.Equal(1, Plan(new AttachDiskRequest("b"), storage: storage, controllers: resources).Location);
        Assert.Same(drive, StorageLogic.PlanDetach(VmState.Off, VmId, "d", storage, resources).Drive);
    }

    [Fact]
    public void ContentsOf_ListsMediaBeforeDrives_OfThatControllerOnly()
    {
        var controller = Controller(Scsi(0), 6, 0);
        var drive0 = Drive("drv0", Scsi(0), "0");
        var drive1 = Drive("drv1", Scsi(0), "1");
        var disk0 = Disk("d0", "drv0", ["a"]);
        CimInstance[] resources = [controller, drive0, drive1, Drive("drv2", Scsi(1), "0")];
        CimInstance[] storage = [disk0, Disk("d2", "drv2", ["c"])];

        Assert.Equal([disk0, drive0, drive1], StorageLogic.ContentsOf(controller, resources, storage));
        Assert.Equal([drive1], StorageLogic.ContentsOf(controller, resources, storage, 1));
        Assert.Empty(StorageLogic.ContentsOf(controller, resources, storage, 5));
    }

    // ---- PlanDetach ----

    [Fact]
    public void PlanDetach_FindsTheDiskAndItsDrive()
    {
        var drive = Drive("dr", Scsi(0), "4");
        var disk = Disk("d", "dr", ["a"]);
        var plan = StorageLogic.PlanDetach(VmState.Off, VmId, "D", [drive, disk], [Controller(Scsi(0), 6, 0)]);
        Assert.Same(disk, plan.Disk);
        Assert.Same(drive, plan.Drive);
        Assert.Equal(new DiskInfo("d", VmId, "a", null, null, "scsi", 4, false), plan.Info);
    }

    [Fact]
    public void PlanDetach_DiskWithNoDrive_HasNullDrive()
    {
        var plan = StorageLogic.PlanDetach(VmState.Off, VmId, "d", [Disk("d", null, ["a"])], []);
        Assert.Null(plan.Drive);
    }

    [Fact]
    public void PlanDetach_UnknownDisk_IsNotFound_EvenWhenTheVmIsRunning() =>
        Assert.Equal(ErrorCode.NotFound, Fails(() => StorageLogic.PlanDetach(VmState.Running, VmId, "ghost", [], [])));

    [Fact]
    public void PlanDetach_DiskWithEmptyHostResource_IsNotFound() =>
        Assert.Equal(ErrorCode.NotFound, Fails(() => StorageLogic.PlanDetach(VmState.Off, VmId, "d", [Disk("d", null, [])], [])));

    [Fact]
    public void PlanDetach_RunningVm_IsInvalidState() =>
        Assert.Equal(ErrorCode.InvalidState, Fails(() => StorageLogic.PlanDetach(VmState.Running, VmId, "d", [Disk("d", null, ["a"])], [])));

    [Fact]
    public void RequireOff_NamesTheStateInTheMessage()
    {
        var ex = Assert.Throws<HyperWardException>(() => StorageLogic.RequireOff(VmState.Saved, "Disks are detached only from"));
        Assert.Equal("Disks are detached only from a VM that is Off, and this one is Saved.", ex.Message);
    }
}
