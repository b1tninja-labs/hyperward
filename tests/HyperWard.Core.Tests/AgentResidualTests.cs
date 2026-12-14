using System.Net;
using System.Net.Sockets;
using System.Text;
using HyperWard.Agent;
using HyperWard.Core;
using HyperWard.Guest;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Residual risks left by the guest-agent review.</summary>
[Collection("agent-handles")]
public sealed class AgentResidualTests
{
    private static readonly Guid Vm = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Policy GuestExec = Policy.Parse("read,guest-exec", null);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // ---- 1: PtyProcess pipe cleanup ---------------------------------------------------------------------------------

    [Fact]
    public void AFailedSecondCreatePipeClosesTheFirstPipesHandles()
    {
        var opened = new List<SafeFileHandle>();
        var calls = 0;
        bool Factory(out SafeFileHandle read, out SafeFileHandle write)
        {
            if (++calls == 2)
            {
                read = new SafeFileHandle();
                write = new SafeFileHandle();
                return false;
            }

            var ok = PtyProcess.CreateOsPipe(out read, out write);
            opened.Add(read);
            opened.Add(write);
            return ok;
        }

        Assert.ThrowsAny<Exception>(() => new PtyProcess(new StartMessage("cmd.exe", null, null, new PtySize(80, 25)), Factory));
        Assert.Equal(2, calls);
        Assert.Equal(2, opened.Count);
        Assert.All(opened, h => Assert.True(h.IsClosed));
    }

    [Fact]
    public void AFailedFirstCreatePipeThrowsWithNothingOpen()
    {
        Assert.ThrowsAny<Exception>(() => new PtyProcess(
            new StartMessage("cmd.exe", null, null, new PtySize(80, 25)),
            (out SafeFileHandle r, out SafeFileHandle w) => { r = new SafeFileHandle(); w = new SafeFileHandle(); return false; }));
    }

    // ---- 2: idle expiry while a read waits --------------------------------------------------------------------------

    [Fact]
    public async Task ASessionIsNotExpiredWhileAReadIsStillWaiting()
    {
        var time = new ManualTime();
        var stream = new FakeAgentStream();
        using var table = new GuestSessionTable((_, _) => GuestClient.FromStream(stream, Wait), TimeSpan.FromMinutes(10), time);
        var session = table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        var channel = table.Start("owner", GuestExec, session, ["x"], null, null);
        var read = Task.Run(() => Assert.Throws<HyperWardException>(() => table.Read("owner", session, channel, TimeSpan.FromSeconds(3))));
        await Task.Delay(500);
        time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(0, table.ExpireIdle());
        Assert.Equal(1, table.Count);
        Assert.Equal(ErrorCode.Timeout, (await read).Code);
        // The read counted as a touch when it returned, so the session expires only after another full timeout.
        Assert.Equal(0, table.ExpireIdle());
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, table.ExpireIdle());
    }

    // ---- 3 and 4: the agent's Session --------------------------------------------------------------------------------

    private sealed class Peer : IDisposable
    {
        private readonly TcpClient _tcp = new();
        public Stream Stream { get; }
        public Task SessionTask { get; }

        public Peer(Func<StartMessage, IChildProcess>? factory = null)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            SessionTask = Task.Run(async () =>
            {
                using var side = await listener.AcceptTcpClientAsync();
                try
                {
                    await new Session(side.GetStream(), _ => { }) { ChildFactory = factory }.RunAsync();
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

        public void Start(uint channel, StartMessage start) =>
            Stream.Write(Frame.EncodeJson(FrameType.Start, channel, start, AgentJson.Default.StartMessage));

        public Frame Read()
        {
            using var cts = new CancellationTokenSource(Wait);
            return Frame.ReadAsync(Stream, cts.Token).GetAwaiter().GetResult() ?? throw new EndOfStreamException();
        }

        public void Dispose() => _tcp.Dispose();
    }

    [Fact]
    public void AStartWithArgvAndNoArgsIsRefusedNotRunWithoutArguments()
    {
        var created = 0;
        using var peer = new Peer(_ =>
        {
            created++;
            throw new InvalidOperationException("must not be reached");
        });
        peer.Start(1, new StartMessage("cmd.exe", null, null, null, ["cmd.exe", "/c", "echo hi"]));
        var f = peer.Read();
        Assert.Equal(FrameType.Error, f.Type);
        Assert.Contains("argv", Encoding.UTF8.GetString(f.Payload), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, created);
    }

    private sealed class ThrowingChild : IChildProcess
    {
        public int Kills;

        public int Pid => 4242;

        public Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;

        public void Resize(PtySize size)
        {
        }

        public void Kill() => Interlocked.Increment(ref Kills);

        public Task<int> RunAsync(Func<int, ReadOnlyMemory<byte>, Task> onOutput, CancellationToken ct) =>
            throw new InvalidOperationException("boom");

        public void Dispose()
        {
        }
    }

    [Fact]
    public void AnUnexpectedExceptionFromRunAsyncReportsAnErrorAndKillsTheChild()
    {
        var child = new ThrowingChild();
        using var peer = new Peer(_ => child);
        peer.Start(1, new StartMessage("x", null, null, null));
        Assert.Equal(FrameType.Started, peer.Read().Type);
        var f = peer.Read();
        Assert.Equal(FrameType.Error, f.Type);
        Assert.Contains("boom", Encoding.UTF8.GetString(f.Payload));
        Assert.True(child.Kills >= 1);
        // The connection survives, and the channel is free again.
        peer.Start(1, new StartMessage("x", null, null, null));
        Assert.Equal(FrameType.Started, peer.Read().Type);
    }
}
