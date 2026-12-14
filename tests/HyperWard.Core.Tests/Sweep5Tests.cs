using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using HyperWard.Agent;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Fifth mutation sweep: the guest frame codec, the client, the session table, the agent's session, the agent program and the broker's guest ops (see docs/mutation-sweep.md).</summary>
public sealed class Sweep5FrameTests
{
    private static byte[] Raw(uint length, byte type, uint channel, int payloadBytes)
    {
        var buffer = new byte[9 + payloadBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, length);
        buffer[4] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(5), channel);
        for (var i = 0; i < payloadBytes; i++)
        {
            buffer[9 + i] = (byte)(i % 251);
        }

        return buffer;
    }

    private static Task<Frame?> Read(byte[] bytes) => Frame.ReadAsync(new MemoryStream(bytes), CancellationToken.None);

    /// <summary>Hands out one byte per read, so a frame is assembled from many small reads.</summary>
    private sealed class OneByteStream(byte[] bytes) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= bytes.Length || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[0] = bytes[_position++];
            return ValueTask.FromResult(1);
        }
    }

    [Fact]
    public async Task TheHeaderIsTypeThenChannelAndTheLengthCountsTheTypeAndChannelToo()
    {
        var frame = await Read(Raw(5 + 3, 0x13, 0x01020304, 3));
        Assert.Equal(FrameType.Stdout, frame!.Value.Type);
        Assert.Equal(0x01020304u, frame.Value.Channel);
        Assert.Equal(new byte[] { 0, 1, 2 }, frame.Value.Payload);
    }

    [Fact]
    public async Task ALengthOfFiveIsAFrameWithNoPayloadAndAnythingShorterIsRefused()
    {
        var empty = await Read(Raw(5, 0x12, 9, 0));
        Assert.Empty(empty!.Value.Payload);
        Assert.Equal(9u, empty.Value.Channel);
        foreach (var length in new uint[] { 0, 1, 4 })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Read(Raw(length, 0x12, 9, 0)));
        }
    }

    [Fact]
    public async Task APayloadOfExactlyTheLimitIsReadAndOneByteMoreIsRefusedBeforeItIsRead()
    {
        var full = await Read(Raw(5 + (uint)Frame.MaxPayload, 0x13, 1, Frame.MaxPayload));
        Assert.Equal(Frame.MaxPayload, full!.Value.Payload.Length);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Raw(5 + (uint)Frame.MaxPayload + 1, 0x13, 1, 0)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Raw(uint.MaxValue, 0x13, 1, 0)));
    }

    [Fact]
    public void TheLimitIsOneMebibyte() => Assert.Equal(1_048_576, Frame.MaxPayload);

    [Fact]
    public void EncodeAcceptsAFullPayloadAndRefusesOneByteMore()
    {
        var full = Frame.Encode(FrameType.Stdin, 1, new byte[Frame.MaxPayload]);
        Assert.Equal(9 + Frame.MaxPayload, full.Length);
        Assert.Equal((uint)(5 + Frame.MaxPayload), BinaryPrimitives.ReadUInt32LittleEndian(full));
        Assert.Throws<ArgumentException>(() => Frame.Encode(FrameType.Stdin, 1, new byte[Frame.MaxPayload + 1]));
    }

    [Fact]
    public void EncodeWritesLengthTypeChannelAndPayloadInThatOrderLittleEndian()
    {
        Assert.Equal(
            new byte[] { 8, 0, 0, 0, 0x13, 4, 3, 2, 1, 7, 8, 9 },
            Frame.Encode(FrameType.Stdout, 0x01020304, [7, 8, 9]));
    }

    [Fact]
    public async Task ACleanEndBeforeAFrameIsNullButAnEndInsideOneIsAnError()
    {
        Assert.Null(await Read([]));
        foreach (var partial in new[] { 1, 4, 8 })
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => Read(Raw(5, 0x12, 1, 0)[..partial]));
        }

        // The header says 3 payload bytes and the stream ends with none, or some, of them.
        await Assert.ThrowsAsync<EndOfStreamException>(() => Read(Raw(8, 0x13, 1, 3)[..9]));
        await Assert.ThrowsAsync<EndOfStreamException>(() => Read(Raw(8, 0x13, 1, 3)[..11]));
    }

    [Fact]
    public async Task AFrameIsAssembledFromReadsThatReturnOneByteEach()
    {
        var frame = await Frame.ReadAsync(new OneByteStream(Raw(5 + 4, 0x14, 0xAABBCCDD, 4)), CancellationToken.None);
        Assert.Equal(FrameType.Stderr, frame!.Value.Type);
        Assert.Equal(0xAABBCCDDu, frame.Value.Channel);
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, frame.Value.Payload);
    }
}

/// <summary>A stream whose reads end at once, or never (until disposed), and which remembers it was disposed.</summary>
internal sealed class Sweep5EndlessStream(bool endAtOnce) : Stream
{
    private readonly TaskCompletionSource _gone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ManualResetEventSlim Disposed { get; } = new();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) { }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (endAtOnce)
        {
            return 0;
        }

        await Task.WhenAny(_gone.Task, Task.Delay(Timeout.Infinite, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        return 0;
    }

    protected override void Dispose(bool disposing)
    {
        Disposed.Set();
        _gone.TrySetResult();
        base.Dispose(disposing);
    }
}

