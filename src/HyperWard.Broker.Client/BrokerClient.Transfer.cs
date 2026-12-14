using HyperWard.Core;

namespace HyperWard.Broker.Client;

public sealed partial class BrokerClient
{
    /// <summary><see cref="ExportVmAsync(Guid, ExportRequest, CancellationToken)"/> that also requires the VM to be in <paramref name="expectState"/>.</summary>
    public async Task<ExportInfo> ExportVmAsync(Guid vm, ExportRequest request, VmState expectState, CancellationToken cancel = default)
    {
        var message = new System.Text.Json.Nodes.JsonObject
        {
            ["op"] = "export_vm",
            ["vm"] = vm.ToString(),
            ["request"] = Encode(request, HyperWardJsonContext.Default.ExportRequest),
            ["expect_state"] = expectState.ToString(),
        };
        return Decode(await SendAsync(message, cancel).ConfigureAwait(false), HyperWardJsonContext.Default.ExportInfo);
    }
}
