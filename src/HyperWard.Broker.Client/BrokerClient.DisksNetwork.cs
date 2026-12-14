using System.Text.Json.Nodes;
using HyperWard.Core;

namespace HyperWard.Broker.Client;

/// <summary>
/// The disk and adapter changes with the <c>expect_state</c> precondition: the broker changes nothing and answers
/// <see cref="ErrorCode.InvalidState"/> unless the VM is in the given state when it gets the request.
/// </summary>
public sealed partial class BrokerClient
{
    /// <summary><see cref="AttachVmDiskAsync(Guid, AttachDiskRequest, CancellationToken)"/> with <c>expect_state</c>.</summary>
    public async Task<DiskInfo> AttachVmDiskAsync(Guid vm, AttachDiskRequest request, VmState expectState, CancellationToken cancel = default) =>
        Decode(
            await SendExpecting("attach_vm_disk", vm, expectState, "request", Encode(request, HyperWardJsonContext.Default.AttachDiskRequest), cancel).ConfigureAwait(false),
            HyperWardJsonContext.Default.DiskInfo);

    /// <summary><see cref="DetachVmDiskAsync(Guid, string, CancellationToken)"/> with <c>expect_state</c>.</summary>
    public Task DetachVmDiskAsync(Guid vm, string diskId, VmState expectState, CancellationToken cancel = default) =>
        SendExpecting("detach_vm_disk", vm, expectState, "disk", diskId, cancel);

    /// <summary><see cref="AddVmNicAsync(Guid, AddNicRequest, CancellationToken)"/> with <c>expect_state</c>.</summary>
    public async Task<NicInfo> AddVmNicAsync(Guid vm, AddNicRequest request, VmState expectState, CancellationToken cancel = default) =>
        Decode(
            await SendExpecting("add_vm_nic", vm, expectState, "request", Encode(request, HyperWardJsonContext.Default.AddNicRequest), cancel).ConfigureAwait(false),
            HyperWardJsonContext.Default.NicInfo);

    /// <summary><see cref="ConnectVmNicAsync(Guid, string, Guid?, CancellationToken)"/> with <c>expect_state</c>.</summary>
    public Task ConnectVmNicAsync(Guid vm, string nicId, Guid? switchId, VmState expectState, CancellationToken cancel = default) =>
        SendAsync(
            new JsonObject
            {
                ["op"] = "connect_vm_nic",
                ["vm"] = vm.ToString(),
                ["nic"] = nicId,
                // Present and null disconnects; the broker refuses a missing field.
                ["switch"] = switchId?.ToString(),
                ["expect_state"] = expectState.ToString(),
            },
            cancel);

    /// <summary><see cref="RemoveVmNicAsync(Guid, string, CancellationToken)"/> with <c>expect_state</c>.</summary>
    public Task RemoveVmNicAsync(Guid vm, string nicId, VmState expectState, CancellationToken cancel = default) =>
        SendExpecting("remove_vm_nic", vm, expectState, "nic", nicId, cancel);

    private Task<JsonNode?> SendExpecting(string op, Guid vm, VmState expectState, string field, JsonNode value, CancellationToken cancel) =>
        SendAsync(new JsonObject { ["op"] = op, ["vm"] = vm.ToString(), [field] = value, ["expect_state"] = expectState.ToString() }, cancel);
}
