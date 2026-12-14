using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>A VM's screen thumbnail over the C ABI. The checks live in <see cref="ThumbnailOperations"/>, shared with the broker.</summary>
public static unsafe partial class Exports
{
    /// <summary>
    /// Takes a thumbnail of a VM's screen (read tier). width and height are pixels, 1 to 640 and 1 to 480; pass 0 for the
    /// default (320 by 240). The result is JSON {vm_id,width,height,format:"png",data:base64} in *outJson (free with hw_free).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_thumbnail", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmThumbnail(byte* vmId, int width, int height, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var info = ThumbnailOperations.Get(
            CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"), width == 0 ? null : width, height == 0 ? null : height);
        *outJson = AllocUtf8(JsonSerializer.Serialize(info, HyperWardJsonContext.Default.ThumbnailInfo));
    });
}