/// <summary>Fifth mutation sweep: the guest client against a scripted stream.</summary>
public sealed class Sweep5ClientTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static byte[] Json<T>(FrameType type, uint channel, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        Frame.EncodeJson(type, channel, value, info);

    private static void Started(FakeAgentStream fake, uint channel, int pid = 4242) =>
        fake.Inject(Json(FrameType.Started, channel, new StartedMessage(pid), AgentJson.Default.StartedMessage));

    private static void Output(FakeAgentStream fake, uint channel, int bytes, bool stderr = false) =>
        fake.Inject(Frame.Encode(stderr ? FrameType.Stderr : FrameType.Stdout, channel, new byte[bytes]));

    private static void Exit(FakeAgentStream fake, uint channel, int code = 0) =>
        fake.Inject(Json(FrameType.Exit, channel, new ExitMessage(code), AgentJson.Default.ExitMessage));

    private static List<GuestEvent> ReadAll(GuestChannel channel)
    {
        var events = new List<GuestEvent>();
        while (channel.Read(TimeSpan.FromSeconds(10)) is { } ev)
        {
            events.Add(ev);
        }

        return events;
    }

    private static bool Eventually(Func<bool> condition, int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                return false;
            }

            Thread.Sleep(10);
        }

        return true;
    }

    [Fact]
    public void AnAgentThatNeverSaysHelloTimesOutAndTheStreamIsClosed()
    {
        var stream = new Sweep5EndlessStream(endAtOnce: false);
        Assert.Throws<TimeoutException>(() => GuestClient.FromStream(stream, TimeSpan.FromMilliseconds(300)));
        Assert.True(stream.Disposed.IsSet, "a connection that failed to say hello must be closed");
    }

    [Fact]
    public void AConnectionThatEndsBeforeTheHelloIsAGuestExceptionAtOnceAndTheStreamIsClosed()
    {
        var stream = new Sweep5EndlessStream(endAtOnce: true);
        var started = DateTime.UtcNow;
        Assert.Throws<GuestException>(() => GuestClient.FromStream(stream, TimeSpan.FromSeconds(20)));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10), "the end of the stream must fail the wait for the hello, not leave it to the timeout");
        Assert.True(stream.Disposed.IsSet);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(-1)]
    public void AnUnsupportedVersionIsRefusedAndTheStreamIsClosed(int version)
    {
        var fake = new FakeAgentStream(helloVersion: version);
        var ex = Assert.Throws<GuestException>(() => GuestClient.FromStream(fake, Wait));
        Assert.Contains($"version {version}", ex.Message);
        Assert.True(fake.Disposed.IsSet);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void TheTwoKnownVersionsAreAccepted(int version)
    {
        using var client = GuestClient.FromStream(new FakeAgentStream(helloVersion: version), Wait);
        Assert.Equal(version, client.Hello.Version);
        Assert.Equal(1, GuestClient.MinProtocolVersion);
        Assert.Equal(2, GuestClient.MaxProtocolVersion);
    }

    [Fact]
    public void ABadFrameClosesTheConnectionAndTheReasonSaysWhy()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        var channel = client.Start(["prog"]);
        var bad = new byte[9];
        BitConverter.TryWriteBytes(bad, 3u);
        fake.Inject(bad);
        Assert.True(Eventually(() => client.IsClosed));
        Assert.Contains("Bad frame length 3", client.ClosedReason);
        Assert.Equal(GuestEventKind.Error, ReadAll(channel).Last().Kind);
        var ex = Assert.Throws<GuestException>(() => client.Start(["prog"]));
        Assert.Contains("Bad frame length 3", ex.Message);
    }

    [Fact]
    public void AnAgentThatClosesTheStreamIsReportedAsSuch()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        fake.Dispose();
        Assert.True(Eventually(() => client.IsClosed));
        Assert.Equal("connection closed by the agent", client.ClosedReason);
    }

    [Fact]
    public void ClosingAConnectionThatTheAgentAlreadyEndedKeepsTheReasonItHad()
    {
        var fake = new FakeAgentStream();
        var client = GuestClient.FromStream(fake, Wait);
        fake.Dispose();
        Assert.True(Eventually(() => client.IsClosed));
        client.Dispose();
        Assert.Equal("connection closed by the agent", client.ClosedReason);
    }

    [Fact]
    public void ClosingTheClientSaysItWasClosedByTheHost()
    {
        var fake = new FakeAgentStream();
        var client = GuestClient.FromStream(fake, Wait);
        client.Dispose();
        Assert.True(client.IsClosed);
        Assert.Equal("closed by the host", client.ClosedReason);
        Assert.True(fake.Disposed.IsSet);
        // The reader has ended by now, and must not have written another reason over it.
        Assert.Equal("closed by the host", client.ClosedReason);
    }

    [Fact]
    public void ClosingTheClientClosesTheConnectionAndTheStreamAndAnyLaterStartSaysSo()
    {
        var fake = new FakeAgentStream();
        var client = GuestClient.FromStream(fake, Wait);
        client.Dispose();
        Assert.True(client.IsClosed);
        Assert.NotNull(client.ClosedReason);
        Assert.True(fake.Disposed.IsSet);
        Assert.Throws<GuestException>(() => client.Start(["x"]));
    }

    [Fact]
    public void ChannelNumbersStartAtOneAndTheStartFrameCarriesTheNumber()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        var first = client.Start(["a"]);
        var second = client.Start(["b"]);
        Assert.Equal(1u, first.Id);
        Assert.Equal(2u, second.Id);
        Assert.Equal([(FrameType.Start, 1u), (FrameType.Start, 2u)], fake.Frames);
        Assert.Equal(1001, first.Pid);
    }

    [Fact]
    public void ANulInAnyArgumentOfAVersion2StartIsRefusedButVersion1AcceptsIt()
    {
        var v2 = new FakeAgentStream(helloVersion: 2);
        using var client2 = GuestClient.FromStream(v2, Wait);
        Assert.Throws<ArgumentException>(() => client2.Start(["ok", "a\0b", "fine"]));
        Assert.Empty(v2.Frames);
        var v1 = new FakeAgentStream(helloVersion: 1);
        using var client1 = GuestClient.FromStream(v1, Wait);
        client1.Start(["ok", "a\0b"]);
        Assert.Single(v1.Frames);
    }

    [Fact]
    public async Task AStartTheAgentDoesNotConfirmIsWaitedForThirtySecondsByDefault()
    {
        var fake = new FakeAgentStream(autoStart: false);
        using var client = GuestClient.FromStream(fake, Wait);
        var start = Task.Run(() => client.Start(["slow"]));
        Assert.NotSame(start, await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(4))));
        Started(fake, 1);
        Assert.Equal(4242, (await start).Pid);
    }

    [Fact]
    public async Task AStartTheAgentAnswersWithAnErrorIsAGuestAgentExceptionAndANullErrorHasADefaultMessage()
    {
        var fake = new FakeAgentStream(autoStart: false);
        using var client = GuestClient.FromStream(fake, Wait);
        var start = Task.Run(() => client.Start(["bad"]));
        Assert.True(Eventually(() => fake.Frames.Count == 1));
        fake.Inject(Frame.Encode(FrameType.Error, 1, "null"u8));
        var agent = await Assert.ThrowsAsync<GuestAgentException>(() => start);
        Assert.Equal("agent error", agent.Message);
        Assert.False(client.IsClosed);
    }

    [Fact]
    public async Task AStartedFrameWithNoBodyIsPidZeroAndAnExitFrameWithNoBodyIsExitCodeMinusOne()
    {
        var fake = new FakeAgentStream(autoStart: false);
        using var client = GuestClient.FromStream(fake, Wait);
        var start = Task.Run(() => client.Start(["x"]));
        Assert.True(Eventually(() => fake.Frames.Count == 1));
        fake.Inject(Frame.Encode(FrameType.Started, 1, "null"u8));
        var channel = await start;
        Assert.Equal(0, channel.Pid);
        fake.Inject(Frame.Encode(FrameType.Exit, 1, "null"u8));
        var exit = channel.Read(Wait)!;
        Assert.Equal(GuestEventKind.Exit, exit.Kind);
        Assert.Equal(-1, exit.ExitCode);
        Assert.Null(exit.Message); // nothing was discarded, so nothing is said about discarding
    }

    [Fact]
    public void StderrFramesAreStderrEventsAndFinishedIsTrueOnlyAfterTheExit()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        var channel = client.Start(["x"]);
        Output(fake, 1, 3, stderr: true);
        Output(fake, 1, 2);
        Assert.Equal(GuestEventKind.Stderr, channel.Read(Wait)!.Kind);
        Assert.False(channel.IsFinished);
        Assert.Equal(GuestEventKind.Stdout, channel.Read(Wait)!.Kind);
        Exit(fake, 1, 5);
        Assert.Equal(5, channel.Read(Wait)!.ExitCode);
        Assert.True(channel.IsFinished);
    }

    [Fact]
    public void OnlyTheFirstFinishingEventIsDeliveredAndAReadAfterItIsNullAtOnce()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        var channel = client.Start(["x"]);
        Exit(fake, 1, 1);
        Exit(fake, 1, 2);
        fake.Inject(Json(FrameType.Error, 1, new ErrorMessage("late"), AgentJson.Default.ErrorMessage));
        Output(fake, 1, 4); // after the end: ignored, the channel was forgotten
        Assert.Equal(1, channel.Read(Wait)!.ExitCode);
        var started = DateTime.UtcNow;
        Assert.Null(channel.Read(TimeSpan.FromSeconds(20)));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "a completed, drained channel must answer at once");
        Assert.Null(channel.Read(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void WriteSplitsAtTheFrameLimitAndAnExactMultipleDoesNotEndWithAnEmptyFrame()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        var channel = client.Start(["x"]);
        var sizes = new List<int>();
        fake.OnWrite = frame => sizes.Add(frame.Length - 9);
        channel.Write(new byte[Frame.MaxPayload]);
        Assert.Equal([Frame.MaxPayload], sizes);
        sizes.Clear();
        channel.Write(new byte[(2 * Frame.MaxPayload) + 10]);
        Assert.Equal([Frame.MaxPayload, Frame.MaxPayload, 10], sizes);
        sizes.Clear();
        channel.Write([]);
        Assert.Empty(sizes); // an empty write sends nothing: only CloseStdin ends the input
        channel.Write(new byte[1]);
        Assert.Equal([1], sizes);
    }

    [Fact]
    public void CloseStdinKillAndResizeEachSendTheirOwnFrame()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        var channel = client.Start(["x"], pty: new PtySize(80, 25));
        var frames = new List<byte[]>();
        fake.OnWrite = frames.Add;
        channel.CloseStdin();
        channel.Kill();
        channel.Resize(120, 30);
        Assert.Equal([(byte)FrameType.Stdin, (byte)FrameType.Kill, (byte)FrameType.Resize], frames.Select(f => f[4]));
        Assert.Equal(9, frames[0].Length);
        Assert.Equal(9, frames[1].Length);
        Assert.Equal("""{"cols":120,"rows":30}""", Encoding.UTF8.GetString(frames[2].AsSpan(9)));
    }

    /// <summary>Four channels of four events each, every event a megabyte counting its own overhead: exactly the session's limit.</summary>
    private static void FillTheSession(FakeAgentStream fake, bool stderr)
    {
        for (uint channel = 1; channel <= 4; channel++)
        {
            for (var i = 0; i < 4; i++)
            {
                Output(fake, channel, (1024 * 1024) - GuestChannel.EventOverheadBytes, stderr);
            }
        }
    }

    [Fact]
    public void TheLimitsOnUnreadOutputAreWrittenDownAndExact()
    {
        Assert.Equal(4 * 1024 * 1024, GuestChannel.MaxBufferedBytes);
        Assert.Equal(16 * 1024, GuestChannel.MaxBufferedEvents);
        Assert.Equal(64, GuestChannel.EventOverheadBytes);
        Assert.Equal(16L * 1024 * 1024, GuestClient.MaxSessionBufferedBytes);
        Assert.Equal(TimeSpan.FromSeconds(30), GuestClient.DefaultWriteTimeout);

        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        var channels = Enumerable.Range(0, 5).Select(_ => client.Start(["x"])).ToList();
        // Exactly at the limit of every channel and of the session: all sixteen events are kept.
        FillTheSession(fake, stderr: false);
        // Both limits are now full, so one small event on a full channel or on the fifth one is dropped.
        Output(fake, 1, 100);
        Output(fake, 5, 100);
        Exit(fake, 1, 0);
        Exit(fake, 2, 0);
        Exit(fake, 3, 0);
        Exit(fake, 4, 0);
        Exit(fake, 5, 0); // last: once this is read, every frame before it has been handled
        var fifth = ReadAll(channels[4]);
        Assert.Equal([GuestEventKind.Exit], fifth.Select(e => e.Kind));
        Assert.Equal("100 bytes of output were discarded because it was not read quickly enough.", fifth[0].Message);
        foreach (var channel in channels.Take(4))
        {
            var events = ReadAll(channel);
            Assert.Equal(GuestEventKind.Exit, events[^1].Kind);
            Assert.Equal(4, events.Count(e => e.Kind == GuestEventKind.Stdout));
            if (channel.Id == 1)
            {
                Assert.Equal("100 bytes of output were discarded because it was not read quickly enough.", events[^1].Message);
            }
            else
            {
                Assert.Null(events[^1].Message);
            }
        }
    }

    [Fact]
    public void OneChannelKeepsAtMostFourMebibytesOfUnreadOutputEvenWhenTheSessionHasRoomForMore()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        var channel = client.Start(["x"]);
        for (var i = 0; i < 5; i++)
        {
            Output(fake, 1, (1024 * 1024) - GuestChannel.EventOverheadBytes);
        }

        Exit(fake, 1, 0);
        Assert.True(Eventually(() => channel.IsFinished));
        var events = ReadAll(channel);
        Assert.Equal(4, events.Count(e => e.Kind == GuestEventKind.Stdout));
        Assert.Equal($"{(1024 * 1024) - GuestChannel.EventOverheadBytes} bytes of output were discarded because it was not read quickly enough.", events[^1].Message);
    }

    [Fact]
    public void OutputThatIsReadGivesItsBufferBackToTheChannelAndTheSession()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        var channels = Enumerable.Range(0, 4).Select(_ => client.Start(["x"])).ToList();
        foreach (var stderr in new[] { false, true, false, true })
        {
            FillTheSession(fake, stderr);
            foreach (var channel in channels)
            {
                for (var i = 0; i < 4; i++)
                {
                    var ev = channel.Read(TimeSpan.FromSeconds(5));
                    Assert.NotNull(ev);
                    Assert.Equal(stderr ? GuestEventKind.Stderr : GuestEventKind.Stdout, ev.Kind);
                }
            }
        }
    }

    [Fact]
    public void AChannelKeepsAtMostSixteenThousandUnreadEventsEvenWhenTheyAreEmpty()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait);
        var channel = client.Start(["x"]);
        for (var i = 0; i < GuestChannel.MaxBufferedEvents + 5; i++)
        {
            Output(fake, 1, 0);
        }

        Exit(fake, 1, 0);
        Assert.True(Eventually(() => channel.IsFinished)); // every frame before the exit has been handled
        var events = ReadAll(channel);
        Assert.Equal(GuestChannel.MaxBufferedEvents, events.Count(e => e.Kind == GuestEventKind.Stdout));
        Assert.Equal(GuestEventKind.Exit, events[^1].Kind);
    }

    /// <summary>Wraps the scripted agent and counts how often the client flushes what it wrote.</summary>
    private sealed class FlushCounter(FakeAgentStream inner) : Stream
    {
        public int Flushes;
        public int Writes;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => Interlocked.Increment(ref Flushes);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref Writes);
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Interlocked.Increment(ref Writes);
            inner.Write(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void EveryFrameIsFlushedAsItIsWritten()
    {
        var counter = new FlushCounter(new FakeAgentStream());
        using var client = GuestClient.FromStream(counter, Wait);
        var channel = client.Start(["x"]);
        channel.Write("abc"u8);
        channel.CloseStdin();
        Assert.Equal(3, counter.Writes);
        Assert.Equal(3, counter.Flushes);
    }

    [Fact]
    public void WhateverAStartThatTimedOutPrintsAfterwardsIsNotKeptOrCountedAgainstTheSession()
    {
        var fake = new FakeAgentStream(autoStart: false);
        using var client = GuestClient.FromStream(fake, Wait);
        Assert.Throws<TimeoutException>(() => client.Start(["slow"], timeout: TimeSpan.FromMilliseconds(200)));
        fake.AutoStart = true;
        var channels = Enumerable.Range(0, 4).Select(_ => client.Start(["x"])).ToList();
        Assert.Equal([2u, 3u, 4u, 5u], channels.Select(c => c.Id));
        for (var i = 0; i < 4; i++)
        {
            Output(fake, 1, (1024 * 1024) - GuestChannel.EventOverheadBytes); // for the channel that was given up on
        }

        for (var i = 0; i < 4; i++)
        {
            foreach (var channel in channels)
            {
                Output(fake, channel.Id, (1024 * 1024) - GuestChannel.EventOverheadBytes);
            }
        }

        Exit(fake, 5, 0);
        Assert.True(Eventually(() => channels[3].IsFinished));
        foreach (var channel in channels)
        {
            Assert.Equal(4, ReadAll(channel).Count(e => e.Kind == GuestEventKind.Stdout));
        }
    }

    [Fact]
    public async Task AWriterThatWaitedForTheLockWhileAnotherFailedIsToldTheConnectionIsClosedNotTriedOnADeadStream()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait, TimeSpan.FromSeconds(20));
        var channel = client.Start(["x"]);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        fake.OnWrite = _ =>
        {
            entered.Set();
            release.Wait();
            throw new IOException("the pipe broke");
        };
        var first = Task.Run(() => Assert.Throws<GuestException>(() => channel.Write("a"u8)));
        Assert.True(entered.Wait(Wait));
        var second = Task.Run(() => Assert.Throws<GuestException>(() => channel.Kill()));
        Thread.Sleep(300); // the second writer is waiting for the lock by now
        release.Set();
        Assert.Contains("failed", (await first).Message);
        Assert.StartsWith("The guest connection is closed", (await second).Message);
    }

    [Fact]
    public async Task ACallOnAConnectionThatHasAlreadyFailedDoesNotWaitForTheLockAnotherWriterHolds()
    {
        var fake = new FakeAgentStream();
        using var client = GuestClient.FromStream(fake, Wait, TimeSpan.FromSeconds(20));
        var channel = client.Start(["x"]);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        fake.OnWrite = _ =>
        {
            entered.Set();
            release.Wait();
        };
        var holder = Task.Run(() => channel.Write("a"u8));
        try
        {
            Assert.True(entered.Wait(Wait));
            var bad = new byte[9];
            BitConverter.TryWriteBytes(bad, 2u);
            fake.Inject(bad);
            Assert.True(Eventually(() => client.IsClosed));
            var started = DateTime.UtcNow;
            Assert.Throws<GuestException>(() => channel.Kill());
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "a closed connection must refuse at once, not after the write timeout");
        }
        finally
        {
            release.Set();
            await holder.WaitAsync(Wait);
        }
    }
}


