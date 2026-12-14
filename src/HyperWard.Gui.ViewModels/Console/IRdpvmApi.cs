using System.Runtime.InteropServices;

namespace HyperWard.Gui.ViewModels;

/// <summary>The status values of <c>rdpvm.h</c>, ABI version 1.</summary>
public static class RdpvmStatus
{
    public const int Ok = 0;
    public const int Argument = 1;
    public const int Handle = 2;
    public const int State = 3;
    public const int Cancelled = 4;
    public const int Failed = 5;
    public const int Size = 6;
    public const int Panic = 7;
    public const int Certificate = 8;
}

/// <summary><c>rdpvm_rect</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct RdpvmRect(uint x, uint y, uint width, uint height)
{
    public uint X = x;
    public uint Y = y;
    public uint Width = width;
    public uint Height = height;
}

/// <summary><c>rdpvm_update</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct RdpvmUpdate
{
    public const uint Ended = 0x1;
    public const uint Resized = 0x2;

    public uint Flags;
    public uint Drawing;
    public uint Width;
    public uint Height;
    public uint Stride;
    public RdpvmRect Dirty;
}

/// <summary><c>rdpvm_options</c>. The strings are NUL-terminated UTF-8, pinned by the caller for the call.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct RdpvmOptions
{
    public const uint Enhanced = 0x1;
    public const uint Audio = 0x2;

    public uint StructSize;
    public ushort Port;
    public ushort Width;
    public ushort Height;
    public ushort Reserved;
    public uint Flags;
    public uint TimeoutMs;
    public uint ReadWaitMs;
    public byte* Host;
    public byte* VmId;
    public byte* PinSha256;
    public byte* SpnHost;
}

/// <summary>What one connection is made to. <see cref="PinSha256"/> is null for a probe.</summary>
public sealed record ConsoleSettings(string Host, ushort Port, Guid VmId, bool Enhanced, string? PinSha256 = null, bool Audio = false);

/// <summary>
/// The native seam: the calls of <c>rdpvm_ffi.dll</c> as <c>rdpvm.h</c> describes them, with managed types. <see cref="RdpvmApi"/>
/// is the real one; tests replace it, so nothing above this interface needs the library or Hyper-V.
/// </summary>
public interface IRdpvmApi
{
    /// <summary>False for a library built before audio playback: it refuses <see cref="RdpvmOptions.Audio"/>.</summary>
    bool SupportsAudio { get; }

    /// <summary>A new handle, or 0.</summary>
    ulong New();

    int Free(ulong handle);

    /// <summary>The certificate the server presents, as 64 hex digits, without authenticating.</summary>
    int ProbeCertificate(RdpvmHandle handle, ConsoleSettings settings, Action<uint, string> stage, out string fingerprint);

    int Connect(RdpvmHandle handle, ConsoleSettings settings, Action<uint, string> stage);

    int Poll(RdpvmHandle handle, out RdpvmUpdate update);

    int CopyFrame(RdpvmHandle handle, uint width, uint height, RdpvmRect rect, byte[] destination, uint stride);

    /// <summary>Copies sound that has arrived, without waiting; only for a connection made with audio.</summary>
    int CopyAudio(RdpvmHandle handle, byte[] destination, out RdpvmAudio audio);

    int SendScancode(RdpvmHandle handle, byte scancode, uint flags);

    /// <summary>One UTF-16 code unit, independent of the guest's keyboard layout.</summary>
    int SendUnicode(RdpvmHandle handle, ushort codeUnit, uint flags);

    int SendMouseMove(RdpvmHandle handle, ushort x, ushort y);

    int SendMouseButton(RdpvmHandle handle, uint button, bool down, ushort x, ushort y);

    int SendMouseWheel(RdpvmHandle handle, int delta, bool horizontal, ushort x, ushort y);

    int Interrupt(RdpvmHandle handle);

    int Disconnect(RdpvmHandle handle);

    /// <summary>The text of this thread's last failure.</summary>
    string LastError();
}

/// <summary>
/// One <c>rdpvm_handle</c>. Releasing it calls <c>rdpvm_free</c>, and the reference count keeps the handle alive under a call another
/// thread is making on it (an interrupt during a connect).
/// </summary>
public sealed class RdpvmHandle : SafeHandle
{
    private readonly IRdpvmApi _api;

    public RdpvmHandle(IRdpvmApi api, ulong value)
        : base(0, ownsHandle: true)
    {
        _api = api;
        // The DLL is x64 only, so a uint64_t handle fits.
        SetHandle(checked((nint)value));
    }

    public override bool IsInvalid => handle == 0;

    public ulong Value => (ulong)handle;

    protected override bool ReleaseHandle() => _api.Free((ulong)handle) == RdpvmStatus.Ok;
}
