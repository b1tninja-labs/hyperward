using System.Text.Json;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public class CoreTests
{
    private static readonly VmInfo Sample =
        new(Guid.Parse("00000000-0000-0000-0000-000000000001"), "fake-vm", VmState.Running, 2, 2048, 60);

    [Fact]
    public void InMemoryBackend_ReturnsItsVms()
    {
        var backend = new InMemoryBackend([Sample]);
        Assert.Equal([Sample], backend.ListVms());
    }

    [Fact]
    public void Json_UsesSnakeCaseAndStringStates()
    {
        // The Python binding depends on this exact shape.
        var json = JsonSerializer.Serialize(
            (IReadOnlyList<VmInfo>)[Sample], HyperWardJsonContext.Default.IReadOnlyListVmInfo);

        Assert.Equal(
            """[{"id":"00000000-0000-0000-0000-000000000001","name":"fake-vm","state":"Running","generation":2,"memory_assigned_mb":2048,"uptime_seconds":60}]""",
            json);
    }
}
