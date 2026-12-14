using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HyperWard.Gui.ViewModels;

/// <summary><c>rdpvm_audio</c>: what one <c>rdpvm_copy_audio</c> wrote and what it left.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct RdpvmAudio
{
    public const uint Channel = 0x1;
    public const uint Negotiated = 0x2;
    public const ushort Pcm = 1;

    public uint Flags;
    public uint Length;
    public uint SampleRate;
    public ushort Channels;
    public ushort BitsPerSample;
    public ushort FormatTag;
    public ushort BlockAlign;
    public uint Queued;
    public ulong Dropped;
}

/// <summary>Little-endian interleaved PCM.</summary>
public readonly record struct AudioFormat(int SampleRate, int Channels, int BitsPerSample)
{
    public int BlockAlign => Channels * BitsPerSample / 8;

    public int BytesPerSecond => SampleRate * BlockAlign;

    /// <summary>
    /// The format of a copy, when it is one worth handing to this computer's audio system. The numbers come from the guest's side of
    /// the connection, so anything that is not plain PCM of ordinary sizes, in whole frames, is refused.
    /// </summary>
    public static bool TryRead(in RdpvmAudio audio, out AudioFormat format)
    {
        format = new AudioFormat((int)Math.Min(audio.SampleRate, int.MaxValue), audio.Channels, audio.BitsPerSample);
        return audio.FormatTag == RdpvmAudio.Pcm
            && audio.SampleRate is >= 8_000 and <= 192_000
            && audio.Channels is >= 1 and <= 8
            && audio.BitsPerSample is 8 or 16
            && audio.BlockAlign == format.BlockAlign
            && audio.Length % (uint)format.BlockAlign == 0;
    }
}

/// <summary>Where a console's sound goes. Used from one thread, the session's; no call may wait for the sound to play.</summary>
public interface IAudioOutput : IDisposable
{
    void Play(AudioFormat format, ReadOnlySpan<byte> pcm);
}

/// <summary>
/// The default playback device through <c>waveOut</c>. What is waiting to be played is kept near <see cref="Lead"/>: sound that
/// arrives ahead of that loses its start, so a stall or an early burst is heard as a skip and not as a delay that stays. Without a
/// device, or with a format it refuses, it is silent.
/// </summary>
public sealed unsafe partial class WaveOutAudio : IAudioOutput
{
    /// <summary>How much sound may still be waiting when a block is added to it.</summary>
    public static readonly TimeSpan Lead = TimeSpan.FromMilliseconds(80);

    // Arrival is never exactly on time; less than this over the lead is left alone.
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(60);

    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint Done = 0x1;

    private readonly Queue<nint> _queued = new();
    private nint _device;
    private AudioFormat _format;
    private bool _refused;
    private long _playedUntil;

    /// <summary>How much sound written to the device has not been played yet, by the clock.</summary>
    public TimeSpan Waiting => TimeSpan.FromSeconds(Math.Max(0, _playedUntil - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);

    /// <summary>
    /// How many octets to leave off the start of a block of <paramref name="length"/> that arrives while <paramref name="waiting"/>
    /// of sound is still to be played: whole frames, and at most the whole block.
    /// </summary>
    public static int Excess(TimeSpan waiting, int length, AudioFormat format)
    {
        if (waiting <= Lead + Slack)
        {
            return 0;
        }

        var frames = (long)((waiting - Lead).TotalSeconds * format.SampleRate);
        return (int)Math.Min(length, frames * format.BlockAlign);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormat
    {
        public ushort Tag;
        public ushort Channels;
        public uint SamplesPerSecond;
        public uint BytesPerSecond;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public nint Data;
        public uint Length;
        public uint Recorded;
        public nuint User;
        public uint Flags;
        public uint Loops;
        public nint Next;
        public nuint Reserved;
    }

    /// <summary>True while a device is open.</summary>
    public bool IsOpen => _device != 0;

    public void Play(AudioFormat format, ReadOnlySpan<byte> pcm)
    {
        if (format != _format)
        {
            Close();
            _format = format;
            _refused = false;
        }

        if (pcm.IsEmpty || _refused || !Open())
        {
            return;
        }

        Reap();
        pcm = pcm[Excess(Waiting, pcm.Length, format)..];
        if (pcm.IsEmpty)
        {
            return;
        }

        // One block of unmanaged memory: the header, then the samples it names. It stays until the device is done with it.
        var block = (WaveHeader*)NativeMemory.AllocZeroed((nuint)(sizeof(WaveHeader) + pcm.Length));
        block->Data = (nint)(block + 1);
        block->Length = (uint)pcm.Length;
        pcm.CopyTo(new Span<byte>(block + 1, pcm.Length));
        if (waveOutPrepareHeader(_device, block, (uint)sizeof(WaveHeader)) != 0)
        {
            NativeMemory.Free(block);
            return;
        }

        if (waveOutWrite(_device, block, (uint)sizeof(WaveHeader)) != 0)
        {
            waveOutUnprepareHeader(_device, block, (uint)sizeof(WaveHeader));
            NativeMemory.Free(block);
            return;
        }

        _queued.Enqueue((nint)block);
        var duration = (long)pcm.Length * Stopwatch.Frequency / format.BytesPerSecond;
        _playedUntil = Math.Max(_playedUntil, Stopwatch.GetTimestamp()) + duration;
    }

    public void Dispose()
    {
        Close();
        _format = default;
    }

    private bool Open()
    {
        if (_device != 0)
        {
            return true;
        }

        var wave = new WaveFormat
        {
            Tag = RdpvmAudio.Pcm,
            Channels = (ushort)_format.Channels,
            SamplesPerSecond = (uint)_format.SampleRate,
            BytesPerSecond = (uint)_format.BytesPerSecond,
            BlockAlign = (ushort)_format.BlockAlign,
            BitsPerSample = (ushort)_format.BitsPerSample,
        };
        nint device;
        if (waveOutOpen(&device, WaveMapper, &wave, 0, 0, 0) != 0)
        {
            _refused = true;
            return false;
        }

        _device = device;
        return true;
    }

    // The device finishes blocks in the order they were written.
    private void Reap()
    {
        while (_queued.TryPeek(out var next) && (Volatile.Read(ref ((WaveHeader*)next)->Flags) & Done) != 0)
        {
            Release(_queued.Dequeue());
        }
    }

    private void Release(nint block)
    {
        var header = (WaveHeader*)block;
        waveOutUnprepareHeader(_device, header, (uint)sizeof(WaveHeader));
        NativeMemory.Free(header);
    }

    private void Close()
    {
        if (_device == 0)
        {
            return;
        }

        // Marks every block done, so that all can be released before the device is closed.
        waveOutReset(_device);
        while (_queued.TryDequeue(out var block))
        {
            Release(block);
        }

        waveOutClose(_device);
        _device = 0;
        _playedUntil = 0;
    }

    [LibraryImport("winmm.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint waveOutOpen(nint* device, uint id, WaveFormat* format, nuint callback, nuint instance, uint flags);

    [LibraryImport("winmm.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint waveOutPrepareHeader(nint device, WaveHeader* header, uint size);

    [LibraryImport("winmm.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint waveOutWrite(nint device, WaveHeader* header, uint size);

    [LibraryImport("winmm.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint waveOutUnprepareHeader(nint device, WaveHeader* header, uint size);

    [LibraryImport("winmm.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint waveOutReset(nint device);

    [LibraryImport("winmm.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint waveOutClose(nint device);
}