/// <summary>Fifth mutation sweep: the guest session table, against scripted streams and a clock the test moves.</summary>
public sealed class Sweep5TableTests
{
    private static readonly Guid Vm = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly Policy GuestExec = Policy.Parse("read,guest-exec", null);
    private const string Alice = "S-1-5-21-1-2-3-1001";
    private const string Bob = "S-1-5-21-1-2-3-1002";

    private sealed class Rig : IDisposable
    {
        public readonly List<FakeAgentStream> Streams = [];
        public readonly List<TimeSpan> Timeouts = [];
        public readonly ManualTime Time = new();
        public readonly GuestSessionTable Table;

        /// <param name="finishAtOnce">Every started process has already exited when its start is confirmed.</param>
        public Rig(TimeSpan? idle = null, bool finishAtOnce = false, bool manualTime = true)
        {
            Table = new GuestSessionTable(
                (_, timeout) =>
                {
                    lock (Timeouts)
                    {
                        Timeouts.Add(timeout);
                    }

                    var stream = new FakeAgentStream();
                    if (finishAtOnce)
                    {
                        stream.AutoStart = false;
                        stream.OnWrite = frame =>
                        {
                            if ((FrameType)frame[4] == FrameType.Start)
                            {
                                var channel = BitConverter.ToUInt32(frame, 5);
                                stream.Inject(Frame.EncodeJson(FrameType.Started, channel, new StartedMessage(1000 + (int)channel), AgentJson.Default.StartedMessage));
                                stream.Inject(Frame.EncodeJson(FrameType.Exit, channel, new ExitMessage(0), AgentJson.Default.ExitMessage));
                            }
                        };
                    }

                    lock (Streams)
                    {
                        Streams.Add(stream);
                    }

                    return GuestClient.FromStream(stream, Wait);
                },
                idle,
                manualTime ? Time : null);
        }

        public void Dispose() => Table.Dispose();
    }

    /// <summary>A frame whose length is too short: the client's reader ends and the connection is closed.</summary>
    private static void Break(FakeAgentStream stream)
    {
        var bad = new byte[9];
        BitConverter.TryWriteBytes(bad, 2u);
        stream.Inject(bad);
    }

