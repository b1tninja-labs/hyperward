using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>The guest integration service operations over the C ABI. The checks live in <see cref="GuestServiceOperations"/>, shared with the broker.</summary>
public static unsafe partial class Exports
{
    /// <summary>
    /// What a VM's guest publishes through its data exchange service (read tier). The result is JSON
    /// {vm_id,reporting,os,items,truncated} in *outJson (free with hw_free). Every name and value is untrusted guest text.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_guest_info", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmGuestInfo(byte* vmId, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var info = GuestServiceOperations.GetInfo(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"));
        *outJson = AllocUtf8(JsonSerializer.Serialize(info, HyperWardJsonContext.Default.GuestInfo));
    });

    /// <summary>
    /// Copies a host file into a running VM (guest-exec tier). requestJson is {source,destination,overwrite,create_directories}.
    /// The result is JSON {vm_id,source,destination,bytes} in *outJson (free with hw_free).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_copy_file_to_guest", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmCopyFileToGuest(byte* vmId, byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null || requestJson == null)
        {
            throw new ArgumentException("requestJson and outJson must not be null.");
        }

        *outJson = null;
        var request = JsonSerializer.Deserialize(RequestText(requestJson), HyperWardJsonContext.Default.GuestCopyRequest)
            ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request is a JSON object.");
        var info = GuestServiceOperations.CopyFile(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"), request);
        *outJson = AllocUtf8(JsonSerializer.Serialize(info, HyperWardJsonContext.Default.GuestCopyInfo));
    });
}
