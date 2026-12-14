using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HyperWard.Core;
using HyperWard.Core.Tests;
using HyperWard.Gui.ViewModels;
using Xunit;
using static HyperWard.Gui.Tests.TestBroker;

namespace HyperWard.Gui.Tests;

/// <summary>The library as <c>rdpvm.h</c> describes it, without the DLL or Hyper-V. Calls are recorded in order.</summary>
internal sealed class FakeRdpvm : IRdpvmApi
{
    public const string Pin = "1111111111111111111111111111111111111111111111111111111111111111";

    private ulong _next;
    private volatile bool _interrupted;

    public ConcurrentQueue<string> Calls { get; } = new();

    public ConcurrentQueue<ConsoleSettings> Connects { get; } = new();

    public ConcurrentQueue<RdpvmRect> Copies { get; } = new();

    /// <summary>What successive polls bring; an empty queue is a quiet server.</summary>
    public ConcurrentQueue<(int Status, RdpvmUpdate Update)> Polls { get; } = new();

    public int ConnectStatus { get; set; } = RdpvmStatus.Ok;

    /// <summary>A connect that waits for an interrupt, as one to a silent server does.</summary>
    public bool ConnectHangs { get; set; }

    /// <summary>A disconnect that returns only once the handle is interrupted.</summary>
    public bool DisconnectHangs { get; set; }

    public string Presented { get; set; } = Pin;

    public string Error { get; set; } = "";

    public RdpvmHandle? Handle { get; private set; }

    public bool SupportsAudio { get; set; }

    /// <summary>What successive audio copies bring; an empty queue is silence.</summary>
    public ConcurrentQueue<(int Status, RdpvmAudio Audio, byte[] Data)> Sounds { get; } = new();

    public int AudioCopies;

    public int CopyAudio(RdpvmHandle handle, byte[] destination, out RdpvmAudio audio)
    {
        Interlocked.Increment(ref AudioCopies);
        if (!Sounds.TryDequeue(out var next))
        {
            audio = default;
            return RdpvmStatus.Ok;
        }

        next.Data.CopyTo(destination, 0);
        audio = next.Audio;
        return next.Status;
    }

    public ulong New()
    {
        _interrupted = false;
        Calls.Enqueue("new");
        return ++_next;
    }

    public int Free(ulong handle)
    {
        Calls.Enqueue("free");
        return RdpvmStatus.Ok;
    }

    public int ProbeCertificate(RdpvmHandle handle, ConsoleSettings settings, Action<uint, string> stage, out string fingerprint)
    {
        Calls.Enqueue("probe");
        fingerprint = Presented;
        return RdpvmStatus.Ok;
    }

    public int Connect(RdpvmHandle handle, ConsoleSettings settings, Action<uint, string> stage)
    {
        Handle = handle;
        Connects.Enqueue(settings);
        Calls.Enqueue("connect");
        stage(3, "server certificate SHA-256 " + Presented);
        if (ConnectHangs)
        {
            SpinWait.SpinUntil(() => _interrupted, TimeSpan.FromSeconds(30));
            return RdpvmStatus.Cancelled;
        }

        return ConnectStatus;
    }

    public int Poll(RdpvmHandle handle, out RdpvmUpdate update)
    {
        if (Polls.TryDequeue(out var next))
        {
            update = next.Update;
            return next.Status;
        }

        update = default;
        Thread.Sleep(2);
        return _interrupted ? RdpvmStatus.Cancelled : RdpvmStatus.Ok;
    }

    public int CopyFrame(RdpvmHandle handle, uint width, uint height, RdpvmRect rect, byte[] destination, uint stride)
    {
        Assert.Equal(width * 4, stride);
        Assert.Equal(width * height * 4, (uint)destination.Length);
        Copies.Enqueue(rect);
        return RdpvmStatus.Ok;
    }

    public int SendScancode(RdpvmHandle handle, byte scancode, uint flags) => Record($"key {scancode:x2} {flags}");

    public int SendUnicode(RdpvmHandle handle, ushort codeUnit, uint flags) => Record($"char {codeUnit:x4} {flags}");

    public int SendMouseMove(RdpvmHandle handle, ushort x, ushort y) => Record($"move {x} {y}");