    private static void WaitForDisconnect(GuestSessionTable table, long session)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until)
        {
            try
            {
                table.Hello(Alice, session);
            }
            catch (HyperWardException ex) when (ex.Code == ErrorCode.Disconnected)
            {
                return;
            }

            Thread.Sleep(10);
        }

        throw new TimeoutException("the session never saw its connection fail");
    }

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    [Fact]
    public void TheDocumentedLimitsAreTheseNumbers()
    {
        Assert.Equal(8, GuestSessionTable.MaxPerOwner);
        Assert.Equal(64, GuestSessionTable.MaxChannelsPerSession);
        Assert.Equal(256, GuestSessionTable.MaxTrackedChannelsPerSession);
        Assert.Equal(TimeSpan.FromMinutes(5), GuestSessionTable.MaxOpenTimeout);
        Assert.Equal(TimeSpan.FromMinutes(15), GuestSessionTable.DefaultIdleTimeout);
        Assert.Equal(128L * 1024 * 1024, GuestSessionTable.MaxBufferedBytesPerOwner);
        using var rig = new Rig(TimeSpan.FromSeconds(7));
        Assert.Equal(TimeSpan.FromSeconds(7), rig.Table.IdleTimeout);
        using var defaults = new Rig();
        Assert.Equal(GuestSessionTable.DefaultIdleTimeout, defaults.Table.IdleTimeout);
    }

    [Fact]
    public void ASessionIsClosedAtExactlyTheDefaultIdleTimeAndNotASecondBefore()
    {
        using var rig = new Rig();
        rig.Table.Open(Alice, GuestExec, Vm, Wait);
        rig.Time.Advance(TimeSpan.FromMinutes(14) + TimeSpan.FromSeconds(59));
        Assert.Equal(0, rig.Table.ExpireIdle());
        Assert.Equal(1, rig.Table.Count);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, rig.Table.ExpireIdle());
        Assert.Equal(0, rig.Table.Count);
        Assert.True(rig.Streams[0].Disposed.IsSet, "an expired session's connection is closed");
    }

    [Fact]
    public void ASessionOpenedLongAfterTheClockStartedIsIdleFromWhenItWasOpened()
    {
        using var rig = new Rig();
        rig.Time.Advance(TimeSpan.FromHours(1));
        rig.Table.Open(Alice, GuestExec, Vm, Wait);
        Assert.Equal(0, rig.Table.ExpireIdle());
        Assert.Equal(1, rig.Table.Count);
    }

    [Fact]
    public void OpeningFirstClosesTheSessionsThatWentIdle()
    {
        using var rig = new Rig(TimeSpan.FromMinutes(1));
        rig.Table.Open(Alice, GuestExec, Vm, Wait);
        rig.Time.Advance(TimeSpan.FromMinutes(2));
        rig.Table.Open(Bob, GuestExec, Vm, Wait);
        Assert.Equal(1, rig.Table.Count);
        Assert.True(rig.Streams[0].Disposed.IsSet);
        Assert.False(rig.Streams[1].Disposed.IsSet);
    }

    [Fact]
    public async Task AnyCallThatNamesTheSessionCountsAsATouchAndSoDoesTheEndOfAWaitingRead()
    {
        using var rig = new Rig(TimeSpan.FromSeconds(60));
        var session = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        rig.Time.Advance(TimeSpan.FromSeconds(50));
        rig.Table.Hello(Alice, session); // touched at 50 s
        rig.Time.Advance(TimeSpan.FromSeconds(50));
        Assert.Equal(0, rig.Table.ExpireIdle()); // 100 s since the open, 50 s since the touch
        var channel = rig.Table.Start(Alice, GuestExec, session, ["x"], null, null);

        var read = Task.Run(() => rig.Table.Read(Alice, session, channel, TimeSpan.FromSeconds(20)));
        Assert.True(SpinWait.SpinUntil(() => rig.Table.ReadsWaiting(session) == 1, Wait)); // the read has named the session, at 100 s
        rig.Time.Advance(TimeSpan.FromSeconds(50));
        rig.Streams[0].Inject(Frame.Encode(FrameType.Stdout, channel, "x"u8));
        Assert.Equal(GuestEventKind.Stdout, (await read).Kind); // the wait ended at 150 s, which touches again
        rig.Time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(0, rig.Table.ExpireIdle()); // 170 s: 20 s since the end of the read, 70 s since it began
        Assert.Equal(1, rig.Table.Count);
    }

    [Fact]
    public void TheOpenTimeoutIsPassedOnAndNeverZeroNegativeOrMoreThanFiveMinutes()
    {
        using var rig = new Rig();
        var max = GuestSessionTable.MaxOpenTimeout;
        foreach (var asked in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), max, max + TimeSpan.FromTicks(1), TimeSpan.FromDays(1) })
        {
            rig.Table.Open(Alice, GuestExec, Vm, asked);
            rig.Table.CloseAll();
        }

        Assert.Equal(Enumerable.Repeat(max, 5), rig.Timeouts);
        rig.Table.Open(Alice, GuestExec, Vm, TimeSpan.FromTicks(1));
        rig.Table.Open(Alice, GuestExec, Vm, max - TimeSpan.FromTicks(1));
        Assert.Equal([TimeSpan.FromTicks(1), max - TimeSpan.FromTicks(1)], rig.Timeouts.Skip(5));
    }

    [Fact]
    public void AnOwnerHoldsEightSessionsNotNineAndAnotherOwnersAreNotCounted()
    {
        using var rig = new Rig();
        var handles = Enumerable.Range(0, 8).Select(_ => rig.Table.Open(Alice, GuestExec, Vm, Wait)).ToList();
        Assert.Equal(Enumerable.Range(1, 8).Select(i => (long)i), handles);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => rig.Table.Open(Alice, GuestExec, Vm, Wait)));
        Assert.Equal(9L, rig.Table.Open(Bob, GuestExec, Vm, Wait));
        rig.Table.Close(Alice, handles[0]);
        Assert.Equal(10L, rig.Table.Open(Alice, GuestExec, Vm, Wait));
    }

    [Fact]
    public void ASessionWhoseConnectionFailedIsRefusedAsDisconnectedAndDroppedWhenNothingIsUnreadInIt()
    {
        using var rig = new Rig();
        var session = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        Break(rig.Streams[0]);
        WaitForDisconnect(rig.Table, session);
        Assert.Equal(0, rig.Table.Count);
        Assert.True(rig.Streams[0].Disposed.IsSet);
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => rig.Table.Hello(Alice, session)));
    }

    [Fact]
    public void ADeadSessionWithUnreadChannelsStaysUntilTheyAreReadAndEveryCallOnItSaysDisconnected()
    {
        using var rig = new Rig();
        var session = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        var channel = rig.Table.Start(Alice, GuestExec, session, ["x"], null, null);
        Break(rig.Streams[0]);
        // The failure ends the channel with an error event, which is still there to be read.
        var ev = rig.Table.Read(Alice, session, channel, Wait);
        Assert.Equal(GuestEventKind.Error, ev.Kind);
        Assert.Equal(0, rig.Table.Count); // read to its end: the dead session is dropped

        var other = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        var other2 = rig.Table.Start(Alice, GuestExec, other, ["x"], null, null);
        Break(rig.Streams[1]);
        WaitForDisconnect(rig.Table, other);
        Assert.Equal(1, rig.Table.Count); // the unread error event keeps it
        Assert.Equal(0, rig.Table.ExpireIdle());
        Assert.Equal(1, rig.Table.Count);
        Assert.Equal(ErrorCode.Disconnected, CodeOf(() => rig.Table.Hello(Alice, other)));
        Assert.Equal(ErrorCode.Disconnected, CodeOf(() => rig.Table.Write(Alice, GuestExec, other, other2, "a"u8)));
        Assert.Equal(ErrorCode.Disconnected, CodeOf(() => rig.Table.Resize(Alice, other, other2, 10, 10)));
        Assert.Equal(ErrorCode.Disconnected, CodeOf(() => rig.Table.Kill(Alice, other, other2)));
        Assert.Equal(GuestEventKind.Error, rig.Table.Read(Alice, other, other2, Wait).Kind);
        Assert.Equal(0, rig.Table.Count);
    }

    [Fact]
    public void ADeadSessionWithNothingUnreadIsDroppedByTheNextSweepWithoutBeingCountedAsClosedByIt()
    {
        using var rig = new Rig();
        rig.Table.Open(Alice, GuestExec, Vm, Wait);
        rig.Table.Open(Alice, GuestExec, Vm, Wait); // stays live and empty
        Break(rig.Streams[0]);
        Assert.True(SpinWait.SpinUntil(() => { rig.Table.ExpireIdle(); return rig.Table.Count == 1; }, 10_000));
        Assert.Equal(0, rig.Table.ExpireIdle()); // dropping a dead session is not an expiry
        Assert.Equal(1, rig.Table.Count); // a live session with no channels is not dead
        Assert.True(rig.Streams[0].Disposed.IsSet);
        Assert.False(rig.Streams[1].Disposed.IsSet);
    }

    [Fact]
    public void ExpireIdleAndCloseAllReportHowManyTheyClosedAndCloseTheirConnections()
    {
        using var rig = new Rig(TimeSpan.FromMinutes(1));
        rig.Table.Open(Alice, GuestExec, Vm, Wait);
        rig.Table.Open(Bob, GuestExec, Vm, Wait);
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, rig.Table.ExpireIdle());
        Assert.All(rig.Streams, s => Assert.True(s.Disposed.IsSet));

        rig.Table.Open(Alice, GuestExec, Vm, Wait);
        rig.Table.Open(Bob, GuestExec, Vm, Wait);
        rig.Table.Open(Bob, GuestExec, Vm, Wait);
        Assert.Equal(3, rig.Table.CloseAll());
        Assert.Equal(0, rig.Table.Count);
        Assert.All(rig.Streams, s => Assert.True(s.Disposed.IsSet));
        Assert.Equal(0, rig.Table.CloseAll());
    }

    [Fact]
    public void OnlyTheOwnerCanCloseASessionAndClosingItClosesTheConnection()
    {
        using var rig = new Rig();
        var session = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        rig.Table.Close(Bob, session);
        Assert.Equal(1, rig.Table.Count);
        Assert.False(rig.Streams[0].Disposed.IsSet);
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => rig.Table.Hello(Bob, session)));
        rig.Table.Close(Alice, session);
        Assert.Equal(0, rig.Table.Count);
        Assert.True(rig.Streams[0].Disposed.IsSet);
        rig.Table.Close(Alice, session); // closing twice is harmless
    }

    [Fact]
    public void ASessionTracksTwoHundredAndFiftySixFinishedProcessesAndRefusesTheNextButFinishedOnesDoNotCountAsRunning()
    {
        using var rig = new Rig(finishAtOnce: true);
        var session = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        for (var i = 0; i < GuestSessionTable.MaxTrackedChannelsPerSession; i++)
        {
            rig.Table.Start(Alice, GuestExec, session, ["x"], null, null);
        }

        var ex = Assert.Throws<HyperWardException>(() => rig.Table.Start(Alice, GuestExec, session, ["x"], null, null));
        Assert.Equal(ErrorCode.InvalidState, ex.Code);
        Assert.Contains("256 processes", ex.Message);
    }

    [Fact]
    public void ProcessesThatAreStartedAndReadOneAfterAnotherNeverUseUpTheRunningLimit()
    {
        using var rig = new Rig(finishAtOnce: true);
        var session = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        for (var i = 0; i < GuestSessionTable.MaxChannelsPerSession + 6; i++)
        {
            var channel = rig.Table.Start(Alice, GuestExec, session, ["x"], null, null);
            Assert.Equal(GuestEventKind.Exit, rig.Table.Read(Alice, session, channel, Wait).Kind);
        }
    }

    [Fact]
    public void TheSixtyFourthRunningProcessStartsAndTheSixtyFifthIsRefusedWithTheLimitInTheMessage()
    {
        using var rig = new Rig();
        var session = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        for (var i = 0; i < 64; i++)
        {
            rig.Table.Start(Alice, GuestExec, session, ["x"], null, null);
        }

        var ex = Assert.Throws<HyperWardException>(() => rig.Table.Start(Alice, GuestExec, session, ["x"], null, null));
        Assert.Equal(ErrorCode.InvalidState, ex.Code);
        Assert.Contains("At most 64 processes", ex.Message);
    }

    [Fact]
    public void AnUnknownChannelIsNotFoundForEveryCallThatNamesOne()
    {
        using var rig = new Rig();
        var session = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => rig.Table.Read(Alice, session, 99, TimeSpan.Zero)));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => rig.Table.Write(Alice, GuestExec, session, 99, "a"u8)));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => rig.Table.Resize(Alice, session, 99, 1, 1)));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => rig.Table.Kill(Alice, session, 99)));
    }

    [Fact]
    public void AnEmptyWriteClosesStdinAndANonEmptyOneSendsTheBytes()
    {
        using var rig = new Rig();
        var session = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        var channel = rig.Table.Start(Alice, GuestExec, session, ["x"], null, null);
        var lengths = new List<int>();
        rig.Streams[0].OnWrite = frame => lengths.Add(frame.Length - 9);
        rig.Table.Write(Alice, GuestExec, session, channel, "abc"u8);
        rig.Table.Write(Alice, GuestExec, session, channel, []);
        Assert.Equal([3, 0], lengths);
    }

    [Fact]
    public void AReadThatTimesOutIsTimeoutAndASessionThatNeverReceivedAnEventIsNotDropped()
    {
        using var rig = new Rig();
        var session = rig.Table.Open(Alice, GuestExec, Vm, Wait);
        var channel = rig.Table.Start(Alice, GuestExec, session, ["x"], null, null);
        Assert.Equal(ErrorCode.Timeout, CodeOf(() => rig.Table.Read(Alice, session, channel, TimeSpan.FromMilliseconds(20))));
        Assert.Equal(1, rig.Table.Count);
    }
}


