using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HyperWard.Agent;
using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// A stream standing in for the agent: it says hello, can answer a start, records every frame the client writes,
/// and lets a test make a write block or fail.
/// </summary>
internal sealed class FakeAgentStream : Stream
{
    private readonly BlockingCollection<byte[]> _incoming = [];
    private readonly List<byte[]> _written = [];
    private byte[] _left = [];
    private int _leftOffset;

    public FakeAgentStream(bool autoStart = true, TimeSpan? startDelay = null, int helloVersion = 1)
    {
        AutoStart = autoStart;
        StartDelay = startDelay ?? TimeSpan.Zero;
        Inject(Frame.EncodeJson(FrameType.Hello, 0, new HelloMessage("fake", helloVersion, "os"), AgentJson.Default.HelloMessage));
    }

    public bool AutoStart { get; set; }

    public TimeSpan StartDelay { get; set; }

    /// <summary>Runs on every write, under the client's write lock. It may block or throw.</summary>
    public Action<byte[]>? OnWrite { get; set; }

    public ManualResetEventSlim Disposed { get; } = new();

    public IReadOnlyList<(FrameType Type, uint Channel)> Frames
    {
        get
        {
            lock (_written)
            {
                return _written.Select(f => ((FrameType)f[4], BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(5)))).ToList();
            }
        }
    }

    /// <summary>The raw JSON payload of every Start frame the client wrote.</summary>
    public IReadOnlyList<string> StartPayloads
    {
        get
        {
            lock (_written)
            {
                return _written.Where(f => (FrameType)f[4] == FrameType.Start).Select(f => Encoding.UTF8.GetString(f.AsSpan(9))).ToList();
            }
        }
    }

    public void Inject(byte[] frame)
    {
        try
        {
            _incoming.Add(frame);
        }
        catch (InvalidOperationException)
        {
            // Completed: the client is gone.
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => ObjectDisposedException.ThrowIf(Disposed.IsSet, this);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(Disposed.IsSet, this);
        var frame = buffer.ToArray();
        OnWrite?.Invoke(frame);
        ObjectDisposedException.ThrowIf(Disposed.IsSet, this);
        lock (_written)
        {
            _written.Add(frame);
        }

        if (AutoStart && (FrameType)frame[4] == FrameType.Start)
        {
            var channel = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(5));
            var started = Frame.EncodeJson(FrameType.Started, channel, new StartedMessage(1000 + (int)channel), AgentJson.Default.StartedMessage);
            if (StartDelay > TimeSpan.Zero)
            {
                _ = Task.Delay(StartDelay).ContinueWith(_ => Inject(started), TaskScheduler.Default);
            }
            else
            {
                Inject(started);
            }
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

    protected override void Dispose(bool disposing)
    {
        Disposed.Set();
        _incoming.CompleteAdding();
        base.Dispose(disposing);
    }
}

/// <summary>Regression tests for the findings of the review of the guest hardening.</summary>
public sealed class GuestReviewTests
{
    private static readonly Guid Vm = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly Policy GuestExec = Policy.Parse("read,guest-exec", null);

    private static GuestClient Fake(FakeAgentStream stream, TimeSpan? writeTimeout = null) =>
        GuestClient.FromStream(stream, Wait, writeTimeout);

    private static GuestClient Loopback()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            using var side = await listener.AcceptTcpClientAsync();
            try
            {
                await new Session(side.GetStream(), _ => { }).RunAsync();
            }
            finally
            {
                listener.Stop();
            }
        });
        var tcp = new TcpClient();
        tcp.Connect((IPEndPoint)listener.LocalEndpoint);
        return GuestClient.FromStream(tcp.GetStream(), Wait);
    }

    private static bool IsDead(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static bool WaitFor(Func<bool> condition, int seconds = 30)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(50);
        }

        return condition();
    }

    /// <summary>Reads until the channel ends; returns all stdout and the last event.</summary>
    private static (byte[] Stdout, GuestEvent Last) Drain(GuestChannel channel)
    {
        var output = new MemoryStream();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
        while (DateTime.UtcNow < deadline)
        {
            if (channel.Read(TimeSpan.FromSeconds(1)) is not { } ev)
            {
                continue;
            }

            if (ev.Kind == GuestEventKind.Stdout)
            {
                output.Write(ev.Data);
            }
            else if (ev.Kind is GuestEventKind.Exit or GuestEventKind.Error)
            {
                return (output.ToArray(), ev);
            }
        }

        throw new TimeoutException("The channel never ended.");
    }

    // --- 1. stdin overflow -------------------------------------------------------------------------------------

    [Fact]
    public void StdinThatOverflowsKillsTheProcessAndEndsTheChannelWithAnError()
    {
        using var client = Loopback();
        var channel = client.Start(["ping.exe", "-n", "120", "127.0.0.1"]); // never reads stdin
        var pid = channel.Pid;

        channel.Write(new byte[10 * 1024 * 1024]);

        var (_, last) = Drain(channel);
        Assert.Equal(GuestEventKind.Error, last.Kind);
        Assert.Contains("killed", last.Message);
        Assert.True(WaitFor(() => IsDead(pid)), "the process must not be left running");
    }

    [Fact]
    public void TenMegabytesToASlowReaderArriveWholeOrTheChannelEndsInAnErrorAndTheProcessIsDead()
    {
        const int Total = 10 * 1024 * 1024;
        using var client = Loopback();
        var channel = client.Start(["powershell.exe", "-NoProfile", "-Command",
            "Start-Sleep 3; $i=[Console]::OpenStandardInput(); $b=New-Object byte[] 65536; $t=0; while(($n=$i.Read($b,0,65536)) -gt 0){$t+=$n}; Write-Output $t"]);
        var pid = channel.Pid;

        channel.Write(new byte[Total]);
        channel.CloseStdin();

        var (stdout, last) = Drain(channel);
        if (last.Kind == GuestEventKind.Exit)
        {
            Assert.Equal(Total.ToString(), Encoding.UTF8.GetString(stdout).Trim());
        }
        else
        {
            Assert.Equal(GuestEventKind.Error, last.Kind);
            Assert.True(WaitFor(() => IsDead(pid)), "the process must not be left running");
        }
    }

    // --- 2 and 3. the host's write path ------------------------------------------------------------------------

    [Fact]
    public async Task AWriterWaitingForTheLockGetsAGuestExceptionWhenTheFirstWritersFailureClosedTheConnection()
    {
        var stream = new FakeAgentStream();
        using var client = Fake(stream);
        var channel = client.Start(["x"]);
        using var firstHoldsTheLock = new ManualResetEventSlim();
        stream.OnWrite = _ =>
        {
            firstHoldsTheLock.Set();
            Thread.Sleep(500); // the second writer queues for the lock meanwhile
            throw new IOException("broken pipe");
        };

        var first = Task.Run(() => Record.Exception(() => channel.Write(new byte[1])));
        Assert.True(firstHoldsTheLock.Wait(TimeSpan.FromSeconds(30)));
        var second = Task.Run(() => Record.Exception(() => channel.Write(new byte[1])));

        Assert.IsType<GuestException>(await first);
        Assert.IsType<GuestException>(await second);
        Assert.True(client.IsClosed);
    }

    [Fact]
    public void AnIOExceptionOnWriteClosesTheConnectionAndLaterCallsSayItIsClosed()
    {
        var stream = new FakeAgentStream();
        using var client = Fake(stream);
        var channel = client.Start(["x"]);
        stream.OnWrite = _ => throw new IOException("broken pipe");

        var ex = Assert.Throws<GuestException>(() => channel.Write(new byte[1]));
        Assert.Contains("broken pipe", ex.Message);
        Assert.True(client.IsClosed);
        Assert.True(stream.Disposed.IsSet);
        Assert.Contains("closed", Assert.Throws<GuestException>(() => channel.Kill()).Message);
    }

    [Fact]
    public async Task AWriteThatCannotFinishMakesTheNextWriterGiveUpWithinTheWriteTimeoutAndCloseTheConnection()
    {
        var stream = new FakeAgentStream();
        using var client = Fake(stream, TimeSpan.FromMilliseconds(200));
        var channel = client.Start(["x"]);
        using var firstHoldsTheLock = new ManualResetEventSlim();
        stream.OnWrite = _ =>
        {
            firstHoldsTheLock.Set();
            stream.Disposed.Wait(); // blocks until the connection is closed
        };

        var first = Task.Run(() => Record.Exception(() => channel.Write(new byte[1])));
        // The first writer must hold the write lock before the second one tries it; a fixed sleep only hoped so.
        Assert.True(firstHoldsTheLock.Wait(TimeSpan.FromSeconds(30)));
        var watch = Stopwatch.StartNew();
        var second = Record.Exception(() => channel.Kill());

        var gaveUp = Assert.IsType<GuestException>(second);
        Assert.Contains("stopped accepting", gaveUp.Message);
        // Not "within 200 ms": a loaded machine may be slow to wake the waiter. It must still be bounded by the timeout, not by the
        // blocked write, which never finishes on its own.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"gave up after {watch.Elapsed.TotalSeconds:0.0} s");
        Assert.True(client.IsClosed);
        Assert.IsType<GuestException>(await first); // the blocked writer is released by the close, as a GuestException
    }

    [Fact]
    public void AStartThatTheAgentNeverConfirmsAsksTheAgentToKillIt()
    {
        var stream = new FakeAgentStream(autoStart: false);
        using var client = Fake(stream);

        Assert.Throws<TimeoutException>(() => client.Start(["x"], timeout: TimeSpan.FromMilliseconds(200)));

        Assert.Contains(stream.Frames, f => f.Type == FrameType.Kill && f.Channel == 1);
    }

    // --- 4. the table's caps ----------------------------------------------------------------------------------

    private static (GuestSessionTable Table, List<FakeAgentStream> Streams) TableOverFakes(TimeSpan? startDelay = null)
    {
        var streams = new List<FakeAgentStream>();
        var table = new GuestSessionTable((_, _) =>
        {
            var s = new FakeAgentStream(startDelay: startDelay);
            lock (streams)
            {
                streams.Add(s);
            }

            return Fake(s);
        });
        return (table, streams);
    }

    [Fact]
    public void AProcessSessionRefusesTheSixtyFifthRunningProcessButNotAfterOneFinished()
    {
        var (table, streams) = TableOverFakes();
        using var _ = table;
        var session = table.Open("o", GuestExec, Vm, TimeSpan.FromSeconds(5));
        var ids = Enumerable.Range(0, GuestSessionTable.MaxChannelsPerSession)
            .Select(_ => table.Start("o", GuestExec, session, ["x"], null, null)).ToList();

        var ex = Assert.Throws<HyperWardException>(() => table.Start("o", GuestExec, session, ["x"], null, null));
        Assert.Equal(ErrorCode.InvalidState, ex.Code);

        // A process that has finished no longer counts, though nobody has read its exit yet.
        streams[0].Inject(Frame.EncodeJson(FrameType.Exit, ids[0], new ExitMessage(0), AgentJson.Default.ExitMessage));
        var started = false;
        Assert.True(WaitFor(() =>
        {
            try
            {
                table.Start("o", GuestExec, session, ["x"], null, null);
                started = true;
            }
            catch (HyperWardException)
            {
            }

            return started;
        }));
    }

    [Fact]
    public void ParallelStartsCannotExceedTheProcessCapWhileTheAgentIsSlowToConfirm()
    {
        var (table, _) = TableOverFakes(startDelay: TimeSpan.FromMilliseconds(300));
        using var _ = table;
        var session = table.Open("o", GuestExec, Vm, TimeSpan.FromSeconds(5));
        var ok = 0;
        var threads = Enumerable.Range(0, 100).Select(_ => new Thread(() =>
        {
            try
            {
                table.Start("o", GuestExec, session, ["x"], null, null);
                Interlocked.Increment(ref ok);
            }
            catch (HyperWardException)
            {
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        Assert.Equal(GuestSessionTable.MaxChannelsPerSession, ok);
    }

    [Fact]
    public void OutputAcrossAllOfASessionsChannelsIsCappedAtTheSessionTotal()
    {
        var stream = new FakeAgentStream();
        using var client = Fake(stream);
        var channels = Enumerable.Range(0, 8).Select(_ => client.Start(["x"])).ToList();
        var chunk = new byte[512 * 1024];
        foreach (var channel in channels)
        {
            for (var i = 0; i < 16; i++) // 8 MiB offered to each channel, 64 MiB to the session
            {
                stream.Inject(Frame.Encode(FrameType.Stdout, channel.Id, chunk));
            }

            stream.Inject(Frame.EncodeJson(FrameType.Exit, channel.Id, new ExitMessage(0), AgentJson.Default.ExitMessage));
        }

        Assert.True(WaitFor(() => channels.All(c => c.IsFinished)));
        long kept = 0;
        foreach (var channel in channels)
        {
            while (channel.Read(TimeSpan.Zero) is { } ev)
            {
                kept += ev.Data.Length;
            }
        }

        Assert.True(kept <= GuestClient.MaxSessionBufferedBytes, $"kept {kept} bytes");
        Assert.True(kept >= GuestClient.MaxSessionBufferedBytes - 2 * chunk.Length, $"kept only {kept} bytes");
    }

    [Fact]
    public void TheBufferedBytesBoundPerOwnerIsDocumentedAndAddsUp() =>
        Assert.Equal(128L * 1024 * 1024, GuestSessionTable.MaxBufferedBytesPerOwner);

    // --- 5. dead sessions -------------------------------------------------------------------------------------

    [Fact]
    public void ASessionWhoseConnectionFailedIsNotCountedAgainstTheCapAndSaysSoClearly()
    {
        var (table, streams) = TableOverFakes();
        using var _ = table;
        var handles = Enumerable.Range(0, GuestSessionTable.MaxPerOwner)
            .Select(_ => table.Open("o", GuestExec, Vm, TimeSpan.FromSeconds(5))).ToList();
        var channel = table.Start("o", GuestExec, handles[0], ["x"], null, null);
        streams[0].OnWrite = _ => throw new IOException("broken pipe");

        Assert.Throws<GuestException>(() => table.Write("o", GuestExec, handles[0], channel, new byte[1]));

        // The dead session no longer takes one of the owner's slots.
        var replacement = table.Open("o", GuestExec, Vm, TimeSpan.FromSeconds(5));
        Assert.NotEqual(handles[0], replacement);

        // Asking the dead session to do anything gives a clear, specific error, not an internal one.
        var ex = Assert.Throws<HyperWardException>(() => table.Write("o", GuestExec, handles[0], channel, new byte[1]));
        Assert.Equal(ErrorCode.Disconnected, ex.Code);
        Assert.Contains("closed", ex.Message);

        // The caller can still read the channel's last event, and the dead entry goes once nothing is left unread.
        var before = table.Count;
        var ev = table.Read("o", handles[0], channel, TimeSpan.FromSeconds(5));
        Assert.Equal(GuestEventKind.Error, ev.Kind);
        Assert.Equal(before - 1, table.Count);
    }
}
