using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using HyperWard.Agent;
using HyperWard.Core;
using HyperWard.Guest;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Sixth mutation sweep (docs/mutation-sweep.md): the agent's PtyProcess and Session, the guest client's finish and close reasons, get_thumbnail's checks.</summary>
[Collection("agent-handles")]
public sealed class Sweep6PtyTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly PtySize Size = new(80, 25);

    /// <summary>A factory that makes real pipes and keeps every handle, in the order read1, write1, read2, write2.</summary>
    private sealed class Recording
    {
        public readonly List<SafeFileHandle> Handles = [];
        public int Calls;
        public int FailOn;

        public bool Create(out SafeFileHandle read, out SafeFileHandle write)
        {
            Calls++;
            if (Calls == FailOn)
            {
                read = new SafeFileHandle();
                write = new SafeFileHandle();
                return false;
            }

            var ok = PtyProcess.CreateOsPipe(out read, out write);
            Handles.Add(read);
            Handles.Add(write);
            return ok;
        }
    }

    [Fact]
    public void AFailedFirstCreatePipeIsReportedAsThatAndTheSecondIsNotTried()
    {
        var rec = new Recording { FailOn = 1 };
        var ex = Assert.Throws<System.ComponentModel.Win32Exception>(() => new PtyProcess(new StartMessage("cmd.exe", null, null, Size), rec.Create));
        Assert.Contains("CreatePipe failed", ex.Message);
        Assert.Equal(1, rec.Calls);
    }

    [Fact]
    public void AFailedSecondCreatePipeIsReportedAsThat()
    {
        var rec = new Recording { FailOn = 2 };
        var ex = Assert.Throws<System.ComponentModel.Win32Exception>(() => new PtyProcess(new StartMessage("cmd.exe", null, null, Size), rec.Create));
        Assert.Contains("CreatePipe failed", ex.Message);
        Assert.Equal(2, rec.Calls);
    }

    [Fact]
    public void AStartWithNoPtySizeIsRefused()
    {
        Assert.Throws<ArgumentException>(() => new PtyProcess(new StartMessage("cmd.exe", null, null, null)));
    }

    [Fact]
    public void TheEndsOfThePipesTheConsoleHoldsAreClosedAtOnceAndTheAgentsOwnWhenItIsDisposed()
    {
        var rec = new Recording();
        var pty = new PtyProcess(new StartMessage("cmd.exe", "/c ping -n 30 127.0.0.1 >nul", null, Size), rec.Create);
        try
        {
            Assert.Equal(4, rec.Handles.Count);
            Assert.True(rec.Handles[0].IsClosed, "the console's input end is still open in the agent");
            Assert.True(rec.Handles[3].IsClosed, "the console's output end is still open in the agent");
            Assert.False(rec.Handles[1].IsClosed);
            Assert.False(rec.Handles[2].IsClosed);
        }
        finally
        {
            pty.Kill();
            pty.Dispose();
        }

        Assert.All(rec.Handles, h => Assert.True(h.IsClosed));
    }

    [Fact]
    public async Task ThePidIsTheProcessesAndAKillEndsItWithExitCodeOne()
    {
        using var pty = new PtyProcess(new StartMessage("cmd.exe", "/c ping -n 60 127.0.0.1 >nul", null, Size));
        Assert.True(pty.Pid > 0);
        using (var process = Process.GetProcessById(pty.Pid))
        {
            Assert.Equal("cmd", process.ProcessName, ignoreCase: true);
        }

        var run = pty.RunAsync((_, _) => Task.CompletedTask, CancellationToken.None);
        pty.Kill();
        Assert.Equal(1, await run.WaitAsync(Wait));
    }

    private static string CopyOfPing(string dir, string name)
    {
        var path = Path.Combine(dir, name + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), path);
        return path;
    }

    [Fact]
    public void AStartThatFailsAfterTheProcessWasStartedLeavesNoProcessBehind()
    {
        var dir = TestTemp.NewPath("hwsweep6");
        Directory.CreateDirectory(dir);
        try
        {
            var name = "hwping" + Guid.NewGuid().ToString("N")[..8];
            var path = CopyOfPing(dir, name);
            var calls = 0;
            bool Factory(out SafeFileHandle read, out SafeFileHandle write)
            {
                var ok = PtyProcess.CreateOsPipe(out read, out write);
                if (++calls == 2)
                {
                    // The console's output goes to a real pipe, but the end the agent would read from is not a handle at all,
                    // so the failure comes after the process has been started.
                    read.Dispose();
                    read = new SafeFileHandle();
                }

                return ok;
            }

            Assert.ThrowsAny<Exception>(() => new PtyProcess(new StartMessage(path, "-n 120 127.0.0.1", null, Size), Factory));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && Process.GetProcessesByName(name).Length > 0)
            {
                Thread.Sleep(100);
            }

            var left = Process.GetProcessesByName(name);
            foreach (var p in left)
            {
                try { p.Kill(); } catch (Exception) { }
            }

            Assert.Empty(left);
        }
        finally
        {
            try { TestTemp.Delete(dir); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AKillOfAPipeProcessThatHasBeenDisposedIsNotAnError()
    {
        var p = new PipeProcess(new StartMessage("cmd.exe", "/c exit 0", null, null));
        await p.RunAsync((_, _) => Task.CompletedTask, CancellationToken.None).WaitAsync(Wait);
        p.Dispose();
        p.Kill();
        p.Kill();
    }
}

/// <summary>The agent's Session driven with a fake child, over loopback TCP.</summary>
public sealed class Sweep6SessionTests : IDisposable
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

    /// <summary>A child that records what it was asked and ends when it is killed or told to.</summary>
    private sealed class FakeChild : IChildProcess
    {
        private readonly TaskCompletionSource<int> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<PtySize> Resizes = [];
        public int Kills;
        public bool BlockStdin;
        public Exception? Fail;

        public int Pid => 4242;

        public Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct) =>
            BlockStdin ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;

        public void Resize(PtySize size)
        {
            lock (Resizes)
            {
                Resizes.Add(size);
            }
        }

        public void Kill()
        {
            Interlocked.Increment(ref Kills);
            _done.TrySetResult(137);
        }

        public Task<int> RunAsync(Func<int, ReadOnlyMemory<byte>, Task> onOutput, CancellationToken ct) =>
            Fail is not null ? throw Fail : _done.Task;

        public void Dispose()
        {
        }
    }

    private sealed class Link : IDisposable
    {
        private readonly TcpClient _client = new();
        private readonly TcpClient _side;
        private readonly NetworkStream _stream;
        public readonly Session Session;
        public readonly Task Ended;
        public readonly List<string> Log = [];

        public Link(Func<StartMessage, IChildProcess> factory)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var accept = listener.AcceptTcpClientAsync();
            _client.Connect((IPEndPoint)listener.LocalEndpoint);
            _side = accept.Result;
            listener.Stop();
            Session = new Session(_side.GetStream(), s => { lock (Log) { Log.Add(s); } }) { ChildFactory = factory };
            Ended = Task.Run(Session.RunAsync);
            _stream = _client.GetStream();
            Assert.Equal(FrameType.Hello, Next()!.Value.Type);
        }

        public string[] Logged()
        {
            lock (Log)
            {
                return [.. Log];
            }
        }

        public void Send(byte[] frame) => _stream.Write(frame);

        public void Start(uint channel, StartMessage message) =>
            Send(Frame.EncodeJson(FrameType.Start, channel, message, AgentJson.Default.StartMessage));

        public Frame? Next(TimeSpan? timeout = null)
        {
            using var cts = new CancellationTokenSource(timeout ?? Wait);
            try
            {
                return Frame.ReadAsync(_stream, cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            _client.Dispose();
            _side.Dispose();
        }
    }

    private Link Connect(Func<StartMessage, IChildProcess> factory)
    {
        var link = new Link(factory);
        _cleanup.Add(link);
        return link;
    }

    private static string Text(Frame f) => Encoding.UTF8.GetString(f.Payload);

    [Fact]
    public void AnArgvStartIsRefusedWhateverElseItCarries()
    {
        var created = 0;
        var link = Connect(_ => { created++; return new FakeChild(); });
        uint channel = 0;
        foreach (var start in new[]
        {
            new StartMessage("x", "also args", null, null, ["x", "y"]),
            new StartMessage("x", null, null, null, ["x"]),
            new StartMessage("x", null, null, null, []),
            new StartMessage("x", "", null, null, ["x", "y", "z"]),
        })
        {
            link.Start(++channel, start);
            var frame = link.Next()!.Value;
            Assert.Equal(FrameType.Error, frame.Type);
            Assert.Equal(channel, frame.Channel);
            Assert.Contains("argv", Text(frame));
        }

        Assert.Equal(0, created);
    }

    [Fact]
    public void AStartIsLoggedWithItsPidProgramAndArguments()
    {
        var link = Connect(_ => new FakeChild());
        link.Start(3, new StartMessage("prog", "a b", null, null));
        Assert.Equal(FrameType.Started, link.Next()!.Value.Type);
        Assert.Contains("channel 3: started pid 4242: prog a b", link.Logged());
    }

    [Fact]
    public void AnUnexpectedFailureIsLoggedAndSentWithTheAgentErrorPrefix()
    {
        var link = Connect(_ => new FakeChild { Fail = new InvalidOperationException("boom") });
        link.Start(1, new StartMessage("x", null, null, null));
        Assert.Equal(FrameType.Started, link.Next()!.Value.Type);
        var error = link.Next()!.Value;
        Assert.Equal(FrameType.Error, error.Type);
        Assert.Equal("{\"Message\":\"agent error: boom\"}".Length, error.Payload.Length);
        Assert.Contains("agent error: boom", Text(error));
        Assert.Contains(link.Logged(), l => l.StartsWith("channel 1: failed: ") && l.Contains("boom"));
    }

    [Fact]
    public void AStartThatFailsSendsTheExceptionsMessageAsTheError()
    {
        var link = Connect(_ => throw new InvalidOperationException("no such program"));
        link.Start(1, new StartMessage("x", null, null, null));
        var error = link.Next()!.Value;
        Assert.Equal(FrameType.Error, error.Type);
        Assert.Contains("no such program", Text(error));
        Assert.DoesNotContain("agent error", Text(error));
    }

    [Fact]
    public void AResizeIsHandedToTheChildAsGivenAndAnUnreadableOneIsIgnored()
    {
        var child = new FakeChild();
        var link = Connect(_ => child);
        link.Start(1, new StartMessage("x", null, null, new PtySize(80, 25)));
        Assert.Equal(FrameType.Started, link.Next()!.Value.Type);
        link.Send(Frame.Encode(FrameType.Resize, 1, """{"cols":0,"rows":0}"""u8));
        link.Send(Frame.Encode(FrameType.Resize, 1, """{"cols":120,"rows":40}"""u8));
        link.Send(Frame.Encode(FrameType.Resize, 1, "null"u8));
        link.Send(Frame.Encode(FrameType.Resize, 1, "not json"u8));
        link.Send(Frame.Encode(FrameType.Resize, 1, """{"cols":7,"rows":9}"""u8));
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until && child.Resizes.Count < 3)
        {
            Thread.Sleep(20);
        }

        lock (child.Resizes)
        {
            Assert.Equal([new PtySize(0, 0), new PtySize(120, 40), new PtySize(7, 9)], child.Resizes);
        }

        Assert.Contains(link.Logged(), l => l.StartsWith("channel 1: bad resize ignored: "));
    }

    [Fact]
    public void AKillFrameKillsTheChildOnce()
    {
        var child = new FakeChild();
        var link = Connect(_ => child);
        link.Start(1, new StartMessage("x", null, null, null));
        Assert.Equal(FrameType.Started, link.Next()!.Value.Type);
        link.Send(Frame.Encode(FrameType.Kill, 1, []));
        var exit = link.Next()!.Value;
        Assert.Equal(FrameType.Exit, exit.Type);
        Assert.Equal(1, Volatile.Read(ref child.Kills));
    }

    [Fact]
    public async Task AnEndedConnectionIsLoggedWithTheReason()
    {
        var link = Connect(_ => new FakeChild());
        var bad = new byte[9];
        BitConverter.TryWriteBytes(bad, 2u);
        link.Send(bad);
        await link.Ended.WaitAsync(Wait);
        Assert.Contains(link.Logged(), l => l.StartsWith("connection ended: "));
    }

    [Fact]
    public void TheStdinStateOfAProcessThatEndedIsForgotten()
    {
        var child = new FakeChild();
        var link = Connect(_ => child);
        var field = typeof(Session).GetField("_stdin", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var table = (System.Collections.IDictionary)field.GetValue(link.Session)!;
        link.Start(1, new StartMessage("x", null, null, null));
        Assert.Equal(FrameType.Started, link.Next()!.Value.Type);
        Assert.Single(table);
        link.Send(Frame.Encode(FrameType.Kill, 1, []));
        Assert.Equal(FrameType.Exit, link.Next()!.Value.Type);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until && table.Count > 0)
        {
            Thread.Sleep(20);
        }

        Assert.Empty(table);
    }

    [Fact]
    public void OneByteOverTheStdinLimitKillsAtOnceNotOneFrameLater()
    {
        var child = new FakeChild { BlockStdin = true };
        var link = Connect(_ => child);
        link.Start(1, new StartMessage("x", null, null, null));
        Assert.Equal(FrameType.Started, link.Next()!.Value.Type);
        var megabyte = new byte[1024 * 1024];
        for (var i = 0; i < 4; i++)
        {
            link.Send(Frame.Encode(FrameType.Stdin, 1, megabyte));
        }

        Assert.Null(link.Next(TimeSpan.FromSeconds(1)));
        link.Send(Frame.Encode(FrameType.Stdin, 1, new byte[1]));
        var error = link.Next()!.Value;
        Assert.Equal(FrameType.Error, error.Type);
        Assert.Contains("too much input", Text(error));
        Assert.Equal(FrameType.Exit, link.Next()!.Value.Type);
    }
}

