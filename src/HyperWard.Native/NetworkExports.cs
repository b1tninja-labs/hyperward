using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>
/// Virtual switches and VM network adapters over the C ABI. The checks and their order live in
/// <see cref="NetworkOperations"/>, shared with the broker. An adapter may be connected only to a switch the
/// HYPERWARD_POLICY_SWITCHES list allows, which by default is private switches only.
/// </summary>
public static unsafe partial class Exports
{
    /// <summary>Lists the host's virtual switches as a JSON array. Free *outJson with hw_free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vswitch_list", CallConvs = [typeof(CallConvCdecl)])]
    public static int VswitchList(byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var list = NetworkOperations.ListSwitches(CurrentPolicy(), s_backend.Value);
        *outJson = AllocUtf8(JsonSerializer.Serialize(list, HyperWardJsonContext.Default.IReadOnlyListSwitchInfo));
    });

    /// <summary>
    /// Makes a virtual switch. requestJson: {"name":"lab","type":"private"}; type defaults to private, and unknown
    /// fields are refused. The switch is returned as JSON in *outJson (free with hw_free).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vswitch_create", CallConvs = [typeof(CallConvCdecl)])]
    public static int VswitchCreate(byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, null, "vswitch_create");
        var request = JsonSerializer.Deserialize(RequestText(requestJson), HyperWardJsonContext.Default.CreateSwitchRequest)
            ?? throw new ArgumentException("Empty request.");
        var sw = NetworkOperations.CreateSwitch(policy, s_backend.Value, request);
        *outJson = AllocUtf8(JsonSerializer.Serialize(sw, HyperWardJsonContext.Default.SwitchInfo));
    });

    /// <summary>Deletes a virtual switch. Destructive tier, and refused under a VM scope.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vswitch_delete", CallConvs = [typeof(CallConvCdecl)])]
    public static int VswitchDelete(byte* switchId) => Guard(() =>
        NetworkOperations.DeleteSwitch(CurrentPolicy(), s_backend.Value, ParseId(switchId, "switch id")));

    /// <summary>Lists a VM's network adapters as a JSON array. Free *outJson with hw_free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_nics", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmNics(byte* vmId, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var list = NetworkOperations.ListNics(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"));
        *outJson = AllocUtf8(JsonSerializer.Serialize(list, HyperWardJsonContext.Default.IReadOnlyListNicInfo));
    });

    /// <summary>
    /// Adds an adapter to a powered-off VM. requestJson: {"name":"net0","switch_id":"guid"}; both are optional, and unknown
    /// fields are refused. The adapter is returned as JSON in *outJson (free with hw_free).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_nic_add", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmNicAdd(byte* vmId, byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var vm = ParseId(vmId, "VM id");
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, vm, "vm_nic_add");
        var request = JsonSerializer.Deserialize(RequestText(requestJson), HyperWardJsonContext.Default.AddNicRequest)
            ?? throw new ArgumentException("Empty request.");
        var nic = NetworkOperations.AddNic(policy, s_backend.Value, vm, request);
        *outJson = AllocUtf8(JsonSerializer.Serialize(nic, HyperWardJsonContext.Default.NicInfo));
    });

    /// <summary>Connects an adapter to a switch, or disconnects it when switchId is null.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_nic_connect", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmNicConnect(byte* vmId, byte* nicId, byte* switchId) => Guard(() =>
    {
        var vm = ParseId(vmId, "VM id");
        Guid? sw = switchId == null ? null : ParseId(switchId, "switch id");
        NetworkOperations.ConnectNic(CurrentPolicy(), s_backend.Value, vm, Marshal.PtrToStringUTF8((nint)nicId), sw);
    });

    /// <summary>Removes one adapter (its id from hw_vm_nics) from a powered-off VM.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_nic_remove", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmNicRemove(byte* vmId, byte* nicId) => Guard(() =>
    {
        var vm = ParseId(vmId, "VM id");
        NetworkOperations.RemoveNic(CurrentPolicy(), s_backend.Value, vm, Marshal.PtrToStringUTF8((nint)nicId));
    });
}