/// <summary>Fifth mutation sweep: the agent's session and child processes, driven with raw frames against the real Session over loopback.</summary>
public sealed class Sweep5AgentTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly List<IDisposable> _cleanup = [];

    public void Dispose()
    {
        foreach (var d in _cleanup)
        {
            d.Dispose();
        }
    }

    /// <summary>The agent's Session on one end of a loopback connection and the test on the other, speaking frames.</summary>
    private sealed class Raw : IDisposable
    {
        private readonly TcpClient _client = new();
        private readonly TcpClient _side;
        private readonly NetworkStream _stream;
        public readonly Task Ended;

        public Raw(Action<string>? log = null, Func<StartMessage, IChildProcess>? children = null)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var accept = listener.AcceptTcpClientAsync();
            _client.Connect((IPEndPoint)listener.LocalEndpoint);
            _side = accept.Result;
            listener.Stop();
            Ended = Task.Run(async () => await new Session(_side.GetStream(), log ?? (_ => { })) { ChildFactory = children }.RunAsync());
            _stream = _client.GetStream();
        }

        public void Send(byte[] frame) => _stream.Write(frame);

        public void Start(uint channel, string file, string? args, PtySize? pty = null, string? cwd = null) =>
            Send(Frame.EncodeJson(FrameType.Start, channel, new StartMessage(file, args, cwd, pty), AgentJson.Default.StartMessage));

        public async Task<Frame?> Next(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                return await Frame.ReadAsync(_stream, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        /// <summary>Everything the agent sends until a frame matches, or until it has been quiet for <paramref name="quiet"/>.</summary>
        public async Task<List<Frame>> Until(Func<Frame, bool> stop, TimeSpan? quiet = null)
        {
            var frames = new List<Frame>();
            while (await Next(quiet ?? Wait) is { } frame)
            {
                frames.Add(frame);
                if (stop(frame))
                {
                    break;
                }
            }

            return frames;
        }

        public void Dispose()
        {
            _client.Dispose();
            _side.Dispose();
        }
    }

    private Raw Connect()
    {
        var raw = new Raw();
        _cleanup.Add(raw);
        return raw;
    }

    private static bool Is(Frame f, FrameType type, uint channel) => f.Type == type && f.Channel == channel;

    private static string Text(Frame f) => Encoding.UTF8.GetString(f.Payload);

    [Fact]
    public async Task TheAgentSaysHelloFirstWithItsNameAProtocolVersionOfOneAndTheOs()
    {
        var raw = Connect();
        var hello = await raw.Next(Wait);
        Assert.Equal(FrameType.Hello, hello!.Value.Type);
        Assert.Equal(0u, hello.Value.Channel);
        var message = System.Text.Json.JsonSerializer.Deserialize(hello.Value.Payload, AgentJson.Default.HelloMessage)!;
        Assert.Equal("hyperward-agent", message.Agent);
        Assert.Equal(1, message.Version);
        Assert.Equal(1, Session.ProtocolVersion);
        Assert.False(string.IsNullOrWhiteSpace(message.Os));
    }

    [Fact]
    public async Task AFrameTheAgentNeverReceivesIsAnsweredWithAnErrorThatNamesItsType()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Send(Frame.Encode((FrameType)0x20, 5, []));
        var error = await raw.Next(Wait);
        Assert.Equal(FrameType.Error, error!.Value.Type);
        Assert.Equal(5u, error.Value.Channel);
        Assert.Equal("Unexpected frame type 0x20.", System.Text.Json.JsonSerializer.Deserialize(error.Value.Payload, AgentJson.Default.ErrorMessage)!.Message);
        raw.Send(Frame.Encode(FrameType.Exit, 6, []));
        var second = await raw.Next(Wait);
        Assert.Equal(FrameType.Error, second!.Value.Type);
        Assert.Contains("0x15", Text(second.Value));
    }

    [Fact]
    public async Task InputForAChannelThatIsNotRunningIsIgnoredNotAnswered()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Send(Frame.Encode(FrameType.Stdin, 77, "late"u8));
        raw.Send(Frame.Encode(FrameType.Resize, 77, """{"cols":10,"rows":10}"""u8));
        raw.Send(Frame.Encode(FrameType.Kill, 77, []));
        raw.Start(1, "cmd.exe", "/c exit 3");
        var frames = await raw.Until(f => Is(f, FrameType.Exit, 1));
        Assert.Equal([(FrameType.Started, 1u), (FrameType.Exit, 1u)], frames.Select(f => (f.Type, f.Channel)));
    }

    [Fact]
    public async Task ABadFrameLengthEndsTheSessionWithoutAnException()
    {
        var raw = Connect();
        await raw.Next(Wait);
        var bad = new byte[9];
        BitConverter.TryWriteBytes(bad, 2u);
        raw.Send(bad);
        await raw.Ended.WaitAsync(Wait);
        Assert.True(raw.Ended.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task AStartMessageThatIsNullOrNamesNoProgramIsAnErrorForThatChannelAndStartsNothing()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Send(Frame.Encode(FrameType.Start, 3, "null"u8));
        var empty = await raw.Next(Wait);
        Assert.Equal((FrameType.Error, 3u), (empty!.Value.Type, empty.Value.Channel));
        Assert.Contains("Empty start message.", Text(empty.Value));
        raw.Start(4, @"C:\no\such\program.exe", null);
        var missing = await raw.Next(Wait);
        Assert.Equal((FrameType.Error, 4u), (missing!.Value.Type, missing.Value.Channel));
        Assert.Null(await raw.Next(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task TheReportedPidIsTheProcessThatWasStarted()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Start(1, "cmd.exe", "/c ping -n 20 127.0.0.1 >nul");
        var started = await raw.Next(Wait);
        var pid = System.Text.Json.JsonSerializer.Deserialize(started!.Value.Payload, AgentJson.Default.StartedMessage)!.Pid;
        Assert.True(pid > 0);
        using var process = System.Diagnostics.Process.GetProcessById(pid);
        Assert.Equal("cmd", process.ProcessName, ignoreCase: true);
        raw.Send(Frame.Encode(FrameType.Kill, 1, []));
        await raw.Until(f => Is(f, FrameType.Exit, 1));
    }

    [Fact]
    public async Task AChannelThatIsRunningCannotBeStartedAgainButOneThatHasEndedCanBe()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Start(1, "cmd.exe", "/c ping -n 30 127.0.0.1 >nul");
        Assert.Equal(FrameType.Started, (await raw.Next(Wait))!.Value.Type);
        raw.Start(1, "cmd.exe", "/c echo second");
        var refused = await raw.Next(Wait);
        Assert.Equal(FrameType.Error, refused!.Value.Type);
        Assert.Contains("Channel 1 is in use.", Text(refused.Value));
        // The first process is still the one on the channel: killing the channel ends it, once.
        raw.Send(Frame.Encode(FrameType.Kill, 1, []));
        var exit = await raw.Next(Wait);
        Assert.Equal(FrameType.Exit, exit!.Value.Type);
        Assert.Null(await raw.Next(TimeSpan.FromMilliseconds(500)));

        raw.Start(1, "cmd.exe", "/c exit 0");
        var frames = await raw.Until(f => Is(f, FrameType.Exit, 1));
        Assert.Equal([FrameType.Started, FrameType.Exit], frames.Select(f => f.Type));
    }

    [Fact]
    public async Task StdinUpToTheLimitIsQueuedForAProcessThatDoesNotReadItAndOneByteMoreKillsItWithOneError()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Start(1, "cmd.exe", "/c ping -n 60 127.0.0.1 >nul");
        Assert.Equal(FrameType.Started, (await raw.Next(Wait))!.Value.Type);
        var megabyte = new byte[1024 * 1024];
        for (var i = 0; i < 4; i++)
        {
            raw.Send(Frame.Encode(FrameType.Stdin, 1, megabyte));
        }

        // Four megabytes are waiting: exactly the limit, which is allowed.
        Assert.Null(await raw.Next(TimeSpan.FromSeconds(2)));
        raw.Send(Frame.Encode(FrameType.Stdin, 1, new byte[1]));
        raw.Send(Frame.Encode(FrameType.Stdin, 1, megabyte));
        raw.Send(Frame.Encode(FrameType.Stdin, 1, new byte[1]));
        var frames = await raw.Until(f => Is(f, FrameType.Exit, 1));
        Assert.Equal(FrameType.Error, frames[0].Type);
        Assert.Contains("too much input", Text(frames[0]));
        // Whatever else was queued is dropped quietly: the host was told once.
        var late = await raw.Until(_ => false, TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(frames.Concat(late), f => f.Type == FrameType.Error && f != frames[0]);
    }

    [Fact]
    public async Task StdinFramesReachTheProcessInTheOrderTheyWereSent()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Start(1, "findstr.exe", ".");
        Assert.Equal(FrameType.Started, (await raw.Next(Wait))!.Value.Type);
        const int lines = 400;
        for (var i = 0; i < lines; i++)
        {
            raw.Send(Frame.Encode(FrameType.Stdin, 1, Encoding.ASCII.GetBytes($"line{i:D4}\r\n")));
        }

        raw.Send(Frame.Encode(FrameType.Stdin, 1, []));
        var frames = await raw.Until(f => Is(f, FrameType.Exit, 1));
        var output = string.Concat(frames.Where(f => f.Type == FrameType.Stdout).Select(Text));
        Assert.Equal(string.Concat(Enumerable.Range(0, lines).Select(i => $"line{i:D4}\r\n")), output);
    }

    [Fact]
    public async Task APseudoConsoleStartsAtTheSizeAskedForAndOutputIsStdoutOnly()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Start(1, "cmd.exe", "/c mode con", new PtySize(100, 30));
        var frames = await raw.Until(f => Is(f, FrameType.Exit, 1));
        Assert.DoesNotContain(frames, f => f.Type == FrameType.Stderr);
        var output = string.Concat(frames.Where(f => f.Type == FrameType.Stdout).Select(Text));
        Assert.Matches(@"Lines:\s+30", output);
        Assert.Matches(@"Columns:\s+100", output);
    }

    [Fact]
    public async Task AResizeFrameChangesTheTerminalOfARunningPseudoConsole()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Start(1, "cmd.exe", null, new PtySize(80, 25));
        Assert.Equal(FrameType.Started, (await raw.Next(Wait))!.Value.Type);
        await raw.Until(f => f.Type == FrameType.Stdout && Text(f).Contains('>'));
        raw.Send(Frame.EncodeJson(FrameType.Resize, 1, new PtySize(132, 40), AgentJson.Default.PtySize));
        await Task.Delay(500);
        raw.Send(Frame.Encode(FrameType.Stdin, 1, "mode con\r\n"u8));
        var seen = new StringBuilder();
        var frames = await raw.Until(f =>
        {
            seen.Append(Text(f));
            return Regex.IsMatch(seen.ToString(), @"Columns:\s+132");
        });
        Assert.Matches(@"Lines:\s+40", seen.ToString());
        raw.Send(Frame.Encode(FrameType.Kill, 1, []));
        await raw.Until(f => Is(f, FrameType.Exit, 1));
    }

    [Fact]
    public async Task APseudoConsoleProcessKeepsItsArgumentsWorkingDirectoryAndExitCode()
    {
        var raw = Connect();
        await raw.Next(Wait);
        var dir = TestTemp.NewPath("hw-sweep5-cwd");
        Directory.CreateDirectory(dir);
        try
        {
            raw.Start(1, "cmd.exe", "/c cd & exit 7", new PtySize(120, 30), dir);
            var frames = await raw.Until(f => Is(f, FrameType.Exit, 1));
            Assert.Contains(dir, string.Concat(frames.Where(f => f.Type == FrameType.Stdout).Select(Text)), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(7, System.Text.Json.JsonSerializer.Deserialize(frames[^1].Payload, AgentJson.Default.ExitMessage)!.ExitCode);
        }
        finally
        {
            Directory.Delete(dir);
        }
    }

    [Fact]
    public async Task APseudoConsoleProgramWhosePathHasASpaceIsStartedAndNotAProgramNamedByTheFirstWordOfIt()
    {
        var token = "hw-sweep5-" + Guid.NewGuid().ToString("N");
        var dir = Path.Combine(Path.GetTempPath(), token + " dir");
        var decoy = Path.Combine(Path.GetTempPath(), token + ".exe");
        Directory.CreateDirectory(dir);
        try
        {
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var copy = Path.Combine(dir, "cmd copy.exe");
            File.Copy(cmd, copy);
            // Without quotes the first word of the path, up to the space, names a program too: the decoy, which is not a shell.
            File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), decoy);
            var raw = Connect();
            await raw.Next(Wait);
            raw.Start(1, copy, "/c echo spaced", new PtySize(100, 30));
            var frames = await raw.Until(f => f.Type is FrameType.Exit or FrameType.Error);
            Assert.Equal(FrameType.Exit, frames[^1].Type);
            Assert.Contains("spaced", string.Concat(frames.Where(f => f.Type == FrameType.Stdout).Select(Text)));
        }
        finally
        {
            foreach (var path in new[] { Path.Combine(dir, "cmd copy.exe"), decoy })
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                }
            }

            try
            {
                TestTemp.Delete(dir);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task InputForAProcessThatHasGoneAwayIsReportedAsAStdinErrorForThatChannel()
    {
        var raw = Connect();
        await raw.Next(Wait);
        // Long enough that the input below arrives while the process is still there, even on a machine that is slow to deliver it.
        raw.Start(1, "cmd.exe", "/c ping -n 6 127.0.0.1 >nul");
        Assert.Equal(FrameType.Started, (await raw.Next(Wait))!.Value.Type);
        raw.Send(Frame.Encode(FrameType.Stdin, 1, new byte[1024 * 1024])); // more than a pipe holds: the write waits for a reader
        var frames = await raw.Until(f => Is(f, FrameType.Exit, 1));
        frames.AddRange(await raw.Until(_ => false, TimeSpan.FromSeconds(2)));
        var errors = frames.Where(f => f.Type == FrameType.Error).ToList();
        Assert.Single(errors);
        Assert.Equal(1u, errors[0].Channel);
        Assert.StartsWith("stdin: ", System.Text.Json.JsonSerializer.Deserialize(errors[0].Payload, AgentJson.Default.ErrorMessage)!.Message);
    }

    [Fact]
    public async Task APipeProcessHasItsArgumentsWorkingDirectoryAndSeparateStderr()
    {
        var raw = Connect();
        await raw.Next(Wait);
        var dir = TestTemp.NewPath("hw-sweep5-cwd");
        Directory.CreateDirectory(dir);
        try
        {
            raw.Start(1, "cmd.exe", "/c cd & echo oops 1>&2", null, dir);
            var frames = await raw.Until(f => Is(f, FrameType.Exit, 1));
            Assert.Contains(dir, string.Concat(frames.Where(f => f.Type == FrameType.Stdout).Select(Text)), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("oops", string.Concat(frames.Where(f => f.Type == FrameType.Stderr).Select(Text)));
        }
        finally
        {
            Directory.Delete(dir);
        }
    }

    [Fact]
    public async Task ALargeOutputArrivesWholeWithNothingTruncatedPerRead()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Start(1, "cmd.exe", "/c for /l %i in (1,1,20000) do @echo 0123456789abcdef");
        var frames = await raw.Until(f => Is(f, FrameType.Exit, 1));
        var total = frames.Where(f => f.Type == FrameType.Stdout).Sum(f => f.Payload.Length);
        Assert.Equal(20000 * 18, total);
    }

    [Fact]
    public async Task KillingAProcessKillsTheProgramsItStartedToo()
    {
        var marker = $"127.{Random.Shared.Next(1, 255)}.{Random.Shared.Next(1, 255)}.{Random.Shared.Next(1, 255)}"; // an address of its own, so that no other run's ping is mistaken for this one
        var raw = Connect();
        await raw.Next(Wait);
        raw.Start(1, "cmd.exe", $"/c ping -n 61 {marker} >nul");
        Assert.Equal(FrameType.Started, (await raw.Next(Wait))!.Value.Type);
        try
        {
            Assert.True(await Eventually(async () => (await PingsOf(marker)).Count > 0), "the ping the shell started never appeared");
            raw.Send(Frame.Encode(FrameType.Kill, 1, []));
            await raw.Until(f => Is(f, FrameType.Exit, 1));
            Assert.True(await Eventually(async () => (await PingsOf(marker)).Count == 0), "the program the killed process started is still running");
        }
        finally
        {
            foreach (var pid in await PingsOf(marker))
            {
                try
                {
                    System.Diagnostics.Process.GetProcessById(pid).Kill();
                }
                catch (ArgumentException)
                {
                }
            }
        }
    }

    [Fact]
    public async Task KillingAPseudoConsoleProcessEndsItWithAnExitEvent()
    {
        var raw = Connect();
        await raw.Next(Wait);
        raw.Start(1, "cmd.exe", "/c ping -n 60 127.0.0.1 >nul", new PtySize(100, 30));
        Assert.Equal(FrameType.Started, (await raw.Next(Wait))!.Value.Type);
        raw.Send(Frame.Encode(FrameType.Kill, 1, []));
        var frames = await raw.Until(f => Is(f, FrameType.Exit, 1), TimeSpan.FromSeconds(20));
        Assert.True(frames.Count > 0 && frames[^1].Type == FrameType.Exit, "the process was not killed");
    }

    /// <summary>A process that reads all the input it is given at once and says so. It ends when its input ends.</summary>
    private sealed class ConsumingChild : IChildProcess
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly SemaphoreSlim Consumed = new(0);
        public long Bytes;

        public int Pid => 1;

        public Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            Interlocked.Add(ref Bytes, data.Length);
            if (data.IsEmpty)
            {
                _exit.TrySetResult(0);
            }

            Consumed.Release();
            return Task.CompletedTask;
        }

        public void Resize(PtySize size)
        {
        }

        public void Kill() => _exit.TrySetResult(1);

        public Task<int> RunAsync(Func<int, ReadOnlyMemory<byte>, Task> onOutput, CancellationToken ct) => _exit.Task.WaitAsync(ct);

        public void Dispose() => Consumed.Dispose();
    }

    [Fact]
    public async Task InputThatTheProcessKeepsUpWithIsNeverCountedAgainstTheLimitHoweverMuchOfItThereIs()
    {
        // A fake process, because "keeps up" has to be a fact and not a guess about how fast a real one reads on a busy machine.
        var child = new ConsumingChild();
        using var raw = new Raw(children: _ => child);
        await raw.Next(Wait);
        raw.Start(1, "consumer", null);
        Assert.Equal(FrameType.Started, (await raw.Next(Wait))!.Value.Type);
        // A megabyte at a time, each read before the next is sent: eight megabytes in all, against a limit of four.
        var block = new byte[1024 * 1024];
        for (var i = 0; i < 8; i++)
        {
            raw.Send(Frame.Encode(FrameType.Stdin, 1, block));
            Assert.True(await child.Consumed.WaitAsync(Wait), $"block {i} never reached the process");
        }

        raw.Send(Frame.Encode(FrameType.Stdin, 1, []));
        var rest = await raw.Until(f => Is(f, FrameType.Exit, 1));
        Assert.Equal([FrameType.Exit], rest.Select(f => f.Type)); // nothing else was said: in particular no error
        Assert.Equal(8L * block.Length, Interlocked.Read(ref child.Bytes));
    }

    [Fact]
    public async Task AProcessThatClosesItsOutputAndKeepsRunningIsNotReportedAsExitedUntilItHas()
    {
        var raw = Connect();
        await raw.Next(Wait);
        // Closes its own standard output and error handles, then keeps running for two seconds and exits with 5.
        const string script = """
            Add-Type -MemberDefinition '[DllImport("kernel32.dll")] public static extern bool CloseHandle(System.IntPtr h); [DllImport("kernel32.dll")] public static extern System.IntPtr GetStdHandle(int n);' -Name K -Namespace W
            [W.K]::CloseHandle([W.K]::GetStdHandle(-11)) | Out-Null
            [W.K]::CloseHandle([W.K]::GetStdHandle(-12)) | Out-Null
            Start-Sleep -Seconds 2
            exit 5
            """;
        // Timed from before the start: the script sleeps 2 s, so however late this test reads the frames, an exit that waited
        // for the process cannot arrive sooner. (Timing from the Started frame failed when the test was slow to read it.)
        var timer = System.Diagnostics.Stopwatch.StartNew();
        raw.Start(1, "powershell.exe", "-NoProfile -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        var started = await raw.Next(Wait);
        Assert.Equal(FrameType.Started, started!.Value.Type);
        var frames = await raw.Until(f => f.Type is FrameType.Exit or FrameType.Error);
        Assert.NotEmpty(frames);
        Assert.Equal(FrameType.Exit, frames[^1].Type);
        // The output ended at once, but the process ran on: the exit is reported when it has really exited.
        Assert.True(timer.Elapsed > TimeSpan.FromSeconds(1), $"the exit was reported after {timer.Elapsed.TotalSeconds:F1} s, before the process could have ended");
    }

    private static async Task<bool> Eventually(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            if (DateTime.UtcNow > until)
            {
                return false;
            }

            await Task.Delay(200);
        }

        return true;
    }

    private static async Task<List<int>> PingsOf(string marker)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe", $"-NoProfile -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='ping.exe'\\\" | Where-Object {{ $_.CommandLine -like '*{marker}*' }} | ForEach-Object {{ $_.ProcessId }}\"")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = System.Diagnostics.Process.Start(psi)!;
        var text = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToList();
    }
}