    public int SendMouseButton(RdpvmHandle handle, uint button, bool down, ushort x, ushort y) => Record($"button {button} {down} {x} {y}");

    public int SendMouseWheel(RdpvmHandle handle, int delta, bool horizontal, ushort x, ushort y) => Record($"wheel {delta} {x} {y}");

    public int Interrupt(RdpvmHandle handle)
    {
        _interrupted = true;
        return Record("interrupt");
    }

    public int Disconnect(RdpvmHandle handle)
    {
        Record("disconnect");
        if (DisconnectHangs)
        {
            SpinWait.SpinUntil(() => _interrupted, TimeSpan.FromSeconds(30));
        }

        return RdpvmStatus.Ok;
    }

    public string LastError() => Error;

    public IEnumerable<string> Input => Calls.Where(c => c.StartsWith("key", StringComparison.Ordinal) || c.StartsWith("char", StringComparison.Ordinal) || c.StartsWith("move", StringComparison.Ordinal)
        || c.StartsWith("button", StringComparison.Ordinal) || c.StartsWith("wheel", StringComparison.Ordinal));

    private int Record(string call)
    {
        Calls.Enqueue(call);
        return RdpvmStatus.Ok;
    }
}

internal sealed class FakePins(params string[] pins) : IConsolePins
{
    public ushort Port => 2179;

    public IReadOnlyList<string> Trusted() => pins;
}

internal sealed class FakeAudio : IAudioOutput
{
    public ConcurrentQueue<(AudioFormat Format, byte[] Pcm)> Played { get; } = new();

    public int Disposed;

    public void Play(AudioFormat format, ReadOnlySpan<byte> pcm) => Played.Enqueue((format, pcm.ToArray()));

    public void Dispose() => Interlocked.Increment(ref Disposed);
}

public sealed class ConsoleTests
{
    private static (int, RdpvmAudio, byte[]) Sound(params byte[] pcm) => (RdpvmStatus.Ok, new RdpvmAudio
    {
        Flags = RdpvmAudio.Channel | RdpvmAudio.Negotiated,
        Length = (uint)pcm.Length,
        SampleRate = 44_100,
        Channels = 2,
        BitsPerSample = 16,
        FormatTag = RdpvmAudio.Pcm,
        BlockAlign = 4,
    }, pcm);

