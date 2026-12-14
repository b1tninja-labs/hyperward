using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using HyperWard.Agent;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Regression tests for the findings of the review of the broker's guest operations.</summary>
public sealed class GuestHardeningTests
{
    private static readonly Guid Vm = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly Policy GuestExec = Policy.Parse("read,guest-exec", null);

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    /// <summary>A guest client wired to a real agent Session over loopback TCP.</summary>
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

    [Fact]
    public void ParallelOpensCannotExceedTheOwnersSessionCap()
    {
        using var table = new GuestSessionTable((_, _) =>
        {
            Thread.Sleep(150); // connecting takes time, which is the window the cap used to leak through
            return Loopback();
        });
        var results = Enumerable.Range(0, 24).AsParallel().WithDegreeOfParallelism(24).Select(_ =>
        {
            try
            {
                table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
                return true;
            }
            catch (HyperWardException e) when (e.Code == ErrorCode.InvalidState)
            {
                return false;
            }
        }).ToList();
        Assert.Equal(GuestSessionTable.MaxPerOwner, results.Count(r => r));
        Assert.Equal(GuestSessionTable.MaxPerOwner, table.Count);
    }

    [Fact]
    public void AFailedOpenGivesItsReservedSlotBack()
    {
        var fail = true;
        using var table = new GuestSessionTable((_, _) => fail ? throw new GuestException("no agent") : Loopback());
        for (var i = 0; i < GuestSessionTable.MaxPerOwner + 3; i++)
        {
            Assert.Throws<GuestException>(() => table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(1)));
        }

        fail = false;
        table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        Assert.Equal(1, table.Count);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(0)]
    [InlineData(-5)]
    public void TheOpenTimeoutIsClampedToFiveMinutes(int milliseconds)
    {
        TimeSpan seen = default;
        using var table = new GuestSessionTable((_, timeout) =>
        {
            seen = timeout;
            return Loopback();
        });
        table.Open("owner", GuestExec, Vm, TimeSpan.FromMilliseconds(milliseconds));
        Assert.Equal(GuestSessionTable.MaxOpenTimeout, seen);
    }

    [Fact]
    public void OutputNobodyReadsIsCappedAndTheExitSaysHowMuchWasDropped()
    {
        using var client = Loopback();
        var channel = client.Start(["cmd.exe", "/c", "for /l %i in (1,1,200000) do @echo xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"]);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
        while (!channel.IsFinished && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(100);
        }

        Assert.True(channel.IsFinished);
        long kept = 0;
        GuestEvent? last = null;
        while (channel.Read(TimeSpan.Zero) is { } ev)
        {
            kept += ev.Data.Length;
            last = ev;
        }

        Assert.True(kept <= GuestChannel.MaxBufferedBytes, $"kept {kept} bytes");
        Assert.NotNull(last);
        Assert.Equal(GuestEventKind.Exit, last!.Kind);
        Assert.Contains("discarded", last.Message);
    }

    [Fact]
    public async Task AProcessThatDoesNotReadStdinCannotBlockTheWriterOrAKill()
    {
        using var client = Loopback();
        var channel = client.Start(["ping.exe", "-n", "60", "127.0.0.1"]);

        var write = Task.Run(() => channel.Write(new byte[3 * 1024 * 1024]));
        Assert.Equal(write, await Task.WhenAny(write, Task.Delay(TimeSpan.FromSeconds(30))));
        await write;

        channel.Kill();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        GuestEvent? ended = null;
        while (ended is null && DateTime.UtcNow < deadline)
        {
            if (channel.Read(TimeSpan.FromSeconds(1)) is { Kind: GuestEventKind.Exit or GuestEventKind.Error } ev)
            {
                ended = ev;
            }
        }

        Assert.NotNull(ended);
    }

    [Fact]
    public async Task AServerCannotTakeAPipeNameSomeoneElseAlreadyHolds()
    {
        var name = "hw-squat-" + Guid.NewGuid().ToString("N");
        using var squatter = new NamedPipeServerStream(name, PipeDirection.InOut, 4);
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var server = new BrokerServer(name, new InMemoryBackend([]), BrokerConfig.Parse($$"""{"callers":[{"sid":"{{sid}}","tiers":["read"]}]}"""), _ => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<Exception>(() => server.RunAsync(stop.Token));
        Assert.False(stop.IsCancellationRequested, "the server should have refused the name at once, not run until the timeout");
    }
}