/// <summary>Fifth mutation sweep: the agent's command line, by running the built agent.</summary>
public sealed class Sweep5ProgramTests
{
    private const string DefaultService = "91546693-5ed0-457d-a6fb-eb9646751e08";
    private const string ParentPartition = "a42e7cda-d03f-480c-9cc2-a4de20abb878";
    private const string WildcardPartition = "00000000-0000-0000-0000-000000000000";

    private sealed class Agent : IDisposable
    {
        private readonly System.Diagnostics.Process _process;
        private readonly List<string> _out = [];
        private readonly List<string> _err = [];

        public Agent(params string[] args)
        {
            var dll = typeof(Session).Assembly.Location;
            var psi = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(dll);
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            _process = new System.Diagnostics.Process { StartInfo = psi };
            _process.OutputDataReceived += (_, e) => Add(_out, e.Data);
            _process.ErrorDataReceived += (_, e) => Add(_err, e.Data);
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        private static void Add(List<string> list, string? line)
        {
            if (line is not null)
            {
                lock (list)
                {
                    list.Add(line);
                }
            }
        }

        public string Out
        {
            get
            {
                lock (_out)
                {
                    return string.Join('\n', _out);
                }
            }
        }

        public string Err
        {
            get
            {
                lock (_err)
                {
                    return string.Join('\n', _err);
                }
            }
        }

        public bool HasExited => _process.HasExited;

        public int ExitCode => _process.ExitCode;

        public bool WaitForExit(int seconds) => _process.WaitForExit(TimeSpan.FromSeconds(seconds));

        /// <summary>True when the pattern showed up on stdout or stderr; false when the process ended or the time ran out first.</summary>
        public bool WaitFor(Regex pattern, int seconds)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                if (pattern.IsMatch(Out) || pattern.IsMatch(Err))
                {
                    return true;
                }

                if (_process.HasExited)
                {
                    return pattern.IsMatch(Out) || pattern.IsMatch(Err);
                }

                Thread.Sleep(50);
            }

            return false;
        }

        public void Dispose()
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            _process.Dispose();
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void AnUnknownModeIsAUsageErrorWithExitCodeTwo()
    {
        using var agent = new Agent("--no-such-mode");
        Assert.True(agent.WaitForExit(30));
        Assert.Equal(2, agent.ExitCode);
        Assert.Contains("usage: hyperward-agent --hvsocket [service-guid] | --tcp-loopback [port]", agent.Err);
        Assert.DoesNotContain("LISTENING", agent.Out);
    }

    [Fact]
    public void TheTcpModeListensOnLoopbackOnTheRequestedPortAndSaysSoOnItsFirstLine()
    {
        var port = FreePort();
        using var agent = new Agent("--tcp-loopback", port.ToString());
        Assert.True(agent.WaitFor(new Regex("LISTENING"), 30), agent.Err);
        Assert.Equal($"LISTENING 127.0.0.1:{port}", agent.Out.Split('\n')[0].Trim());
    }

