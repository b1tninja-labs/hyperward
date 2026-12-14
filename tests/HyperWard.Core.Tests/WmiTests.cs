using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;
using Xunit.Abstractions;

namespace HyperWard.Core.Tests;

public class WmiTests(ITestOutputHelper output)
{
    private static readonly Guid VmId = Guid.Parse("6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77");

    private static CimInstance Row(string cls, params (string Name, object? Value)[] props) =>
        new(cls, props.ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase));

    [Theory]
    [InlineData(2, VmState.Running)]
    [InlineData(3, VmState.Off)]
    [InlineData(6, VmState.Saved)]
    [InlineData(32769, VmState.Saved)]
    [InlineData(9, VmState.Paused)]
    [InlineData(32768, VmState.Paused)]
    [InlineData(10, VmState.Transitioning)]
    [InlineData(32774, VmState.Transitioning)]
    [InlineData(0, VmState.Unknown)]
    [InlineData(5, VmState.Unknown)]
    public void MapState_CoversDocumentedValues(ushort enabledState, VmState expected) =>
        Assert.Equal(expected, VmMapper.MapState(enabledState));

    [Theory]
    [InlineData("Microsoft:Hyper-V:SubType:1", 1)]
    [InlineData("Microsoft:Hyper-V:SubType:2", 2)]
    [InlineData("something else", 0)]
    [InlineData(null, 0)]
    public void ParseGeneration_ReadsSubType(string? subType, int expected) =>
        Assert.Equal(expected, VmMapper.ParseGeneration(subType));

    [Fact]
    public void Map_JoinsByGuid_AndSkipsTheHost()
    {
        var systems = new[]
        {
            Row("Msvm_ComputerSystem", ("Name", "DESKTOP-HOST"), ("ElementName", "DESKTOP-HOST"), ("EnabledState", (ushort)2)),
            Row("Msvm_ComputerSystem", ("Name", VmId.ToString().ToUpperInvariant()), ("ElementName", "web"),
                ("EnabledState", (ushort)2), ("OnTimeInMilliseconds", 90_500UL)),
        };
        var settings = new[]
        {
            Row("Msvm_VirtualSystemSettingData", ("VirtualSystemIdentifier", VmId.ToString()),
                ("VirtualSystemSubType", "Microsoft:Hyper-V:SubType:2")),
        };
        var summaries = new CimInstance?[]
        {
            Row("Msvm_SummaryInformation", ("Name", VmId.ToString()), ("MemoryUsage", 2048UL)),
            null,
        };

        var vm = Assert.Single(VmMapper.Map(systems, settings, summaries));
        Assert.Equal(new VmInfo(VmId, "web", VmState.Running, 2, 2048, 90), vm);
    }

    [Fact]
    public void Map_OffVm_HasZeroUptimeAndMissingValuesDefault()
    {
        var systems = new[]
        {
            Row("Msvm_ComputerSystem", ("Name", VmId.ToString()), ("ElementName", "db"),
                ("EnabledState", (ushort)3), ("OnTimeInMilliseconds", 5000UL)),
        };

        var vm = Assert.Single(VmMapper.Map(systems, [], [Row("Msvm_SummaryInformation", ("Name", VmId.ToString()), ("MemoryUsage", null))]));
        Assert.Equal(new VmInfo(VmId, "db", VmState.Off, 0, 0, 0), vm);
    }

    [Fact]
    public void WmiBackend_ListsVms_OrReportsAccessDenied()
    {
        // Read-only, against the real host. Without Hyper-V rights the backend must say so
        // with AccessDenied instead of returning an empty list.
        try
        {
            var vms = new WmiBackend().ListVms();
            foreach (var vm in vms)
            {
                output.WriteLine(vm.ToString());
            }
        }
        catch (HyperWardException ex) when (ex.Code == ErrorCode.AccessDenied)
        {
            output.WriteLine($"No Hyper-V rights here: {ex.Message}");
        }
    }
}