/// <summary>The guest client's finish and its reasons for closing.</summary>
public sealed class Sweep6ClientTests
{
    [Fact]
    public void AChannelThatIsFailedTwiceFinishesOnceAndTheSecondCallIsHarmless()
    {
        var stream = new FakeAgentStream();
        using var client = GuestClient.FromStream(stream, TimeSpan.FromSeconds(30));
        var channel = client.Start(["prog"]);
        channel.Fail("first");
        channel.Fail("second");
        Assert.True(channel.IsFinished);
        var ev = channel.Read(TimeSpan.FromSeconds(5));
        Assert.Equal(GuestEventKind.Error, ev!.Kind);
        Assert.Equal("first", ev.Message);
        Assert.Null(channel.Read(TimeSpan.Zero));
    }

    [Fact]
    public void ARunningChannelOfAClientTheHostClosedEndsWithTheHostsReasonNotTheRuntimes()
    {
        var stream = new FakeAgentStream();
        var client = GuestClient.FromStream(stream, TimeSpan.FromSeconds(30));
        var channel = client.Start(["prog"]);
        client.Dispose();
        Assert.Equal("closed by the host", client.ClosedReason);
        var ev = channel.Read(TimeSpan.FromSeconds(5));
        Assert.Equal(GuestEventKind.Error, ev!.Kind);
        Assert.Equal("closed by the host", ev.Message);
    }

