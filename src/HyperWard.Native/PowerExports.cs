using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>VM power operations over the C ABI.</summary>
public static unsafe partial class Exports
{
    /// <summary>
    /// Performs a power action (start, shutdown, turn_off, save, pause, resume, reset) on the VM whose
    /// id is the UTF-8 GUID string vmId, and waits for it to finish. Needs the operate tier on that VM.
    /// The policy is checked before the VM is looked up, so a denied caller learns nothing about it.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_power", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmPower(byte* vmId, byte* action) => Guard(() =>
    {
        var idText = Marshal.PtrToStringUTF8((nint)vmId) ?? throw new ArgumentException("vmId must not be null.");
        var actionText = Marshal.PtrToStringUTF8((nint)action) ?? throw new ArgumentException("action must not be null.");
        if (!Guid.TryParse(idText, out var id))
        {
            throw new ArgumentException($"Not a VM id: {idText}");
        }

        if (!PowerActionNames.TryParse(actionText, out var parsed))
        {
            throw new ArgumentException($"Unknown power action '{actionText}'. Known: {PowerActionNames.Known}.");
        }

        CurrentPolicy().Require(Tier.Operate, id, PowerActionNames.ToName(parsed));
        s_backend.Value.SetPower(id, parsed);
    });
}