    [Fact]
    public async Task TheTcpModeWithoutAPortPicksOneServesHelloAndKeepsAcceptingConnections()
    {
        using var agent = new Agent("--tcp-loopback");
        Assert.True(agent.WaitFor(new Regex("LISTENING 127\\.0\\.0\\.1:\\d+"), 30), agent.Err);
        var port = int.Parse(Regex.Match(agent.Out, @"LISTENING 127\.0\.0\.1:(\d+)").Groups[1].Value);
        Assert.NotEqual(0, port);
        for (var i = 0; i < 2; i++)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var hello = await Frame.ReadAsync(client.GetStream(), cts.Token);
            Assert.Equal(FrameType.Hello, hello!.Value.Type);
        }
    }

    [Fact]
    public void ABadPortOrABadServiceIdEndsTheAgentAtOnceInsteadOfListeningOnADefault()
    {
        using var port = new Agent("--tcp-loopback", "not-a-port");
        Assert.True(port.WaitForExit(30), "a port that is not a number must not be ignored");
        Assert.NotEqual(0, port.ExitCode);
        using var service = new Agent("--hvsocket", "not-a-guid");
        Assert.True(service.WaitForExit(30), "a service id that is not a guid must not be ignored");
        Assert.NotEqual(0, service.ExitCode);
    }

    /// <summary>True when this machine has Hyper-V sockets at all (a socket of that family can be made).</summary>
    private static bool HasHyperVSockets()
    {
        try
        {
            using var probe = new Socket(HvSocketEndPoint.HyperV, SocketType.Stream, HvSocketEndPoint.RawProtocol);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    [Fact]
    public void WithNoArgumentAtAllTheAgentServesHyperVSocketsAndNotTcp()
    {
        if (!HasHyperVSockets())
        {
            return;
        }

        using var agent = new Agent();
        Assert.True(
            agent.WaitFor(new Regex($"hv:{ParentPartition}/{DefaultService}"), 60),
            "the default mode is the Hyper-V socket one, on the default service id: " + agent.Err + agent.Out);
        Assert.DoesNotContain("127.0.0.1", agent.Out);
        Assert.DoesNotContain("LISTENING hv:" + WildcardPartition, agent.Out);
    }

    [Fact]
    public void TheHyperVModeListensOnTheDefaultServiceOfTheVmsHostAndKeepsTryingWhileTheBusComesUp()
    {
        if (!HasHyperVSockets())
        {
            return; // no Hyper-V sockets here: nothing of the hvsocket path can be observed
        }

        using var agent = new Agent("--hvsocket");
        Assert.True(
            agent.WaitFor(new Regex($"hv:{ParentPartition}/{DefaultService}"), 60),
            "the agent must bind (or try to) the host partition on the default service id: " + agent.Err + agent.Out);
        Assert.DoesNotContain("127.0.0.1", agent.Out);
        if (agent.Err.Contains("failed"))
        {
            // The host is not a guest, so the bind fails: the agent retries for minutes rather than ending.
            Thread.Sleep(4000);
            Assert.False(agent.HasExited, "a failed bind during boot must be retried: " + agent.Err);
            Assert.Contains("retrying", agent.Err);
        }
    }

    [Fact]
    public void TheHyperVModeTakesTheServiceIdFromTheSecondArgumentAndOnlyTheWordWildcardSelectsAnyPartition()
    {
        if (!HasHyperVSockets())
        {
            return;
        }

        const string service = "22222222-2222-2222-2222-222222222222";
        using var explicitService = new Agent("--hvsocket", service);
        Assert.True(explicitService.WaitFor(new Regex($"hv:{ParentPartition}/{service}"), 30), explicitService.Err + explicitService.Out);
        using var otherWord = new Agent("--hvsocket", service, "anything-else");
        Assert.True(otherWord.WaitFor(new Regex($"hv:{ParentPartition}/{service}"), 30), otherWord.Err + otherWord.Out);
        Assert.DoesNotContain("LISTENING", otherWord.Out);
        using var wildcard = new Agent("--hvsocket", service, "wildcard");
        Assert.True(wildcard.WaitFor(new Regex($"LISTENING hv:{WildcardPartition}/{service}"), 30), wildcard.Err + wildcard.Out);
    }
}


/// <summary>Fifth mutation sweep: the broker's guest_* operations, against scripted agent streams so that every frame the broker sends can be read back.</summary>
public sealed class Sweep5BrokerTests : IAsyncLifetime
{
    private static readonly Guid VmA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _pipe = "hw-sweep5-" + Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _stop = new();
    private readonly List<FakeAgentStream> _streams = [];
    private readonly List<TimeSpan> _timeouts = [];
    private readonly List<string> _audit = [];
    private GuestSessionTable _table = null!;
    private Task _server = Task.CompletedTask;

    public Task InitializeAsync()
    {
        _table = new GuestSessionTable((_, timeout) =>
        {
            var stream = new FakeAgentStream();
            lock (_streams)
            {
                _streams.Add(stream);
                _timeouts.Add(timeout);
            }

            return GuestClient.FromStream(stream, Wait);
        });
        var json = $$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","guest-exec"]}]}""";
        var backend = new InMemoryBackend([new VmInfo(VmA, "vm-a", VmState.Running, 2, 512, 7)]);
        var server = new BrokerServer(_pipe, backend, BrokerConfig.Parse(json), line => { lock (_audit) { _audit.Add(line); } }, _table);
        _server = Task.Run(() => server.RunAsync(_stop.Token));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAny(_server, Task.Delay(2000));
        _table.Dispose();
        _stop.Dispose();
    }

    private static JsonObject Req(string op, Action<JsonObject>? more = null)
    {
        var r = new JsonObject { ["op"] = op };
        more?.Invoke(r);
        return r;
    }

    private BrokerClient Connect() => BrokerClient.Connect(_pipe);

    private static ErrorCode CodeOf(BrokerClient client, JsonObject request) => Assert.ThrowsAny<HyperWardException>(() => client.Send(request)).Code;

    private (BrokerClient Client, long Session, FakeAgentStream Stream) OpenSession()
    {
        var client = Connect();
        var session = (long)client.Send(Req("guest_open", r => r["vm"] = VmA.ToString()))!["session"]!;
        return (client, session, _streams[^1]);
    }

    private static uint StartChannel(BrokerClient client, long session, Action<JsonObject>? shape = null) =>
        (uint)client.Send(Req("guest_start", r =>
        {
            r["session"] = session;
            r["request"] = new JsonObject { ["argv"] = new JsonArray("prog") };
            shape?.Invoke(r["request"]!.AsObject());
        }))!["channel"]!;

    private string[] Audit()
    {
        lock (_audit)
        {
            return [.. _audit];
        }
    }

    [Fact]
    public void AnOpenWaitsTenSecondsByDefaultAndForNothingNonPositiveAndPassesAGivenTimeOn()
    {
        using var client = Connect();
        client.Send(Req("guest_open", r => r["vm"] = VmA.ToString()));
        client.Send(Req("guest_open", r => { r["vm"] = VmA.ToString(); r["timeout_ms"] = 0; }));
        client.Send(Req("guest_open", r => { r["vm"] = VmA.ToString(); r["timeout_ms"] = -5; }));
        client.Send(Req("guest_open", r => { r["vm"] = VmA.ToString(); r["timeout_ms"] = 2500; }));
        Assert.Equal([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(2500)], _timeouts);
    }

    [Fact]
    public void AStartThatLacksItsRequestOrItsArgvOrHoldsANonStringIsRefusedAndNothingIsSent()
    {
        var (client, session, stream) = OpenSession();
        using (client)
        {
            var noRequest = Assert.ThrowsAny<HyperWardException>(() => client.Send(Req("guest_start", r => r["session"] = session)));
            Assert.Equal(ErrorCode.InvalidArgument, noRequest.Code);
            Assert.Contains("\"request\"", noRequest.Message);
            var noArgv = Assert.ThrowsAny<HyperWardException>(() => client.Send(Req("guest_start", r => { r["session"] = session; r["request"] = new JsonObject(); })));
            Assert.Equal(ErrorCode.InvalidArgument, noArgv.Code);
            Assert.Contains("\"argv\"", noArgv.Message);
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(client, Req("guest_start", r => { r["session"] = session; r["request"] = new JsonObject { ["argv"] = new JsonArray("a", null) }; })));
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(client, Req("guest_start", r => { r["session"] = session; r["request"] = new JsonObject { ["argv"] = new JsonArray("a", 5) }; })));
            Assert.Empty(stream.Frames);
        }
    }

    [Fact]
    public void ACwdAndAPtySizeReachTheAgentAsAskedAndAMissingHalfOfThePtyIsRefused()
    {
        var (client, session, stream) = OpenSession();
        using (client)
        {
            StartChannel(client, session, request => { request["cwd"] = "C:\\work"; request["pty"] = new JsonObject { ["cols"] = 120, ["rows"] = 30 }; });
            StartChannel(client, session);
            var first = JsonNode.Parse(stream.StartPayloads[0])!;
            Assert.Equal("C:\\work", (string?)first["cwd"]);
            Assert.Equal(120, (int)first["pty"]!["cols"]!);
            Assert.Equal(30, (int)first["pty"]!["rows"]!);
            var second = JsonNode.Parse(stream.StartPayloads[1])!;
            Assert.Null(second["cwd"]);
            Assert.Null(second["pty"]);
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(client, Req("guest_start", r => { r["session"] = session; r["request"] = new JsonObject { ["argv"] = new JsonArray("a"), ["pty"] = new JsonObject { ["cols"] = 5 } }; })));
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(client, Req("guest_start", r => { r["session"] = session; r["request"] = new JsonObject { ["argv"] = new JsonArray("a"), ["pty"] = new JsonObject { ["rows"] = 5 } }; })));
            Assert.Equal(2, stream.StartPayloads.Count);
        }
    }

    [Fact]
    public async Task AReadWithNoTimeoutOrANegativeOneDoesNotWaitAndEachEventKindIsReportedAsItIs()
    {
        var (client, session, stream) = OpenSession();
        using (client)
        {
            var channel = StartChannel(client, session);
            foreach (var asked in new int?[] { null, -5, 0 })
            {
                var read = Task.Run(() => CodeOf(client, Req("guest_read", r =>
                {
                    r["session"] = session;
                    r["channel"] = channel;
                    if (asked is { } ms)
                    {
                        r["timeout_ms"] = ms;
                    }
                })));
                Assert.Equal(ErrorCode.Timeout, await read.WaitAsync(TimeSpan.FromSeconds(3)));
            }

            stream.Inject(Frame.Encode(FrameType.Stderr, channel, "e"u8));
            stream.Inject(Frame.Encode(FrameType.Stdout, channel, "oo"u8));
            stream.Inject(Frame.EncodeJson(FrameType.Exit, channel, new ExitMessage(7), AgentJson.Default.ExitMessage));
            JsonNode Read() => client.Send(Req("guest_read", r => { r["session"] = session; r["channel"] = channel; r["timeout_ms"] = 5000; }))!;
            var err = Read();
            Assert.Equal("stderr", (string?)err["kind"]);
            Assert.Equal("e", Encoding.UTF8.GetString(Convert.FromBase64String((string)err["data"]!)));
            var output = Read();
            Assert.Equal("stdout", (string?)output["kind"]);
            Assert.Equal("oo", Encoding.UTF8.GetString(Convert.FromBase64String((string)output["data"]!)));
            var exit = Read();
            Assert.Equal("exit", (string?)exit["kind"]);
            Assert.Equal(7, (int)exit["exit_code"]!);
        }
    }

    [Fact]
    public void AnErrorEventCarriesTheAgentsMessage()
    {
        var (client, session, stream) = OpenSession();
        using (client)
        {
            var channel = StartChannel(client, session);
            stream.Inject(Frame.EncodeJson(FrameType.Error, channel, new ErrorMessage("it broke"), AgentJson.Default.ErrorMessage));
            var ev = client.Send(Req("guest_read", r => { r["session"] = session; r["channel"] = channel; r["timeout_ms"] = 5000; }))!;
            Assert.Equal("error", (string?)ev["kind"]);
            Assert.Equal("it broke", (string?)ev["message"]);
        }
    }

    [Fact]
    public void AWriteWithNoDataClosesStdinAndOneWithDataSendsItAndSaysHowMuch()
    {
        var (client, session, stream) = OpenSession();
        using (client)
        {
            var channel = StartChannel(client, session);
            var sent = new List<byte[]>();
            stream.OnWrite = sent.Add;
            Assert.Equal(0, (int)client.Send(Req("guest_write", r => { r["session"] = session; r["channel"] = channel; }))!["written"]!);
            Assert.Equal(3, (int)client.Send(Req("guest_write", r => { r["session"] = session; r["channel"] = channel; r["data"] = Convert.ToBase64String("abc"u8); }))!["written"]!);
            Assert.Equal(2, sent.Count);
            Assert.Empty(sent[0].AsSpan(9).ToArray());
            Assert.Equal("abc", Encoding.UTF8.GetString(sent[1].AsSpan(9)));
        }
    }

    [Fact]
    public void ATerminalSizeOfOneToThirtyTwoThousandSevenHundredSixtySevenIsAcceptedAndEverythingElseIsRefusedUnsent()
    {
        var (client, session, stream) = OpenSession();
        using (client)
        {
            var channel = StartChannel(client, session, request => request["pty"] = new JsonObject { ["cols"] = 80, ["rows"] = 25 });
            var sent = new List<byte[]>();
            stream.OnWrite = sent.Add;
            JsonObject Resize(int? cols, int? rows) => Req("guest_resize", r =>
            {
                r["session"] = session;
                r["channel"] = channel;
                if (cols is { } c)
                {
                    r["cols"] = c;
                }

                if (rows is { } w)
                {
                    r["rows"] = w;
                }
            });
            client.Send(Resize(120, 30));
            client.Send(Resize(1, 1));
            client.Send(Resize(32767, 32767));
            Assert.Equal(
                ["""{"cols":120,"rows":30}""", """{"cols":1,"rows":1}""", """{"cols":32767,"rows":32767}"""],
                sent.Select(f => Encoding.UTF8.GetString(f.AsSpan(9))));
            foreach (var (cols, rows) in new (int?, int?)[] { (0, 30), (120, 0), (32768, 30), (120, 32768), (-1, 30), (120, -1), (null, 30), (120, null), (null, null) })
            {
                Assert.Equal(ErrorCode.InvalidArgument, CodeOf(client, Resize(cols, rows)));
            }

            Assert.Equal(3, sent.Count);
        }
    }

    [Fact]
    public void KillSendsAKillFrameAndCloseClosesTheConnectionAndForgetsTheSession()
    {
        var (client, session, stream) = OpenSession();
        using (client)
        {
            var channel = StartChannel(client, session);
            var sent = new List<byte[]>();
            stream.OnWrite = sent.Add;
            client.Send(Req("guest_kill", r => { r["session"] = session; r["channel"] = channel; }));
            Assert.Equal([(byte)FrameType.Kill], sent.Select(f => f[4]));
            Assert.Equal(1, _table.Count);
            client.Send(Req("guest_close", r => r["session"] = session));
            Assert.Equal(0, _table.Count);
            Assert.True(stream.Disposed.IsSet);
        }
    }

    [Fact]
    public void ARequestThatLacksItsSessionOrItsChannelIsInvalidNotAimedAtSessionZero()
    {
        var (client, session, _) = OpenSession();
        using (client)
        {
            var channel = StartChannel(client, session);
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(client, Req("guest_hello")));
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(client, Req("guest_close")));
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(client, Req("guest_read", r => r["session"] = session)));
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(client, Req("guest_kill", r => r["session"] = session)));
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(client, Req("guest_write", r => r["session"] = session)));
            Assert.Equal(1, _table.Count);
            Assert.True(channel > 0);
        }
    }

    [Fact]
    public void EveryGuestOpIsAuditedWhenItIsAllowedExceptAReadWhichOnlyShowsUpIfItFails()
    {
        var (client, session, stream) = OpenSession();
        using (client)
        {
            var channel = StartChannel(client, session);
            client.Send(Req("guest_hello", r => r["session"] = session));
            Assert.Equal(ErrorCode.Timeout, CodeOf(client, Req("guest_read", r => { r["session"] = session; r["channel"] = channel; r["timeout_ms"] = 20; })));
            stream.Inject(Frame.Encode(FrameType.Stdout, channel, "x"u8));
            client.Send(Req("guest_read", r => { r["session"] = session; r["channel"] = channel; r["timeout_ms"] = 5000; }));
            var lines = Audit();
            Assert.Contains(lines, l => l.EndsWith("guest_open: allowed"));
            Assert.Contains(lines, l => l.EndsWith("guest_start: allowed"));
            Assert.Contains(lines, l => l.EndsWith("guest_hello: allowed"));
            Assert.DoesNotContain(lines, l => l.Contains("guest_read"));
        }
    }
}

