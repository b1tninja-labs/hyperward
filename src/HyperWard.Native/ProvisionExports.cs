using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>
/// Creating VMs and reading their settings over the C ABI. Creating needs provision and names no
/// VM, so a VM scope refuses it (see docs/provision-design.md). The policy is checked before the
/// request is parsed, then the request's shape and the policy's limits, then the backend.
/// </summary>
public static unsafe partial class Exports
{
    /// <summary>
    /// Creates a VM. requestJson: {"name":"x","generation":2,"memory_mb":2048,"processor_count":2,
    /// "secure_boot":true,"secure_boot_template":"microsoft-windows"}; only name is required, and an
    /// unknown field is refused. The new VM is returned as VmInfo JSON in *outJson (free with hw_free).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_create", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmCreate(byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, null, "create_vm");
        var text = Marshal.PtrToStringUTF8((nint)requestJson) ?? throw new ArgumentException("requestJson must not be null.");
        var request = JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.CreateVmRequest)
            ?? throw new ArgumentException("Empty request.");
        var created = ConfigOperations.CreateVm(policy, s_backend.Value, request);
        *outJson = AllocUtf8(JsonSerializer.Serialize(created, HyperWardJsonContext.Default.VmInfo));
    });

    /// <summary>
    /// Changes a VM's settings. patchJson names only the fields to change, from this list and no other (an unknown field is
    /// refused): {"memory_mb":4096,"processors":2,"secure_boot":true,"secure_boot_template":"microsoft-windows",
    /// "enhanced_session_transport":"hvsocket"}. The settings read back from the host are returned as JSON in *outJson
    /// (free with hw_free); a field the host did not apply is an error, not a success.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_modify", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmModify(byte* vmId, byte* patchJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var vm = ParseId(vmId, "VM id");
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, vm, "vm_modify");
        var patch = JsonSerializer.Deserialize(RequestText(patchJson), HyperWardJsonContext.Default.VmPatch)
            ?? throw new ArgumentException("Empty patch.");
        var after = ConfigOperations.ModifyVm(policy, s_backend.Value, vm, patch);
        *outJson = AllocUtf8(JsonSerializer.Serialize(after, HyperWardJsonContext.Default.VmSettings));
    });

    /// <summary>
    /// Deletes a VM that is Off or Saved. confirmName must be the VM's current name, compared case-sensitively; a mismatch is
    /// INVALID_ARGUMENT and the VM stays. Destructive tier, checked on the VM before it is looked up. Disk files are not deleted.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_delete", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmDelete(byte* vmId, byte* confirmName) => Guard(() =>
    {
        var vm = ParseId(vmId, "VM id");
        ConfigOperations.DeleteVm(CurrentPolicy(), s_backend.Value, vm, Marshal.PtrToStringUTF8((nint)confirmName));
    });

    /// <summary>Reads the host's settings as JSON. Free *outJson with hw_free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_host_get", CallConvs = [typeof(CallConvCdecl)])]
    public static int HostGet(byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var host = ConfigOperations.GetHost(CurrentPolicy(), s_backend.Value);
        *outJson = AllocUtf8(JsonSerializer.Serialize(host, HyperWardJsonContext.Default.HostSettings));
    });

    /// <summary>
    /// Changes the host's enhanced session mode. patchJson: {"enhanced_session_mode":true}. It applies to every VM, so it
    /// names no VM and a VM scope refuses it. The settings read back are returned as JSON in *outJson (free with hw_free).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_host_set", CallConvs = [typeof(CallConvCdecl)])]
    public static int HostSet(byte* patchJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, null, "host_set");
        var patch = JsonSerializer.Deserialize(RequestText(patchJson), HyperWardJsonContext.Default.HostPatch)
            ?? throw new ArgumentException("Empty patch.");
        var after = ConfigOperations.SetHost(policy, s_backend.Value, patch);
        *outJson = AllocUtf8(JsonSerializer.Serialize(after, HyperWardJsonContext.Default.HostSettings));
    });

    /// <summary>Reads one VM's settings as JSON. Free *outJson with hw_free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_get", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmGet(byte* vmId, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var vm = ParseId(vmId, "VM id");
        CurrentPolicy().Require(Tier.Read, vm, "vm_get");
        *outJson = AllocUtf8(JsonSerializer.Serialize(s_backend.Value.GetVmSettings(vm), HyperWardJsonContext.Default.VmSettings));
    });
}