    private static ConsoleViewModel Hearing(FakeRdpvm api, FakeAudio output) =>
        new(api, new FakePins(FakeRdpvm.Pin), Guid.NewGuid(), "web", () => output);

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)] // The basic console has no sound channel
    [InlineData(true, false, false)] // A library from before audio refuses the option
    public void AudioIsAskedForOnlyWhenItCanArrive(bool enhanced, bool supported, bool asked) => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm { SupportsAudio = supported };
        var console = Hearing(api, new FakeAudio());
        console.Enhanced = enhanced;
        Assert.Equal(enhanced && supported, console.HasSound);
        await Connected(console);
        Assert.Equal(asked, api.Connects.Single().Audio);
        await console.CloseAsync();
        Assert.Equal(asked, api.AudioCopies > 0);
    });

    [Fact]
    public void SoundThatArrivesIsPlayedAndTheOutputClosedWithTheSession() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm { SupportsAudio = true };
        api.Sounds.Enqueue(Sound(1, 2, 3, 4));
        api.Sounds.Enqueue(Sound(5, 6, 7, 8));
        var output = new FakeAudio();
        var console = Hearing(api, output);
        console.Enhanced = true;
        await Connected(console);
        await UiThread.Until(() => output.Played.Count == 2, "the sound");
        Assert.Equal(new AudioFormat(44_100, 2, 16), output.Played.First().Format);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], output.Played.SelectMany(p => p.Pcm));
        await console.CloseAsync();
        Assert.Equal(1, output.Disposed);
    });

    [Fact]
    public void MutedSoundIsTakenAndThrownAway() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm { SupportsAudio = true };
        var output = new FakeAudio();
        var console = Hearing(api, output);
        console.Enhanced = true;
        console.PlaySound = false;
        api.Sounds.Enqueue(Sound(1, 2, 3, 4));
        await Connected(console);
        await UiThread.Until(() => api.Sounds.IsEmpty, "the muted sound");
        Assert.Empty(output.Played);

        console.PlaySound = true;
        api.Sounds.Enqueue(Sound(5, 6, 7, 8));
        await UiThread.Until(() => output.Played.Count == 1, "the sound");

        // Muting closes the output, so nothing already queued goes on playing.
        console.PlaySound = false;
        await UiThread.Until(() => output.Disposed == 1, "the output to close");
        await console.CloseAsync();
    });

    [Fact]
    public void SoundThatCannotBeUsedLeavesTheSessionUp() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm { SupportsAudio = true };
        var odd = Sound(1, 2, 3, 4);
        odd.Item2.FormatTag = 0x55; // A codec, which the library does not decode
        api.Sounds.Enqueue(odd);
        api.Sounds.Enqueue((RdpvmStatus.Failed, default, []));
        var output = new FakeAudio();
        var console = Hearing(api, output);
        console.Enhanced = true;
        await Connected(console);
        await UiThread.Until(() => api.Sounds.IsEmpty, "the copies");
        var copies = api.AudioCopies;
        console.Key([new KeyStroke(0x1E)]);
        await UiThread.Until(() => api.Input.Any(), "the key");
        Assert.Equal((ConsoleState.Connected, copies), (console.State, api.AudioCopies));
        Assert.Empty(output.Played);
        await console.CloseAsync();
    });

    [Theory]
    [InlineData(1, 44_100u, 2, 16, 4, 8u, true)]
    [InlineData(1, 8_000u, 1, 8, 1, 3u, true)]
    [InlineData(2, 44_100u, 2, 16, 4, 8u, false)] // Not PCM
    [InlineData(1, 0u, 2, 16, 4, 8u, false)]
    [InlineData(1, 4_000_000_000u, 2, 16, 4, 8u, false)]
    [InlineData(1, 44_100u, 0, 16, 0, 8u, false)]
    [InlineData(1, 44_100u, 200, 16, 400, 400u, false)]
    [InlineData(1, 44_100u, 2, 24, 6, 12u, false)]
    [InlineData(1, 44_100u, 2, 16, 3, 8u, false)] // Block size that disagrees
    [InlineData(1, 44_100u, 2, 16, 4, 7u, false)] // Half a frame
    public void OnlyOrdinaryPcmInWholeFramesIsPlayed(int tag, uint rate, int channels, int bits, int align, uint length, bool accepted)
    {
        var audio = new RdpvmAudio
        {
            FormatTag = (ushort)tag, SampleRate = rate, Channels = (ushort)channels, BitsPerSample = (ushort)bits, BlockAlign = (ushort)align, Length = length,
        };
        Assert.Equal(accepted, AudioFormat.TryRead(audio, out _));
    }

    [Theory]
    [InlineData(0, 8000, 0)]
    [InlineData(140, 8000, 0)] // Within the slack
    [InlineData(200, 40_000, 21_168)] // 120 ms over the lead at 44.1 kHz stereo
    [InlineData(2000, 32_768, 32_768)] // Never more than the block
    public void SoundAheadOfTheLeadLosesItsStart(int waitingMs, int length, int skipped) =>
        Assert.Equal(skipped, WaveOutAudio.Excess(TimeSpan.FromMilliseconds(waitingMs), length, new AudioFormat(44_100, 2, 16)));

    [Fact]
    public void TheDefaultDeviceTakesSilenceAndClosesCleanly()
    {
        // Silence, so a computer with speakers makes no noise; one without a device stays closed and must not fail.
        using var output = new WaveOutAudio();
        var format = new AudioFormat(44_100, 2, 16);
        for (var i = 0; i < 20; i++)
        {
            output.Play(format, new byte[format.BytesPerSecond / 10]);
        }

        output.Play(new AudioFormat(22_050, 1, 16), new byte[4410]);
        output.Dispose();
        Assert.False(output.IsOpen);
        output.Play(format, []);
    }

    private static ConsoleViewModel Console(FakeRdpvm api, params string[] pins) =>
        new(api, new FakePins(pins.Length == 0 ? [FakeRdpvm.Pin] : pins), Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), "web");

    private static Task Connected(ConsoleViewModel console)
    {
        _ = console.Connect.RunAsync();
        return UiThread.Until(() => console.State == ConsoleState.Connected, "the console");
    }

    private static Task Ended(ConsoleViewModel console) =>
        UiThread.Until(() => console.State is ConsoleState.Disconnected or ConsoleState.Failed && console.Connect.IsEnabled, "the console to end");

    [Fact]
    public void TheStructuresAreTheSizesTheHeaderAsserts()
    {
        Assert.Equal(56, Unsafe.SizeOf<RdpvmOptions>());
        Assert.Equal(16, Unsafe.SizeOf<RdpvmRect>());
        Assert.Equal(36, Unsafe.SizeOf<RdpvmUpdate>());
        Assert.Equal(24, (int)Marshal.OffsetOf<RdpvmUpdate>(nameof(RdpvmUpdate.Dirty)) + 4);
        Assert.Equal(32, Unsafe.SizeOf<RdpvmAudio>());
        Assert.Equal(24, (int)Marshal.OffsetOf<RdpvmAudio>(nameof(RdpvmAudio.Dropped)));
    }

    [Fact]
    public void ConnectingPinsTheOneRecordedCertificateOnTheLoopbackAddress() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        var console = Console(api);
        Assert.False(console.Enhanced);
        await Connected(console);

        var settings = Assert.Single(api.Connects);
        Assert.Equal(("127.0.0.1", (ushort)2179, false, FakeRdpvm.Pin), (settings.Host, settings.Port, settings.Enhanced, settings.PinSha256));
        Assert.DoesNotContain("probe", api.Calls);
        Assert.False(console.CanChooseMode);
        console.Enhanced = true;
        Assert.False(console.Enhanced);

        await console.Disconnect.RunAsync();
        await Ended(console);
        Assert.Equal((ConsoleState.Disconnected, "Disconnected."), (console.State, console.Status));
        Assert.Equal(["new", "connect", "disconnect", "free"], api.Calls);

        // A handle connects once: the next connection takes a new one, and can be an enhanced session.
        console.Enhanced = true;
        await Connected(console);
        Assert.True(api.Connects.Last().Enhanced);
        await console.CloseAsync();
        Assert.Equal(2, api.Calls.Count(c => c == "new"));
        Assert.Equal(2, api.Calls.Count(c => c == "free"));
    });

    [Fact]
    public void ACancelInterruptsAConnectThatHangs() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm { ConnectHangs = true };
        var console = Console(api);
        _ = console.Connect.RunAsync();
        await UiThread.Until(() => api.Calls.Contains("connect"), "the connect");
        Assert.Equal(ConsoleState.Connecting, console.State);
        Assert.True(console.Cancel.IsEnabled);
        Assert.False(console.Connect.IsEnabled);

        await console.Cancel.RunAsync();
        await Ended(console);
        Assert.Equal((ConsoleState.Disconnected, "Disconnected."), (console.State, console.Status));
        Assert.Equal(["new", "connect", "interrupt", "free"], api.Calls);
    });

    [Fact]
    public void ADisconnectTheServerHoldsUpIsCutShort() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm { DisconnectHangs = true };
        var console = Console(api);
        await Connected(console);

        await console.CloseAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(["new", "connect", "disconnect", "interrupt", "free"], api.Calls);
    });

    [Fact]
    public void WithoutARecordedCertificateNothingIsSentAnywhere() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        var console = new ConsoleViewModel(api, new FakePins(), Guid.NewGuid(), "web");
        _ = console.Connect.RunAsync();
        await Ended(console);
        Assert.Equal(ConsoleState.Failed, console.State);
        Assert.Contains("--console-pin", console.Status);
        Assert.Equal(["new", "free"], api.Calls);
    });

    [Fact]
    public void ACertificateThatIsNotTheRecordedOneIsRefused() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm { ConnectStatus = RdpvmStatus.Certificate, Presented = new string('2', 64) };
        var console = Console(api);
        _ = console.Connect.RunAsync();
        await Ended(console);
        Assert.Equal(ConsoleState.Failed, console.State);
        Assert.Contains(new string('2', 64), console.Status);
        Assert.Contains("No credential was sent", console.Status);
        Assert.Equal(FakeRdpvm.Pin, Assert.Single(api.Connects).PinSha256);
    });

    [Fact]
    public void OfSeveralRecordedCertificatesTheOnePresentedIsPinned() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        var console = Console(api, new string('2', 64), FakeRdpvm.Pin);
        await Connected(console);
        Assert.Equal(["new", "probe", "connect"], api.Calls);
        Assert.Equal(FakeRdpvm.Pin, api.Connects.Single().PinSha256);
        await console.CloseAsync();

        var stranger = new FakeRdpvm { Presented = new string('3', 64) };
        console = Console(stranger, new string('2', 64), FakeRdpvm.Pin);
        _ = console.Connect.RunAsync();
        await Ended(console);
        Assert.Equal(ConsoleState.Failed, console.State);
        Assert.Equal(["new", "probe", "free"], stranger.Calls);
    });

    [Fact]
    public void AFailureSaysWhatTheLibrarySaid() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm { ConnectStatus = RdpvmStatus.Failed, Error = "TCP connect: refused\u202e" };
        var console = Console(api);
        _ = console.Connect.RunAsync();
        await Ended(console);
        Assert.Equal((ConsoleState.Failed, @"TCP connect: refused\u202e (status 5)."), (console.State, console.Status));

        // The same window can try again, and a poll that fails ends that connection.
        api.ConnectStatus = RdpvmStatus.Ok;
        api.Error = "session: broken";
        api.Polls.Enqueue((RdpvmStatus.Failed, default));
        _ = console.Connect.RunAsync();
        await UiThread.Until(() => console.Status == "session: broken (status 5).", "the poll to fail");
        Assert.Equal(ConsoleState.Failed, console.State);
        Assert.True(console.HasNoScreen);
    });

    [Fact]
    public void AnEndedUpdateDisconnects() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        api.Polls.Enqueue((RdpvmStatus.Ok, new RdpvmUpdate { Flags = RdpvmUpdate.Ended }));
        var console = Console(api);
        _ = console.Connect.RunAsync();
        await Ended(console);
        Assert.Equal((ConsoleState.Disconnected, "The server ended the connection."), (console.State, console.Status));
        Assert.Contains("free", api.Calls);
    });

    [Fact]
    public void TheScreenIsCopiedWholeWhenItsSizeChangesAndInPartOtherwise() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        static RdpvmUpdate Update(uint width, uint height, RdpvmRect dirty) => new() { Width = width, Height = height, Stride = width * 4, Dirty = dirty };
        api.Polls.Enqueue((RdpvmStatus.Ok, Update(8, 6, new RdpvmRect(1, 1, 2, 2))));
        api.Polls.Enqueue((RdpvmStatus.Ok, Update(8, 6, new RdpvmRect(4, 3, 1, 1))));
        api.Polls.Enqueue((RdpvmStatus.Ok, Update(8, 6, default)));
        var console = Console(api);
        var told = 0;
        console.FrameReady += (_, _) => Interlocked.Increment(ref told);
        await Connected(console);
        await UiThread.Until(() => api.Polls.IsEmpty && api.Copies.Count == 2, "the frames");

        Assert.Equal([new RdpvmRect(0, 0, 8, 6), new RdpvmRect(4, 3, 1, 1)], api.Copies);
        // The view is told once for everything it has not taken yet.
        Assert.Equal(1, Volatile.Read(ref told));
        Assert.True(console.Frame!.Take((pixels, width, height, dirty) => Assert.Equal((192, 8, 6, new RdpvmRect(0, 0, 8, 6)), (pixels.Length, width, height, dirty))));
        Assert.False(console.Frame.Take((_, _, _, _) => Assert.Fail("Nothing changed.")));

        api.Polls.Enqueue((RdpvmStatus.Ok, Update(4, 4, new RdpvmRect(0, 0, 1, 1))));
        await UiThread.Until(() => api.Copies.Count == 3, "the new size");
        Assert.Equal(new RdpvmRect(0, 0, 4, 4), api.Copies.Last());
        Assert.Equal((4, 4), (console.Frame.Width, console.Frame.Height));
        await console.CloseAsync();
    });

    [Fact]
    public void AScreenTooLargeToBelieveEndsTheConnection() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        api.Polls.Enqueue((RdpvmStatus.Ok, new RdpvmUpdate { Width = 100_000, Height = 100_000 }));
        var console = Console(api);
        _ = console.Connect.RunAsync();
        await Ended(console);
        Assert.Equal(ConsoleState.Failed, console.State);
        Assert.Empty(api.Copies);
    });

    [Fact]
    public void KeysAndTheMouseReachTheSessionInOrderAndNothingStaysHeld() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        var console = Console(api);
        console.MouseMove(1, 1); // Before a connection there is nowhere to send it.
        await Connected(console);

        console.Key([new KeyStroke(0x1D)]);
        console.Key([new KeyStroke(0x1E)]);
        console.Key([new KeyStroke(0x1E, KeyStroke.Release)]);
        console.MouseButton(1, down: false, 3, 3); // Never pressed, so not released.
        console.MouseButton(1, down: true, 10, 20);
        console.Wheel(-120, 10, 20);
        console.ReleaseAll();
        await UiThread.Until(() => api.Input.Count() == 7, "the input");
        Assert.Equal(["key 1d 0", "key 1e 0", "key 1e 1", "button 1 True 10 20", "wheel -120 10 20", "button 1 False 10 20", "key 1d 1"], api.Input);
        await console.CloseAsync();
    });

    [Fact]
    public void TheClipboardIsTypedAsCharactersWithoutItsLastLineBreak() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        var console = Console(api);
        console.Clipboard = () => "a\u00e9\tb\r\nc\u0007\r\n";
        Assert.False(console.TypeClipboard.IsEnabled);
        await Connected(console);
        console.Key([new KeyStroke(KeyStroke.Control)]);

        await console.TypeClipboard.RunAsync();
        await UiThread.Until(() => api.Input.Count() == 14, "the typing");
        Assert.Equal(
            ["key 1d 0", "key 1d 1", "char 0061 0", "char 0061 1", "char 00e9 0", "char 00e9 1", "key 0f 0", "key 0f 1",
             "char 0062 0", "char 0062 1", "key 1c 0", "key 1c 1", "char 0063 0", "char 0063 1"],
            api.Input);
        Assert.DoesNotContain("b\n", console.Status);
        await console.CloseAsync();
    });

    [Fact]
    public void AnEmptyOrOverlongClipboardTypesNothing() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        var console = Console(api);
        await Connected(console);
        foreach (var text in new[] { null, "", "\r\n", new string('x', ConsoleViewModel.MaxTyped + 1) })
        {
            console.TypeText(text);
        }

        Assert.Contains("nothing was typed", console.Status);
        await console.CloseAsync();
        Assert.Empty(api.Input);
    });

    [Fact]
    public void AHeldKeyIsReleasedBeforeTheDisconnect() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        var console = Console(api);
        await Connected(console);
        console.Key([new KeyStroke(KeyStroke.Control)]);
        await console.CloseAsync();
        Assert.Equal(["new", "connect", "key 1d 0", "key 1d 1", "disconnect", "free"], api.Calls);
    });

    [Fact]
    public void CtrlAltLeftReleasesTheKeyboardInsteadOfReachingTheGuest() => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        var console = Console(api);
        await Connected(console);

        Assert.False(console.Key([new KeyStroke(KeyStroke.Control)]));
        Assert.False(console.Key([new KeyStroke(KeyStroke.Alt)]));
        Assert.True(console.Key([new KeyStroke(KeyStroke.LeftArrow, KeyStroke.Extended)]));
        await UiThread.Until(() => api.Input.Count() == 4, "the releases");
        Assert.DoesNotContain("key 4b 2", api.Input);
        Assert.Equal(["key 1d 1", "key 38 1"], api.Input.Skip(2).Order());
        await console.CloseAsync();
    });

    [Theory]
    [InlineData(false, "53")]
    [InlineData(true, "4f")]
    public void CtrlAltDelIsDeleteOnTheBasicConsoleAndEndInAnEnhancedSession(bool enhanced, string last) => UiThread.Run(async () =>
    {
        var api = new FakeRdpvm();
        var console = Console(api);
        console.Enhanced = enhanced;
        await Connected(console);
        await console.CtrlAltDel.RunAsync();
        await UiThread.Until(() => api.Input.Count() == 6, "the chord");
        Assert.Equal(["key 1d 0", "key 38 0", $"key {last} 2", $"key {last} 3", "key 38 1", "key 1d 1"], api.Input);
        await console.CloseAsync();
    });

    [Theory]
    [InlineData(0x0100, 0x41, 0x001E0001L, "30:0")]
    [InlineData(0x0101, 0x41, 0xC01E0001L, "30:1")]
    [InlineData(0x0104, 0x12, 0x20380001L, "56:0")]
    [InlineData(0x0100, 0x27, 0x014D0001L, "77:2")] // Right arrow
    [InlineData(0x0101, 0x11, 0xC11D0001L, "29:3")] // Right Ctrl
    [InlineData(0x0100, 0x90, 0x01450001L, "69:0")] // NumLock is not extended on the wire
    [InlineData(0x0100, 0x13, 0x00450001L, "29:4 69:0 29:5 69:1")] // Pause
    [InlineData(0x0101, 0x13, 0xC0450001L, "")]
    [InlineData(0x0101, 0x2C, 0xC1370001L, "55:2 55:3")] // Print Screen, reported on release only
    [InlineData(0x0100, 0x41, 0x00000001L, "")] // No scan code
    [InlineData(0x0102, 0x41, 0x001E0001L, "")] // WM_CHAR
    public void AKeyMessageBecomesScanCodes(int message, int virtualKey, long lParam, string expected) =>
        Assert.Equal(expected, string.Join(' ', KeyboardTranslator.Translate(message, virtualKey, lParam).Select(k => $"{k.Scancode}:{k.Flags}")));

    [Theory]
    [InlineData(1024, 768, 0, 0, true, 0, 0)] // Unscaled
    [InlineData(1024, 768, 1023.9, 767.9, true, 1023, 767)]
    [InlineData(2048, 1536, 1024, 768, true, 512, 384)] // Twice the size
    [InlineData(512, 384, 256, 192, true, 512, 384)] // Half
    [InlineData(1224, 768, 100, 0, true, 0, 0)] // Bars left and right
    [InlineData(1224, 768, 99, 0, false, 0, 0)]
    [InlineData(1224, 768, 1200, 400, false, 1023, 400)]
    [InlineData(1024, 968, 0, 99, false, 0, 0)] // Bars above and below
    [InlineData(1024, 968, 512, 484, true, 512, 384)]
    [InlineData(1024, 968, -50, 5000, false, 0, 767)]
    public void APointOfTheViewMapsToTheDesktopPixelUnderIt(double width, double height, double px, double py, bool inside, int x, int y)
    {
        Assert.Equal(inside, ConsoleLayout.TryMap(width, height, 1024, 768, px, py, out var column, out var row));
        Assert.Equal((x, y), (column, row));
    }

    [Fact]
    public void WithoutAPictureNoPointMaps()
    {
        Assert.False(ConsoleLayout.TryMap(100, 100, 0, 0, 1, 1, out _, out _));
        Assert.False(ConsoleLayout.TryMap(0, 0, 1024, 768, 0, 0, out _, out _));
    }

    [Fact]
    public void TheLibraryIsFoundBesideTheProgramOrWhereAnAdministratorPutIt()
    {
        var app = TestTemp.Create("console-app");
        var elsewhere = TestTemp.Create("console-other");
        var other = Path.Combine(elsewhere, ConsoleLibrary.FileName);
        var packaged = Path.Combine(app, ConsoleLibrary.FileName);
        File.WriteAllText(other, "");
        static string? None(string name) => null;
        static string? Unsafe(string name) => name == ConsoleLibrary.AllowUnsafeVariable ? "1" : null;

        var (path, why) = ConsoleLibrary.Find(null, None, app);
        Assert.Null(path);
        Assert.Contains("build-console-dll.ps1", why);

        // An override a non-administrator can change is refused, as the Python binding refuses its own.
        Assert.Null(ConsoleLibrary.Find(other, None, app).Path);
        Assert.Contains("Refusing to load", ConsoleLibrary.Find(other, None, app).Why);
        Assert.Equal(other, ConsoleLibrary.Find(other, Unsafe, app).Path);
        Assert.Equal(other, ConsoleLibrary.Find(null, n => n == ConsoleLibrary.PathVariable ? other : Unsafe(n), app).Path);
        foreach (var bad in new[] { ConsoleLibrary.FileName, @"\\server\share\rdpvm_ffi.dll", Path.Combine(elsewhere, "missing.dll"), Environment.ProcessPath! })
        {
            Assert.Null(ConsoleLibrary.Find(bad, Unsafe, app).Path);
        }

        // The copy beside the program wins unless the unsafe switch says otherwise.
        File.WriteAllText(packaged, "");
        Assert.Equal(packaged, ConsoleLibrary.Find(other, None, app).Path);
        Assert.Equal(other, ConsoleLibrary.Find(other, Unsafe, app).Path);

        // A file that is no library leaves the console unavailable and says so, without throwing.
        var (api, unavailable) = ConsoleLibrary.Load(null, None, app);
        Assert.Null(api);
        Assert.Contains("could not be loaded", unavailable);
        TestTemp.Delete(app);
        TestTemp.Delete(elsewhere);
    }

    [Fact]
    public void TheCertificateIsReadFromARegistryStoreBlob()
    {
        static byte[] Element(uint id, params byte[] data) =>
            [.. BitConverter.GetBytes(id), .. BitConverter.GetBytes(1u), .. BitConverter.GetBytes((uint)data.Length), .. data];

        Assert.True(VmmsCertificatePins.TryReadCertificate([.. Element(3, 9, 9), .. Element(32, 1, 2, 3)], out var der));
        Assert.Equal([1, 2, 3], der);
        Assert.Equal("039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81", VmmsCertificatePins.Fingerprint(der));
        Assert.False(VmmsCertificatePins.TryReadCertificate(Element(3, 9, 9), out _));
        Assert.False(VmmsCertificatePins.TryReadCertificate(Element(32, 1, 2, 3).AsSpan(0, 14), out _));
        Assert.False(VmmsCertificatePins.TryReadCertificate([], out _));
    }

    [Fact]
    public void TheCommandLineTakesAConsoleLibraryAndAPin()
    {
        var pin = new string('A', 64);
        var options = GuiOptions.Parse(["--console-dll", @"C:\x\rdpvm_ffi.dll", "--console-pin", pin], out _)!;
        Assert.Equal((@"C:\x\rdpvm_ffi.dll", pin), (options.ConsoleDllPath, options.ConsolePin));
        Assert.Equal([pin.ToLowerInvariant()], new FixedPin(pin).Trusted());
        Assert.Null(GuiOptions.Parse(["--console-pin", "abc"], out _));
    }

    [Fact]
    public void TheVmListOffersTheConsoleForARunningVm() => UiThread.Run(async () =>
    {
        var web = Vm("web", VmState.Running);
        await using var broker = new TestBroker(web, Vm("off"));
        // Only read: the console is not a broker operation and asks no tier.
        broker.Start("\"read\"");

        await using var without = new Gui(broker);
        await without.ConnectAsync();
        without.Select("web");
        Assert.False(without.Vms.OpenConsole.IsEnabled);
        Assert.Equal("The console is not set up.", without.Vms.OpenConsole.Reason);

        var opened = new List<(Guid, string)>();
        await using var gui = new Gui(broker, console: new ConsoleFeature(null, (id, name) => opened.Add((id, name))));
        await gui.ConnectAsync();
        Assert.Equal("Select a virtual machine.", gui.Vms.OpenConsole.Reason);
        gui.Select("off");
        Assert.Equal("The VM must be running.", gui.Vms.OpenConsole.Reason);
        gui.Select("web");
        await gui.Vms.OpenConsole.RunAsync();
        Assert.Equal([(web.Id, "web")], opened);
        Assert.Contains(gui.Vms.OpenConsole, gui.Vms.Actions);
    });
}
