using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>
/// VM checkpoints over the C ABI. Listing needs read; creating and reverting need operate on the
/// VM; deleting needs destructive on the VM. Each checks the policy before the VM is looked up.
/// </summary>
public static unsafe partial class Exports
{
    private static Guid ParseId(byte* text, string what)
    {
        var s = Marshal.PtrToStringUTF8((nint)text) ?? throw new ArgumentException($"{what} must not be null.");
        return Guid.TryParse(s, out var id) ? id : throw new ArgumentException($"Not a {what}: {s}");
    }

    /// <summary>Lists a VM's checkpoints as a JSON array, oldest first. Free *outJson with hw_free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_checkpoint_list", CallConvs = [typeof(CallConvCdecl)])]
    public static int CheckpointList(byte* vmId, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var vm = ParseId(vmId, "VM id");
        CurrentPolicy().Require(Tier.Read, vm, "checkpoint_list");
        var list = s_backend.Value.ListCheckpoints(vm);
        *outJson = AllocUtf8(JsonSerializer.Serialize(list, HyperWardJsonContext.Default.IReadOnlyListCheckpointInfo));
    });

    /// <summary>Takes a checkpoint (name may be null for Hyper-V's default) and returns it as JSON. Free *outJson with hw_free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_checkpoint_create", CallConvs = [typeof(CallConvCdecl)])]
    public static int CheckpointCreate(byte* vmId, byte* name, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var vm = ParseId(vmId, "VM id");
        var text = name == null ? null : Marshal.PtrToStringUTF8((nint)name);
        if (text is { Length: > 100 } || text?.Any(char.IsControl) == true)
        {
            throw new ArgumentException("A checkpoint name is at most 100 characters and has no control characters.");
        }

        CurrentPolicy().Require(Tier.Operate, vm, "checkpoint_create");
        var created = s_backend.Value.CreateCheckpoint(vm, text);
        *outJson = AllocUtf8(JsonSerializer.Serialize(created, HyperWardJsonContext.Default.CheckpointInfo));
    });

    /// <summary>Reverts a VM to one of its checkpoints.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_checkpoint_apply", CallConvs = [typeof(CallConvCdecl)])]
    public static int CheckpointApply(byte* vmId, byte* checkpointId) => Guard(() =>
    {
        var vm = ParseId(vmId, "VM id");
        var checkpoint = ParseId(checkpointId, "checkpoint id");
        CurrentPolicy().Require(Tier.Operate, vm, "checkpoint_apply");
        s_backend.Value.ApplyCheckpoint(vm, checkpoint);
    });

    /// <summary>Deletes one checkpoint of a VM.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_checkpoint_delete", CallConvs = [typeof(CallConvCdecl)])]
    public static int CheckpointDelete(byte* vmId, byte* checkpointId) => Guard(() =>
    {
        var vm = ParseId(vmId, "VM id");
        var checkpoint = ParseId(checkpointId, "checkpoint id");
        CurrentPolicy().Require(Tier.Destructive, vm, "checkpoint_delete");
        s_backend.Value.DeleteCheckpoint(vm, checkpoint);
    });
}
