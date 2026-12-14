using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>
/// Exporting and importing VMs over the C ABI. Both need provision; an import names no VM, so a VM scope refuses it. The
/// checks live in <see cref="TransferOperations"/>, shared with the broker.
/// </summary>
public static unsafe partial class Exports
{
    /// <summary>
    /// Exports a VM that is Off or Saved. requestJson: {"directory":"C:\\exports\\vm1","copy_storage":true,
    /// "include_checkpoints":false}; only directory is required, it must be inside the policy's directories and must not
    /// exist, and an unknown field is refused. The result is ExportInfo JSON in *outJson (free with hw_free);
    /// its "definition_path" is the definition file hw_vm_import takes, or null when that could not be told for certain.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_export", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmExport(byte* vmId, byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var vm = ParseId(vmId, "VM id");
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, vm, "vm_export");
        var request = JsonSerializer.Deserialize(RequestText(requestJson), HyperWardJsonContext.Default.ExportRequest)
            ?? throw new ArgumentException("Empty request.");
        var info = TransferOperations.Export(policy, s_backend.Value, vm, request);
        *outJson = AllocUtf8(JsonSerializer.Serialize(info, HyperWardJsonContext.Default.ExportInfo));
    });

    /// <summary>
    /// Imports a VM from an exported definition, always with a new id. requestJson: {"definition_path":"C:\\exports\\vm1\\x.xml",
    /// "snapshot_folder":null}. The files the definition would attach are checked against the policy's directories before the
    /// VM is made real. The new VM is returned as VmInfo JSON in *outJson (free with hw_free).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_import", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmImport(byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, null, "vm_import");
        var request = JsonSerializer.Deserialize(RequestText(requestJson), HyperWardJsonContext.Default.ImportRequest)
            ?? throw new ArgumentException("Empty request.");
        var created = TransferOperations.Import(policy, s_backend.Value, request, VhdInspector);
        *outJson = AllocUtf8(JsonSerializer.Serialize(created, HyperWardJsonContext.Default.VmInfo));
    });
}
