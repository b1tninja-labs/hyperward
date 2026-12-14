using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace HyperWard.Gui.ViewModels;

/// <summary>
/// <c>rdpvm_ffi.dll</c> through source-generated P/Invoke. Only <see cref="ConsoleLibrary"/> makes one, after it has loaded the DLL by
/// full path and checked <c>rdpvm_abi_version</c>; the name below never goes through the default DLL search.
/// </summary>
public sealed unsafe partial class RdpvmApi : IRdpvmApi
{
    public const uint AbiVersion = 1;

    internal const string Library = "rdpvm_ffi";

    internal RdpvmApi(bool supportsAudio) => SupportsAudio = supportsAudio;

    public bool SupportsAudio { get; }

    public ulong New() => rdpvm_new();

    public int Free(ulong handle) => rdpvm_free(handle);

    public int ProbeCertificate(RdpvmHandle handle, ConsoleSettings settings, Action<uint, string> stage, out string fingerprint)
    {
        var buffer = new byte[65];
        int status;
        fixed (byte* text = buffer)
        {
            var output = (nint)text;
            status = WithOptions(settings, stage, (options, user) => rdpvm_probe_certificate(handle, (RdpvmOptions*)options, &OnStage, user, (byte*)output, 65));
        }

        fingerprint = status == RdpvmStatus.Ok ? Encoding.ASCII.GetString(buffer, 0, 64) : "";
        return status;
    }

    public int Connect(RdpvmHandle handle, ConsoleSettings settings, Action<uint, string> stage) =>
        WithOptions(settings, stage, (options, user) => rdpvm_connect(handle, (RdpvmOptions*)options, &OnStage, user));

    public int Poll(RdpvmHandle handle, out RdpvmUpdate update)
    {
        RdpvmUpdate result;
        var status = rdpvm_poll(handle, &result);
        update = result;
        return status;
    }

    public int CopyFrame(RdpvmHandle handle, uint width, uint height, RdpvmRect rect, byte[] destination, uint stride)
    {
        fixed (byte* pixels = destination)
        {
            return rdpvm_copy_frame(handle, width, height, &rect, pixels, (nuint)destination.Length, stride);
        }
    }

    public int CopyAudio(RdpvmHandle handle, byte[] destination, out RdpvmAudio audio)
    {
        RdpvmAudio result;
        int status;
        fixed (byte* octets = destination)
        {
            status = rdpvm_copy_audio(handle, octets, (nuint)destination.Length, &result);
        }

        audio = result;
        return status;
    }

    public int SendScancode(RdpvmHandle handle, byte scancode, uint flags) => rdpvm_send_scancode(handle, scancode, flags);

    public int SendUnicode(RdpvmHandle handle, ushort codeUnit, uint flags) => rdpvm_send_unicode(handle, codeUnit, flags);

    public int SendMouseMove(RdpvmHandle handle, ushort x, ushort y) => rdpvm_send_mouse_move(handle, x, y);

    public int SendMouseButton(RdpvmHandle handle, uint button, bool down, ushort x, ushort y) => rdpvm_send_mouse_button(handle, button, down ? 1u : 0u, x, y);

    public int SendMouseWheel(RdpvmHandle handle, int delta, bool horizontal, ushort x, ushort y) => rdpvm_send_mouse_wheel(handle, delta, horizontal ? 1u : 0u, x, y);

    public int Interrupt(RdpvmHandle handle) => rdpvm_interrupt(handle);

    public int Disconnect(RdpvmHandle handle) => rdpvm_disconnect(handle);

    public string LastError()
    {
        var buffer = new byte[1024];
        fixed (byte* text = buffer)
        {
            return rdpvm_last_error(text, (nuint)buffer.Length) == 0 ? "" : Marshal.PtrToStringUTF8((nint)text) ?? "";
        }
    }

