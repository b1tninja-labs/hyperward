using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>
/// Virtual disks over the C ABI. The checks and their order live in <see cref="DiskOperations"/>, shared with the broker.
/// Paths must be inside the directories in HYPERWARD_POLICY_PATHS, so with that unset every one of these is refused.
/// </summary>
public static unsafe partial class Exports
{
    /// <summary>Reads an existing disk's parent chain before it is attached. With HYPERWARD_VHDKIT_CLI set it runs that CLI (see <see cref="CliVhdInspector"/>); otherwise it reads nothing (see <see cref="NoVhdInspector"/>). An embedding may set this before the first call.</summary>
    internal static IVhdInspector VhdInspector { get; set; } = CliVhdInspector.FromEnvironment();

    private static string RequestText(byte* requestJson) =>
        Marshal.PtrToStringUTF8((nint)requestJson) ?? throw new ArgumentException("requestJson must not be null.");

    /// <summary>
    /// Makes a virtual disk file. requestJson: {"path":"C:\\vm\\a.vhdx","size_gb":10,"kind":"dynamic"}; unknown fields
    /// are refused. The disk is returned as JSON in *outJson (free with hw_free).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vhd_create", CallConvs = [typeof(CallConvCdecl)])]
    public static int VhdCreate(byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, null, "vhd_create");
        var request = JsonSerializer.Deserialize(RequestText(requestJson), HyperWardJsonContext.Default.CreateVhdRequest)
            ?? throw new ArgumentException("Empty request.");
        var disk = DiskOperations.CreateVhd(policy, s_backend.Value, request, inspector: VhdInspector);
        *outJson = AllocUtf8(JsonSerializer.Serialize(disk, HyperWardJsonContext.Default.DiskInfo));
    });

    /// <summary>Lists a VM's attached disks as a JSON array. Free *outJson with hw_free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_disks", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmDisks(byte* vmId, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var list = DiskOperations.List(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"));
        *outJson = AllocUtf8(JsonSerializer.Serialize(list, HyperWardJsonContext.Default.IReadOnlyListDiskInfo));
    });

    /// <summary>
    /// Attaches a disk to a powered-off VM. requestJson: {"path":"C:\\vm\\a.vhdx","create":{"size_gb":10,"kind":"dynamic"},
    /// "controller":"scsi","location":0,"read_only":false}; only path is required, and unknown fields are refused.
    /// The attached disk is returned as JSON in *outJson (free with hw_free).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_disk_attach", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmDiskAttach(byte* vmId, byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var vm = ParseId(vmId, "VM id");
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, vm, "vm_disk_attach");
        var request = JsonSerializer.Deserialize(RequestText(requestJson), HyperWardJsonContext.Default.AttachDiskRequest)
            ?? throw new ArgumentException("Empty request.");
        var disk = DiskOperations.Attach(policy, s_backend.Value, vm, request, VhdInspector);
        *outJson = AllocUtf8(JsonSerializer.Serialize(disk, HyperWardJsonContext.Default.DiskInfo));
    });

    /// <summary>Detaches one disk (its id from hw_vm_disks) from a powered-off VM. The file stays.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_disk_detach", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmDiskDetach(byte* vmId, byte* diskId) => Guard(() =>
    {
        var vm = ParseId(vmId, "VM id");
        DiskOperations.Detach(CurrentPolicy(), s_backend.Value, vm, Marshal.PtrToStringUTF8((nint)diskId));
    });
}
