using System.Security.Principal;
using System.Text.Json;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The definition file of an export through the broker's reply and the typed client, on a real pipe.</summary>
public sealed class ExportDefinitionBrokerTests : IAsyncLifetime
{
    private readonly string _pipe = "hw-xd-" + Guid.NewGuid().ToString("N");
    private readonly string _dir = TestTemp.NewPath("hw-xd");
    private readonly CancellationTokenSource _stop = new();
    private readonly InMemoryBackend _backend = new([]);
    private Task _server = Task.CompletedTask;

    private string Exports => Path.Combine(_dir, "exports");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(Exports);
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var json = $$"""{"callers":[{"sid":"{{sid}}","tiers":["read","provision"],"export_paths":{{JsonSerializer.Serialize(Exports)}}}]}""";
        var server = new BrokerServer(_pipe, _backend, BrokerConfig.Parse(json));
        _server = Task.Run(() => server.RunAsync(_stop.Token));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAny(_server, Task.Delay(2000));
        _stop.Dispose();
        TestTemp.Delete(_dir);
    }

    [Fact]
    public async Task TheTypedClientReadsTheDefinitionPathAndItsAbsence()
    {
        await using var client = await BrokerClient.ConnectAsync(new BrokerClientOptions(_pipe));
        var vm = _backend.CreateVm(new CreateVmRequest("src"));

        var one = Path.Combine(Exports, "one");
        var named = await client.ExportVmAsync(vm.Id, new ExportRequest(one));
        Assert.Equal(Path.Combine(one, "Virtual Machines", $"{vm.Id}.vmcx"), named.DefinitionPath);

        _backend.ExportDefinitionUnknown = true;
        var guarded = await client.ExportVmAsync(vm.Id, new ExportRequest(Path.Combine(Exports, "two")), VmState.Off);
        Assert.Null(guarded.DefinitionPath);
    }
}