/// <summary>Fifth mutation sweep: what the broker says when the record of a guest write cannot be kept.</summary>
public sealed class Sweep5AuditTests : IDisposable
{
    private static readonly Guid VmA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private readonly string _dir = TestTemp.NewPath("hw-sweep5-audit");

    public Sweep5AuditTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_dir);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A log that says it is healthy and keeps every record except those of guest writes.</summary>
    private sealed class OutcomeFailingLog(string path) : AuditLog(path, AuditLog.DefaultMaxBytes, AuditLog.DefaultKeep, () => DateTimeOffset.UtcNow, 0, _ => { }, null)
    {
        public override bool TryAppend(System.Text.Json.Nodes.JsonObject record, out string? error)
        {
            if ((string?)record["op"] == "guest_write")
            {
                error = "the disk went away";
                return false;
            }

            return base.TryAppend(record, out error);
        }

        public override bool IsHealthy(out string? reason, bool force = false)
        {
            reason = null;
            return true;
        }
    }

    [Fact]
    public void AGuestWriteWhoseOutcomeCannotBeRecordedIsReportedAsThatAndEverySessionIsClosed()
    {
        var lines = new List<string>();
        using var log = new OutcomeFailingLog(Path.Combine(_dir, "audit.jsonl"));
        using var table = new GuestSessionTable((_, _) => GuestClient.FromStream(new FakeAgentStream(), TimeSpan.FromSeconds(30)));
        var backend = new InMemoryBackend([new VmInfo(VmA, "vm-a", VmState.Running, 2, 512, 7)]);
        var server = new BrokerServer("unused", backend, new BrokerConfig([]), line => { lock (lines) { lines.Add(line); } }, table, auditLog: log);
        var caller = new BrokerServer.Caller("DOM\agent", [MySid, "S-1-5-32-545"], Policy.Parse("read,guest-exec", null));

        var session = (long)JsonNode.Parse(server.Handle(caller, $$"""{"op":"guest_open","vm":"{{VmA}}"}"""))!["result"]!["session"]!;
        var channel = (uint)JsonNode.Parse(server.Handle(caller, $$$"""{"op":"guest_start","session":{{{session}}},"request":{"argv":["x"]}}"""))!["result"]!["channel"]!;
        Assert.Equal(1, table.Count);
        server.Handle(caller, $$"""{"op":"guest_write","session":{{session}},"channel":{{channel}},"data":"YQ=="}""");

        string[] said;
        lock (lines)
        {
            said = [.. lines];
        }

        Assert.Contains(said, l => l.EndsWith("guest_write: outcome record NOT written; the audit file is unusable, so guest sessions were closed", StringComparison.Ordinal));
        Assert.Contains(said, l => l.Contains("AUDIT FILE WRITE FAILED", StringComparison.Ordinal));
        Assert.Equal(0, table.Count);
    }
}


/// <summary>A stream for the agent's Session that hands it injected bytes, notices overlapping writes, and counts flushes.</summary>
internal sealed class Sweep5SessionStream : Stream
{
    private readonly System.Collections.Concurrent.BlockingCollection<byte[]> _incoming = [];
    private readonly List<byte[]> _written = [];
    private byte[] _left = [];
    private int _leftOffset;
    private int _writing;
    private int _flushes;
    private int _maxWriters;

    public int Flushes => Volatile.Read(ref _flushes);

    public int MaxConcurrentWrites => Volatile.Read(ref _maxWriters);

    public IReadOnlyList<byte[]> Written
    {
        get
        {
            lock (_written)
            {
                return [.. _written];
            }
        }
    }

    public void Inject(byte[] frame) => _incoming.Add(frame);

    public void EndOfInput() => _incoming.CompleteAdding();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _flushes);
        return Task.CompletedTask;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var now = Interlocked.Increment(ref _writing);
        int seen;
        do
        {
            seen = Volatile.Read(ref _maxWriters);
        }
        while (now > seen && Interlocked.CompareExchange(ref _maxWriters, now, seen) != seen);

        try
        {
            await Task.Delay(3, cancellationToken); // long enough for a second writer to arrive if nothing stops it
            lock (_written)
            {
                _written.Add(buffer.ToArray());
            }
        }
        finally
        {
            Interlocked.Decrement(ref _writing);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_leftOffset >= _left.Length)
        {
            try
            {
                _left = await Task.Run(() => _incoming.Take(cancellationToken), cancellationToken);
            }
            catch (InvalidOperationException)
            {
                return 0;
            }

            _leftOffset = 0;
        }

        var n = Math.Min(buffer.Length, _left.Length - _leftOffset);
        _left.AsMemory(_leftOffset, n).CopyTo(buffer);
        _leftOffset += n;
        return n;
    }
}

/// <summary>Fifth mutation sweep: how the agent's Session writes to its stream, and what it leaves behind when the connection ends.</summary>
public sealed class Sweep5SessionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static bool Eventually(Func<bool> condition, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                return false;
            }

            Thread.Sleep(20);
        }

        return true;
    }

    private static byte[] Start(uint channel, string file, string args) =>
        Frame.EncodeJson(FrameType.Start, channel, new StartMessage(file, args, null, null), AgentJson.Default.StartMessage);

    [Fact]
    public async Task EveryFrameTheAgentWritesIsFlushed()
    {
        var stream = new Sweep5SessionStream();
        var run = Task.Run(() => new Session(stream, _ => { }).RunAsync());
        Assert.True(Eventually(() => stream.Written.Count == 1)); // the hello
        Assert.Equal(1, stream.Flushes);
        stream.Inject(Start(1, "cmd.exe", "/c echo hi"));
        Assert.True(Eventually(() => stream.Written.Count >= 3)); // started, output, exit
        Assert.True(Eventually(() => stream.Flushes == stream.Written.Count));
        stream.EndOfInput();
        await run.WaitAsync(Wait);
    }

    [Fact]
    public async Task FramesFromProcessesRunningAtTheSameTimeAreWrittenOneAtATime()
    {
        var stream = new Sweep5SessionStream();
        var run = Task.Run(() => new Session(stream, _ => { }).RunAsync());
        for (uint channel = 1; channel <= 3; channel++)
        {
            stream.Inject(Start(channel, "cmd.exe", "/c for /l %i in (1,1,300) do @echo 0123456789"));
        }

        Assert.True(Eventually(() => stream.Written.Count(f => (FrameType)f[4] == FrameType.Exit) == 3));
        Assert.Equal(1, stream.MaxConcurrentWrites);
        stream.EndOfInput();
        await run.WaitAsync(Wait);
    }
}