    [Fact]
    public void ADisposeAfterTheAgentEndedTheConnectionKeepsTheAgentsReason()
    {
        var stream = new FakeAgentStream();
        var client = GuestClient.FromStream(stream, TimeSpan.FromSeconds(30));
        var bad = new byte[9];
        BitConverter.TryWriteBytes(bad, 2u);
        stream.Inject(bad);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until && !client.IsClosed)
        {
            Thread.Sleep(10);
        }

        Assert.True(client.IsClosed);
        var reason = client.ClosedReason;
        Assert.NotEqual("closed by the host", reason);
        client.Dispose();
        Assert.Equal(reason, client.ClosedReason);
    }
}

/// <summary>get_thumbnail's checks on what the backend returned and on who asks.</summary>
public sealed class Sweep6ThumbnailTests
{
    private static readonly VmInfo A = new(Guid.NewGuid(), "a", VmState.Running, 2, 1024, 5);

    private sealed class Fixed(InMemoryBackend inner, ThumbnailRaw? raw) : ForwardingBackend(inner)
    {
        public override ThumbnailRaw GetThumbnail(Guid vmId, int width, int height) => raw!;
    }

    [Fact]
    public void ANullThumbnailFromTheBackendIsABackendFailure()
    {
        var backend = new Fixed(new InMemoryBackend([A]), null);
        var ex = Assert.Throws<HyperWardException>(() => ThumbnailOperations.Get(Policy.Parse("read", null), backend, A.Id, null, null));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
    }

    [Fact]
    public void AThumbnailWithNoPixelsFromTheBackendIsABackendFailure()
    {
        var backend = new Fixed(new InMemoryBackend([A]), new ThumbnailRaw(1, 1, null!));
        var ex = Assert.Throws<HyperWardException>(() => ThumbnailOperations.Get(Policy.Parse("read", null), backend, A.Id, null, null));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
    }
}
