using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public class PowerTests
{
    private static readonly Guid Id = Guid.Parse("00000000-0000-0000-0000-00000000000a");

    private static InMemoryBackend Backend(VmState state) => new([new VmInfo(Id, "vm", state, 2, 512, 99)]);

    [Theory]
    [InlineData(VmState.Off, PowerAction.Start, VmState.Running)]
    [InlineData(VmState.Saved, PowerAction.Start, VmState.Running)]
    [InlineData(VmState.Running, PowerAction.Shutdown, VmState.Off)]
    [InlineData(VmState.Running, PowerAction.TurnOff, VmState.Off)]
    [InlineData(VmState.Paused, PowerAction.TurnOff, VmState.Off)]
    [InlineData(VmState.Running, PowerAction.Save, VmState.Saved)]
    [InlineData(VmState.Running, PowerAction.Pause, VmState.Paused)]
    [InlineData(VmState.Paused, PowerAction.Resume, VmState.Running)]
    [InlineData(VmState.Running, PowerAction.Reset, VmState.Running)]
    public void ValidTransitions(VmState from, PowerAction action, VmState to)
    {
        var backend = Backend(from);
        backend.SetPower(Id, action);
        Assert.Equal(to, backend.ListVms()[0].State);
    }

    [Theory]
    [InlineData(VmState.Running, PowerAction.Start)]
    [InlineData(VmState.Off, PowerAction.Pause)]
    [InlineData(VmState.Off, PowerAction.TurnOff)]
    [InlineData(VmState.Saved, PowerAction.Resume)]
    [InlineData(VmState.Paused, PowerAction.Reset)]
    public void InvalidTransitionsAreInvalidStateAndChangeNothing(VmState from, PowerAction action)
    {
        var backend = Backend(from);
        var ex = Assert.Throws<HyperWardException>(() => backend.SetPower(Id, action));
        Assert.Equal(ErrorCode.InvalidState, ex.Code);
        Assert.Equal(from, backend.ListVms()[0].State);
    }

    [Fact]
    public void UnknownVmIsNotFound()
    {
        var ex = Assert.Throws<HyperWardException>(() => Backend(VmState.Off).SetPower(Guid.NewGuid(), PowerAction.Start));
        Assert.Equal(ErrorCode.NotFound, ex.Code);
    }

    [Theory]
    [InlineData("start", PowerAction.Start)]
    [InlineData("turn_off", PowerAction.TurnOff)]
    [InlineData("Turn-Off", PowerAction.TurnOff)]
    [InlineData("TURNOFF", PowerAction.TurnOff)]
    public void NamesParse(string text, PowerAction expected)
    {
        Assert.True(PowerActionNames.TryParse(text, out var action));
        Assert.Equal(expected, action);
        Assert.True(PowerActionNames.TryParse(PowerActionNames.ToName(expected), out var roundTrip));
        Assert.Equal(expected, roundTrip);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("explode")]
    public void UnknownNamesDoNotParse(string? text) => Assert.False(PowerActionNames.TryParse(text, out _));
}

public class CheckpointTests
{
    private static readonly Guid Id = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private static InMemoryBackend Backend() =>
        new([new VmInfo(Id, "vm", VmState.Running, 2, 512, 99), new VmInfo(Other, "other", VmState.Off, 2, 0, 0)]);

    [Fact]
    public void CreateListAndChainParents()
    {
        var b = Backend();
        var first = b.CreateCheckpoint(Id, "first");
        var second = b.CreateCheckpoint(Id, null);
        Assert.Equal("first", first.Name);
        Assert.Null(first.ParentId);
        Assert.Equal(first.Id, second.ParentId);
        Assert.Equal([first.Id, second.Id], b.ListCheckpoints(Id).Select(c => c.Id));
        Assert.Empty(b.ListCheckpoints(Other));
    }

    [Fact]
    public void ApplyRestoresTheStateTheCheckpointWasTakenIn()
    {
        var b = Backend();
        var cp = b.CreateCheckpoint(Id, "running");
        b.SetPower(Id, PowerAction.TurnOff);
        b.ApplyCheckpoint(Id, cp.Id);
        Assert.Equal(VmState.Running, b.ListVms().First(v => v.Id == Id).State);
    }

    [Fact]
    public void DeleteRelinksTheChildToTheDeletedOnesParent()
    {
        var b = Backend();
        var a = b.CreateCheckpoint(Id, "a");
        var mid = b.CreateCheckpoint(Id, "b");
        var c = b.CreateCheckpoint(Id, "c");
        b.DeleteCheckpoint(Id, mid.Id);
        var left = b.ListCheckpoints(Id);
        Assert.Equal([a.Id, c.Id], left.Select(x => x.Id));
        Assert.Equal(a.Id, left[1].ParentId);
    }

    [Fact]
    public void ACheckpointOfAnotherVmIsNotFound()
    {
        var b = Backend();
        var cp = b.CreateCheckpoint(Id, "mine");
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => b.ApplyCheckpoint(Other, cp.Id)).Code);
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => b.DeleteCheckpoint(Other, cp.Id)).Code);
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => b.ListCheckpoints(Guid.NewGuid())).Code);
        Assert.Single(b.ListCheckpoints(Id));
    }
}
