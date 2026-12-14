using System.Text.Json.Nodes;
using HyperWard.Core;

namespace HyperWard.Broker.Client;

/// <summary>
/// Virtual DVD drives. Every change takes an optional <c>expect_state</c>: the broker changes nothing and answers
/// <see cref="ErrorCode.InvalidState"/> unless the VM is in that state when it gets the request.
/// </summary>
public sealed partial class BrokerClient
{
    /// <summary>A VM's DVD drives and what is in them (<c>read</c>).</summary>
    public async Task<IReadOnlyList<DvdDriveInfo>> ListVmDvdDrivesAsync(Guid vm, CancellationToken cancel = default) =>
        Decode(await Run("list_vm_dvd_drives", cancel, vm: vm).ConfigureAwait(false), HyperWardJsonContext.Default.IReadOnlyListDvdDriveInfo);

    /// <summary>Adds an empty DVD drive to a powered-off VM (<c>provision</c>).</summary>
    public async Task<DvdDriveInfo> AddVmDvdDriveAsync(Guid vm, AddDvdDriveRequest request, VmState? expectState = null, CancellationToken cancel = default) =>
        Decode(
            await SendDvd("add_vm_dvd_drive", vm, null, Encode(request, HyperWardJsonContext.Default.AddDvdDriveRequest), expectState, cancel).ConfigureAwait(false),
            HyperWardJsonContext.Default.DvdDriveInfo);

    /// <summary>Puts an ISO into an empty drive of a powered-off VM (<c>provision</c>). The guest can read the whole file.</summary>
    public async Task<DvdDriveInfo> InsertVmDvdAsync(Guid vm, string driveId, InsertIsoRequest request, VmState? expectState = null, CancellationToken cancel = default) =>
        Decode(
            await SendDvd("insert_vm_dvd", vm, driveId, Encode(request, HyperWardJsonContext.Default.InsertIsoRequest), expectState, cancel).ConfigureAwait(false),
            HyperWardJsonContext.Default.DvdDriveInfo);

    /// <summary>Takes the ISO out of a drive of a powered-off VM (<c>provision</c>).</summary>
    public async Task<DvdDriveInfo> EjectVmDvdAsync(Guid vm, string driveId, VmState? expectState = null, CancellationToken cancel = default) =>
        Decode(await SendDvd("eject_vm_dvd", vm, driveId, null, expectState, cancel).ConfigureAwait(false), HyperWardJsonContext.Default.DvdDriveInfo);

    /// <summary>Removes a DVD drive, with anything in it, from a powered-off VM (<c>provision</c>).</summary>
    public Task RemoveVmDvdDriveAsync(Guid vm, string driveId, VmState? expectState = null, CancellationToken cancel = default) =>
        SendDvd("remove_vm_dvd_drive", vm, driveId, null, expectState, cancel);

    private Task<JsonNode?> SendDvd(string op, Guid vm, string? driveId, JsonNode? body, VmState? expectState, CancellationToken cancel)
    {
        var request = new JsonObject { ["op"] = op, ["vm"] = vm.ToString() };
        if (driveId is not null)
        {
            request["drive"] = driveId;
        }

        if (body is not null)
        {
            request["request"] = body.DeepClone();
        }

        if (expectState is { } state)
        {
            request["expect_state"] = state.ToString();
        }

        return SendAsync(request, cancel);
    }
}
