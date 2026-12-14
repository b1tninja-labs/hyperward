using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HyperWard.Agent;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Findings of the review of the Windows agent (Session, PipeProcess, PtyProcess).</summary>
[CollectionDefinition("agent-handles", DisableParallelization = true)]
public sealed class AgentHandlesCollection;

[Collection("agent-handles")]
public sealed class AgentReviewTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    /// <summary>A raw frame peer on one end of a loopback connection, with the agent's Session on the other.</summary>
    private sealed class Peer : IDisposable
    {
        private readonly TcpClient _tcp = new();
        public NetworkStream Stream { get; }
        public Task SessionTask { get; }

        public Peer()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            SessionTask = Task.Run(async () =>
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
            _tcp.Connect((IPEndPoint)listener.LocalEndpoint);
            Stream = _tcp.GetStream();
            Assert.Equal(FrameType.Hello, Read().Type);
        }

        public void Send(FrameType type, uint channel, byte[] payload) => Stream.Write(Frame.Encode(type, channel, payload));

        public void Start(uint channel, StartMessage start) =>
            Stream.Write(Frame.EncodeJson(FrameType.Start, channel, start, AgentJson.Default.StartMessage));

        public Frame Read()
        {
            using var cts = new CancellationTokenSource(Wait);
            return Frame.ReadAsync(Stream, cts.Token).GetAwaiter().GetResult() ?? throw new EndOfStreamException();
        }

        /// <summary>Reads until a frame of the type arrives on the channel, collecting output on the way.</summary>
        public (Frame Frame, string Output) ReadUntil(FrameType type, uint channel)
        {
            var output = new StringBuilder();
            while (true)
            {
                var f = Read();
                if (f.Channel == channel && f.Type == type)
                {
                    return (f, output.ToString());
                }

                if (f.Type is FrameType.Stdout or FrameType.Stderr)
                {
                    output.Append(Encoding.UTF8.GetString(f.Payload));
                }
            }
        }

        public void Dispose() => _tcp.Dispose();
    }

    [Fact]
    public void AMalformedResizeFrameDoesNotTearDownTheConnection()
    {
        using var peer = new Peer();
        peer.Start(1, new StartMessage("findstr.exe", "\"^\"", null, null));
        peer.ReadUntil(FrameType.Started, 1);
        peer.Send(FrameType.Resize, 1, Encoding.UTF8.GetBytes("this is not json"));
        peer.Send(FrameType.Stdin, 1, Encoding.UTF8.GetBytes("still alive\r\n"));
        peer.Send(FrameType.Stdin, 1, []);
        var (_, output) = peer.ReadUntil(FrameType.Exit, 1);
        Assert.Contains("still alive", output);
    }

    [Fact]
    public void AChannelThatWasKilledForStdinOverflowCanBeReusedAfterItEnded()
    {
        using var peer = new Peer();
        // A process that never reads its stdin: more than the 4 MiB the agent will queue kills it.
        peer.Start(1, new StartMessage("cmd.exe", "/c ping -n 60 127.0.0.1 >nul", null, null));
        peer.ReadUntil(FrameType.Started, 1);
        var chunk = new byte[Frame.MaxPayload];
        for (var i = 0; i < 8; i++)
        {
            peer.Send(FrameType.Stdin, 1, chunk);
        }

        peer.ReadUntil(FrameType.Error, 1);
        peer.ReadUntil(FrameType.Exit, 1);

        peer.Start(1, new StartMessage("findstr.exe", "\"^\"", null, null));
        peer.ReadUntil(FrameType.Started, 1);
        peer.Send(FrameType.Stdin, 1, Encoding.UTF8.GetBytes("second life\r\n"));
        peer.Send(FrameType.Stdin, 1, []);
        var (_, output) = peer.ReadUntil(FrameType.Exit, 1);
        Assert.Contains("second life", output);
    }

    [Fact]
    public void KillingAProcessAfterItWasDisposedIsHarmless()
    {
        var pipe = new PipeProcess(new StartMessage("cmd.exe", "/c exit 0", null, null));
        pipe.Dispose();
        pipe.Kill();

        var pty = new PtyProcess(new StartMessage("cmd.exe", "/c exit 0", null, new PtySize(80, 24)));
        pty.Dispose();
        pty.Kill();
        pty.Resize(new PtySize(100, 30));
    }

    [Fact]
    public void AFailedPtyStartDoesNotLeakHandles()
    {
        var before = Process.GetCurrentProcess().HandleCount;
        for (var i = 0; i < 100; i++)
        {
            Assert.ThrowsAny<Exception>(() => new PtyProcess(new StartMessage("no-such-program-hyperward.exe", null, null, new PtySize(80, 24))));
        }

        for (var i = 0; i < 100; i++)
        {
            Assert.ThrowsAny<Exception>(() => new PtyProcess(new StartMessage("cmd.exe", null, null, new PtySize(0, 0))));
        }

        // No GC here: a handle must be given back when the start fails, not whenever a finalizer gets to it.
        var after = Process.GetCurrentProcess().HandleCount;
        Assert.True(after - before < 50, $"handles grew from {before} to {after}");
    }

    [Fact]
    public void AnEmptyWorkingDirectoryMeansTheAgentsOwnInBothModes()
    {
        foreach (var pty in new PtySize?[] { null, new PtySize(80, 24) })
        {
            using var peer = new Peer();
            peer.Start(1, new StartMessage("cmd.exe", "/c echo hello", "", pty));
            var (_, output) = peer.ReadUntil(FrameType.Exit, 1);
            Assert.Contains("hello", output);
        }
    }

    [Fact]
    public void KillingAPtyProcessKillsItsDescendantsToo()
    {
        var dir = TestTemp.NewPath("hwagent");
        Directory.CreateDirectory(dir);
        try
        {
            var name = "hwping" + Guid.NewGuid().ToString("N")[..8];
            File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(dir, name + ".exe"));
            using var peer = new Peer();
            peer.Start(1, new StartMessage("cmd.exe", $"/c \"{Path.Combine(dir, name + ".exe")}\" -n 120 127.0.0.1 >nul", null, new PtySize(80, 24)));
            peer.ReadUntil(FrameType.Started, 1);
            var grandchild = WaitFor(name);
            Assert.NotNull(grandchild);
            try
            {
                peer.Send(FrameType.Kill, 1, []);
                peer.ReadUntil(FrameType.Exit, 1);
                Assert.True(grandchild.WaitForExit(5000), "the grandchild survived the kill");
            }
            finally
            {
                try { grandchild.Kill(); } catch (Exception) { }
            }
        }
        finally
        {
            try { TestTemp.Delete(dir); } catch (IOException) { }
        }
    }

    private static Process? WaitFor(string name)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var found = Process.GetProcessesByName(name);
            if (found.Length > 0)
            {
                return found[0];
            }

            Thread.Sleep(100);
        }

        return null;
    }
}
