using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using HyperWard.Core;
using HyperWard.Wmi;

namespace HyperWard.Native;

/// <summary>
/// The C ABI. Rules, from the NativeAOT interop research:
/// - Every export catches all exceptions; an escaping exception would crash the host.
/// - Signatures use only blittable types.
/// - Strings cross as UTF-8, allocated here and freed by the caller with hw_free.
/// - On failure, the code is returned and the message is available from hw_last_error_message.
/// </summary>
public static unsafe partial class Exports
{
    /// <summary>
    /// Bump when an export's signature or JSON shape changes.
    /// 2: guest sessions (GuestExports.cs). 3: policy (PolicyExports.cs) and its error code.
    /// 4: VM power (PowerExports.cs) and the InvalidState error code. 5: checkpoints (CheckpointExports.cs).
    /// 6: create a VM and read its settings (ProvisionExports.cs), the AlreadyExists error code and the policy limits.
    /// 7: virtual disks (StorageExports.cs) and the HYPERWARD_POLICY_PATHS directories.
    /// 8: virtual switches and VM adapters (NetworkExports.cs) and the HYPERWARD_POLICY_SWITCHES list.
    /// 9: changing a VM's settings and the host's enhanced session mode (ProvisionExports.cs).
    /// 10: exporting and importing a VM (TransferExports.cs).
    /// 11: deleting a VM (ProvisionExports.cs).
    /// 12: the table of broker operations and their status (PolicyExports.cs, hw_capabilities).
    /// 13: VM screen thumbnail (ThumbnailExports.cs, hw_vm_thumbnail).
    /// 15: the screen size and console keyboard and mouse input (ConsoleExports.cs).
    /// 16: guest integration services (GuestServiceExports.cs, hw_vm_guest_info and hw_vm_copy_file_to_guest).
    /// 17: progress and cancellation of long jobs (hw_job_watch).
    /// </summary>
    private const int AbiVersion = 17;

    [ThreadStatic] private static string? s_lastError;

    private static readonly Lazy<IHyperVBackend> s_backend = new(CreateBackend);

    /// <summary>
    /// Watches the long jobs that later calls on this thread start: the callback gets a percentage and returns non-zero to
    /// cancel. Null stops watching; the caller must do that before the callback goes away.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_job_watch", CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe int JobWatchExport(delegate* unmanaged[Cdecl]<int, int> callback)
    {
        if (callback == null)
        {
            JobWatch.Set(null);
        }
        else
        {
            var target = (nint)callback;
            JobWatch.Set(percent => ((delegate* unmanaged[Cdecl]<int, int>)target)(percent) != 0);
        }

        return 0;
    }

    [UnmanagedCallersOnly(EntryPoint = "hw_abi_version", CallConvs = [typeof(CallConvCdecl)])]
    public static int AbiVersionExport() => AbiVersion;

    /// <summary>Lists VMs. On success, *outJson receives a UTF-8 JSON array; free it with hw_free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_list_vms", CallConvs = [typeof(CallConvCdecl)])]
    public static int ListVms(byte** outJson)
    {
        if (outJson == null)
        {
            return Fail(ErrorCode.InvalidArgument, "outJson must not be null.");
        }

        *outJson = null;
        try
        {
            CurrentPolicy().Require(Tier.Read, null, "list_vms");
            var vms = s_backend.Value.ListVms();
            var json = JsonSerializer.Serialize(vms, HyperWardJsonContext.Default.IReadOnlyListVmInfo);
            *outJson = AllocUtf8(json);
            return (int)ErrorCode.Ok;
        }
        catch (HyperWardException ex)
        {
            return Fail(ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            return Fail(ErrorCode.Internal, ex.Message);
        }
    }

    /// <summary>Copies the calling thread's last error message into *outMessage (UTF-8; free with hw_free).</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_last_error_message", CallConvs = [typeof(CallConvCdecl)])]
    public static int LastErrorMessage(byte** outMessage)
    {
        if (outMessage == null)
        {
            return (int)ErrorCode.InvalidArgument;
        }

        try
        {
            *outMessage = AllocUtf8(s_lastError ?? string.Empty);
            return (int)ErrorCode.Ok;
        }
        catch
        {
            *outMessage = null;
            return (int)ErrorCode.Internal;
        }
    }

    /// <summary>Frees memory returned by any hw_* export. Null is ignored.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_free", CallConvs = [typeof(CallConvCdecl)])]
    public static void Free(byte* p)
    {
        if (p != null)
        {
            NativeMemory.Free(p);
        }
    }

    private static int Fail(ErrorCode code, string message)
    {
        s_lastError = message;
        return (int)code;
    }

    private static byte* AllocUtf8(string value)
    {
        var count = Encoding.UTF8.GetByteCount(value);
        var buffer = (byte*)NativeMemory.Alloc((nuint)count + 1);
        var written = Encoding.UTF8.GetBytes(value, new Span<byte>(buffer, count));
        buffer[written] = 0;
        return buffer;
    }

    private static IHyperVBackend CreateBackend()
    {
        // "fake" gives a fixed VM list, so the Python binding can be tested end to end
        // without Hyper-V. Anything else uses the WMI backend.
        var fake = Environment.GetEnvironmentVariable("HYPERWARD_BACKEND") == "fake";
        if (fake)
        {
            TestHooks.Require("HYPERWARD_BACKEND=fake");
        }

        return fake
            ? new InMemoryBackend([
                new VmInfo(Guid.Parse("00000000-0000-0000-0000-000000000001"), "fake-vm", VmState.Off, 2, 0, 0),
            ]) { PlannedMemoryMb = 2048, PlannedProcessors = 2 }
            : new WmiBackend();
    }
}
