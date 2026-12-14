using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>
/// Virtual DVD drives over the C ABI. The checks and their order live in <see cref="DvdOperations"/>, shared with the broker.
/// An ISO must be inside the directories in HYPERWARD_POLICY_PATHS, so with that unset every insert is refused.
/// </summary>
public static unsafe partial class Exports
{
    /// <summary>Checks an ISO before it is inserted. With HYPERWARD_ISOKIT_CLI set it runs that CLI (see <see cref="CliIsoInspector"/>); otherwise it checks nothing.</summary>
    internal static IIsoInspector IsoInspector { get; set; } = CliIsoInspector.FromEnvironment();

    /// <summary>Lists a VM's DVD drives as a JSON array. Free *outJson with hw_free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_dvd_drives", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmDvdDrives(byte* vmId, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var list = DvdOperations.List(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"));
        *outJson = AllocUtf8(JsonSerializer.Serialize(list, HyperWardJsonContext.Default.IReadOnlyListDvdDriveInfo));
    });

    /// <summary>Adds an empty DVD drive to a powered-off VM. requestJson: {"controller":"scsi","location":1}, both optional. The drive is returned as JSON.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_dvd_add", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmDvdAdd(byte* vmId, byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var vm = ParseId(vmId, "VM id");
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, vm, "vm_dvd_add");
        var request = JsonSerializer.Deserialize(RequestText(requestJson), HyperWardJsonContext.Default.AddDvdDriveRequest)
            ?? throw new ArgumentException("Empty request.");
        var drive = DvdOperations.Add(policy, s_backend.Value, vm, request);
        *outJson = AllocUtf8(JsonSerializer.Serialize(drive, HyperWardJsonContext.Default.DvdDriveInfo));
    });

    /// <summary>Puts an ISO into an empty drive of a powered-off VM. requestJson: {"path":"C:\\vm\\setup.iso"}. The drive is returned as JSON.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_dvd_insert", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmDvdInsert(byte* vmId, byte* driveId, byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var vm = ParseId(vmId, "VM id");
        var policy = CurrentPolicy();
        policy.Require(Tier.Provision, vm, "vm_dvd_insert");
        var request = JsonSerializer.Deserialize(RequestText(requestJson), HyperWardJsonContext.Default.InsertIsoRequest)
            ?? throw new ArgumentException("Empty request.");
        var drive = DvdOperations.Insert(policy, s_backend.Value, vm, Marshal.PtrToStringUTF8((nint)driveId), request, IsoInspector);
        *outJson = AllocUtf8(JsonSerializer.Serialize(drive, HyperWardJsonContext.Default.DvdDriveInfo));
    });

    /// <summary>Takes the ISO out of a drive of a powered-off VM. The drive and the file stay.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_dvd_eject", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmDvdEject(byte* vmId, byte* driveId) => Guard(() =>
    {
        var vm = ParseId(vmId, "VM id");
        DvdOperations.Eject(CurrentPolicy(), s_backend.Value, vm, Marshal.PtrToStringUTF8((nint)driveId));
    });

    /// <summary>Removes a DVD drive, with anything in it, from a powered-off VM.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_dvd_remove", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmDvdRemove(byte* vmId, byte* driveId) => Guard(() =>
    {
        var vm = ParseId(vmId, "VM id");
        DvdOperations.Remove(CurrentPolicy(), s_backend.Value, vm, Marshal.PtrToStringUTF8((nint)driveId));
    });
}
