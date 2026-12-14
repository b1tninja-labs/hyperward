using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;
using static HyperWard.Core.Tests.WmiStorageLogicTests;

namespace HyperWard.Core.Tests;

/// <summary>
/// What the real backend's import reports for a planned system, on hand-made rows (no Hyper-V), and that the report feeds the
/// fail-closed <c>TransferOperations.CheckPlan</c> so a planned system that breaks a rule is refused and one that keeps them passes.
/// </summary>
public sealed class WmiImportLogicTests : IDisposable
{
    private const string PlanId = "6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77";
    private static readonly Guid Sw = Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb");

    private readonly string _base = TestTemp.NewPath("hw-imp");
    private readonly string _root;

    public WmiImportLogicTests()
    {
        _root = Path.Combine(_base, "root");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_base);
        }
        catch (IOException)
        {
        }
    }

    private static CimInstance Memory(ulong mb) => Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", mb));

    private static CimInstance Cpu(ulong n) => Row("Msvm_ProcessorSettingData", ("InstanceID", "p"), ("VirtualQuantity", n));

    private static CimInstance Disk(string path) =>
        Row("Msvm_StorageAllocationSettingData", ("InstanceID", "d" + path), ("ResourceSubType", StorageLogic.DiskSubType), ("HostResource", new[] { path }));

    private static CimInstance Nic(string? host) =>
        Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "n"), ("HostResource", host is null ? new string[0] : new[] { host }));

    private static string SwitchPath(Guid id) =>
        $"\\\\HOST\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.CreationClassName=\"Msvm_VirtualEthernetSwitch\",Name=\"{id:D}\"";

    private static ImportPlan Plan(params CimInstance[] settings) => ImportLogic.Interpret(PlanId, "vm", settings, []);

    // ---- Interpret ----

    [Fact]
    public void AFullDefinitionIsReportedWithItsPathsMemoryProcessorsAndSwitches()
    {
        var plan = Plan(Memory(2048), Cpu(2), Disk(@"C:\vm\a.vhdx"), Disk(@"C:\vm\b.vhdx"), Nic(SwitchPath(Sw)), Nic(null));
        Assert.True(plan.Reported);
        Assert.Equal(PlanId, plan.PlanId);
        Assert.Equal([@"C:\vm\a.vhdx", @"C:\vm\b.vhdx"], plan.StoragePaths);
        Assert.Equal(2048, plan.MemoryMb);
        Assert.Equal(2, plan.Processors);
        Assert.Equal([Sw], plan.SwitchIds);
    }

    [Fact]
    public void WithoutAMemoryOrProcessorSettingThePlanIsNotReported()
    {
        Assert.False(Plan(Cpu(1), Disk(@"C:\vm\a.vhdx")).Reported);
        Assert.False(Plan(Memory(512)).Reported);
        Assert.False(Plan().Reported);
    }

    [Fact]
    public void MemoryAndProcessorsFromASnapshotAloneDoNotMakeAReport()
    {
        var plan = ImportLogic.Interpret(PlanId, "vm", [], [Memory(512), Cpu(1)]);
        Assert.False(plan.Reported);
    }

    [Fact]
    public void ASnapshotsDisksAreCheckedAndItsLargerMemoryWins()
    {
        var plan = ImportLogic.Interpret(PlanId, "vm", [Memory(1024), Cpu(1)], [Memory(65536), Disk(@"C:\vm\snap.avhdx")]);
        Assert.True(plan.Reported);
        Assert.Equal(65536, plan.MemoryMb);
        Assert.Equal([@"C:\vm\snap.avhdx"], plan.StoragePaths);
    }

    [Theory]
    [InlineData(@"\\.\root\virtualization\v2:Msvm_ExternalEthernetPort.DeviceID=""Microsoft:abc""")]
    [InlineData("anything else")]
    public void AnAdapterOnAnythingButAVirtualSwitchIsRefused(string host)
    {
        var e = Assert.Throws<HyperWardException>(() => Plan(Memory(1), Cpu(1), Nic(host)));
        Assert.Equal(ErrorCode.PolicyDenied, e.Code);
    }

    [Fact]
    public void ASerialPortOnAHostPipeIsRefusedAndAnEmptyOneIsNot()
    {
        var pipe = Row("Msvm_SerialPortSettingData", ("InstanceID", "s"), ("Connection", new[] { @"\\.\pipe\host" }));
        Assert.Equal(ErrorCode.PolicyDenied, Assert.Throws<HyperWardException>(() => Plan(Memory(1), Cpu(1), pipe)).Code);

        var empty = Row("Msvm_SerialPortSettingData", ("InstanceID", "s"), ("Connection", new[] { "" }));
        Assert.True(Plan(Memory(1), Cpu(1), empty).Reported);
    }

    [Theory]
    [InlineData("Msvm_PciExpressSettingData")]
    [InlineData("Msvm_FibreChannelPortSettingData")]
    [InlineData("Msvm_PartitionableGpuSettingData")]
    public void ClassesThatHandTheGuestPartOfTheHostAreRefused(string className)
    {
        var e = Assert.Throws<HyperWardException>(() => Plan(Memory(1), Cpu(1), Row(className, ("InstanceID", "x"))));
        Assert.Equal(ErrorCode.PolicyDenied, e.Code);
    }

    [Fact]
    public void AHostResourceOfAnUnreadableShapeIsRefusedNotIgnored()
    {
        var odd = Row("Msvm_StorageAllocationSettingData", ("InstanceID", "d"), ("HostResource", 5));
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => Plan(Memory(1), Cpu(1), odd)).Code);
    }

    [Fact]
    public void AnUnreadableQuantityIsRefused()
    {
        var bad = Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", "lots"));
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => Plan(bad, Cpu(1))).Code);
        var none = Row("Msvm_MemorySettingData", ("InstanceID", "m"));
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => Plan(none, Cpu(1))).Code);
    }

    [Fact]
    public void OtherSettingsAreIgnored()
    {
        var controller = Controller("c", StorageLogic.ResourceTypeScsi, 0);
        var plan = Plan(Memory(1), Cpu(1), controller, Row("Msvm_VideoSettingData", ("InstanceID", "v")));
        Assert.True(plan.Reported);
        Assert.Empty(plan.StoragePaths);
    }

    // ---- The plan feeds CheckPlan ----

    private Policy Policy_() => Policy.Parse("read,provision", null, null, _root);

    private static void CheckPlan(Policy policy, ImportPlan plan) =>
        TransferOperations.CheckPlan(policy, new InMemoryBackend([]), plan, NoVhdInspector.Instance);

    [Fact]
    public void ADefinitionWithNoDisksInsideTheLimitsPasses() =>
        CheckPlan(Policy_(), Plan(Memory(1024), Cpu(2), Nic(null)));

    [Fact]
    public void ADiskOutsideTheRootsIsRefusedByCheckPlan()
    {
        var e = Assert.Throws<HyperWardException>(() => CheckPlan(Policy_(), Plan(Memory(1024), Cpu(1), Disk(Path.Combine(_base, "elsewhere", "x.vhdx")))));
        Assert.Equal(ErrorCode.PolicyDenied, e.Code);
    }

    [Fact]
    public void AnExistingDiskInsideTheRootsIsHeldToTheExistingDiskGate()
    {
        var path = Path.Combine(_root, "old.vhdx");
        File.WriteAllBytes(path, [0]);
        var e = Assert.Throws<HyperWardException>(() => CheckPlan(Policy_(), Plan(Memory(1024), Cpu(1), Disk(path))));
        Assert.Equal(ErrorCode.PolicyDenied, e.Code);
        Assert.Contains("not made by this process", e.Message);
    }

    [Fact]
    public void MemoryProcessorsAndSwitchesAreHeldToTheLimits()
    {
        Assert.Equal(ErrorCode.PolicyDenied, Assert.Throws<HyperWardException>(() => CheckPlan(Policy_(), Plan(Memory(1 << 20), Cpu(1)))).Code);
        Assert.Equal(ErrorCode.PolicyDenied, Assert.Throws<HyperWardException>(() => CheckPlan(Policy_(), Plan(Memory(1024), Cpu(512)))).Code);
    }

    [Fact]
    public void AnUnreportedPlanIsRefusedByCheckPlan()
    {
        var e = Assert.Throws<HyperWardException>(() => CheckPlan(Policy_(), Plan(Memory(1024))));
        Assert.Equal(ErrorCode.BackendFailure, e.Code);
    }

    // ---- Plan identity ----

    [Theory]
    [InlineData(PlanId, true)]
    [InlineData("6F9C1A52-7D1E-4B6A-9A3F-0C2D8E4B1A77", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("x' OR Name LIKE '%", false)]
    [InlineData("6f9c1a527d1e4b6a9a3f0c2d8e4b1a77", false)]
    public void OnlyAGuidIsAPlanHandle(string? text, bool expected) => Assert.Equal(expected, ImportLogic.IsPlanId(text));

    [Fact]
    public void ThePlannedSystemIsTheOutputReferenceThenTheJobThenTheOnlyNewOne()
    {
        const string other = "11111111-1111-1111-1111-111111111111";
        Assert.Equal(PlanId, WmiBackend.FirstPlanId(PlanId, other, [other]));
        Assert.Equal(other, WmiBackend.FirstPlanId(null, other, [PlanId]));
        Assert.Equal(PlanId, WmiBackend.FirstPlanId(null, null, [PlanId]));
        Assert.Null(WmiBackend.FirstPlanId(null, null, [PlanId, other]));
        Assert.Null(WmiBackend.FirstPlanId(null, null, []));
        Assert.Null(WmiBackend.FirstPlanId("not a guid", null, []));
    }

    [Fact]
    public void ARealizeOrDiscardOfAPlanThisProcessDidNotMakeTouchesNothing()
    {
        var backend = new WmiBackend();
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => backend.RealizeImport(PlanId)).Code);
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => backend.RealizeImport("x' OR 1=1 --")).Code);
        backend.DiscardImport(PlanId);
        backend.DiscardImport("not a guid");
    }
}