    /// <summary>
    /// The options as the header wants them, with the strings and the callback's state alive for the one call. The zero members take
    /// the library's defaults: 1024 by 768, 30 seconds to connect, 10 milliseconds of waiting in a quiet poll.
    /// </summary>
    private static int WithOptions(ConsoleSettings settings, Action<uint, string> stage, Func<nint, nint, int> call)
    {
        var host = Terminated(settings.Host);
        var vm = Terminated(settings.VmId.ToString("D"));
        var pin = settings.PinSha256 is null ? null : Terminated(settings.PinSha256);
        var state = GCHandle.Alloc(stage);
        try
        {
            fixed (byte* hostText = host)
            fixed (byte* vmText = vm)
            fixed (byte* pinText = pin)
            {
                var options = new RdpvmOptions
                {
                    StructSize = (uint)sizeof(RdpvmOptions),
                    Port = settings.Port,
                    Flags = (settings.Enhanced ? RdpvmOptions.Enhanced : 0) | (settings.Audio ? RdpvmOptions.Audio : 0),
                    Host = hostText,
                    VmId = vmText,
                    PinSha256 = pinText,
                };
                return call((nint)(&options), GCHandle.ToIntPtr(state));
            }
        }
        finally
        {
            state.Free();
        }
    }

    private static byte[] Terminated(string text) => Encoding.UTF8.GetBytes(text + '\0');

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStage(nint user, uint stage, byte* text)
    {
        try
        {
            if (GCHandle.FromIntPtr(user).Target is Action<uint, string> report)
            {
                report(stage, Marshal.PtrToStringUTF8((nint)text) ?? "");
            }
        }
        catch (Exception)
        {
            // rdpvm.h: the callback must not throw or unwind. A lost stage line is the whole cost.
        }
    }

    [LibraryImport(Library)]
    internal static partial uint rdpvm_abi_version();

    [LibraryImport(Library)]
    private static partial ulong rdpvm_new();

    [LibraryImport(Library)]
    private static partial int rdpvm_free(ulong handle);

    [LibraryImport(Library)]
    private static partial int rdpvm_probe_certificate(
        RdpvmHandle handle, RdpvmOptions* options, delegate* unmanaged[Cdecl]<nint, uint, byte*, void> callback, nint user, byte* fingerprint, nuint capacity);

    [LibraryImport(Library)]
    private static partial int rdpvm_connect(RdpvmHandle handle, RdpvmOptions* options, delegate* unmanaged[Cdecl]<nint, uint, byte*, void> callback, nint user);

    [LibraryImport(Library)]
    private static partial int rdpvm_poll(RdpvmHandle handle, RdpvmUpdate* update);

    [LibraryImport(Library)]
    private static partial int rdpvm_copy_frame(RdpvmHandle handle, uint width, uint height, RdpvmRect* rect, byte* destination, nuint length, uint stride);

    [LibraryImport(Library)]
    private static partial int rdpvm_copy_audio(RdpvmHandle handle, byte* destination, nuint capacity, RdpvmAudio* audio);

    [LibraryImport(Library)]
    private static partial int rdpvm_send_scancode(RdpvmHandle handle, byte scancode, uint flags);

    [LibraryImport(Library)]
    private static partial int rdpvm_send_unicode(RdpvmHandle handle, ushort codeUnit, uint flags);

    [LibraryImport(Library)]
    private static partial int rdpvm_send_mouse_move(RdpvmHandle handle, ushort x, ushort y);

    [LibraryImport(Library)]
    private static partial int rdpvm_send_mouse_button(RdpvmHandle handle, uint button, uint down, ushort x, ushort y);

    [LibraryImport(Library)]
    private static partial int rdpvm_send_mouse_wheel(RdpvmHandle handle, int delta, uint horizontal, ushort x, ushort y);

    [LibraryImport(Library)]
    private static partial int rdpvm_interrupt(RdpvmHandle handle);

    [LibraryImport(Library)]
    private static partial int rdpvm_disconnect(RdpvmHandle handle);

    [LibraryImport(Library)]
    private static partial nuint rdpvm_last_error(byte* buffer, nuint capacity);
}
