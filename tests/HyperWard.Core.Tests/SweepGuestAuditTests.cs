using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using HyperWard.Agent;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Tests added by the mutation sweep (docs/mutation-sweep.md) for <see cref="GuestSessionTable"/> and <see cref="AuditLog"/>.</summary>
public sealed class SweepGuestAuditTests : IDisposable
{
    private static readonly Guid Vm = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly Policy GuestExec = Policy.Parse("read,guest-exec", null);

    private readonly string _dir = TestTemp.NewPath("hw-sweepaudit");

    public SweepGuestAuditTests() => Directory.CreateDirectory(_dir);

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

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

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

    private static readonly string[] Silent = ["cmd.exe", "/c", "ping -n 30 127.0.0.1 >nul"];

    // ---- GuestSessionTable ----------------------------------------------------------------------------------------------

    [Fact]
    public void TheLimitsAreTheDocumentedNumbers()
    {
        Assert.Equal(8, GuestSessionTable.MaxPerOwner);
        Assert.Equal(64, GuestSessionTable.MaxChannelsPerSession);
        Assert.Equal(256, GuestSessionTable.MaxTrackedChannelsPerSession);
        Assert.Equal(TimeSpan.FromMinutes(5), GuestSessionTable.MaxOpenTimeout);
        Assert.Equal(TimeSpan.FromMinutes(15), GuestSessionTable.DefaultIdleTimeout);
        Assert.Equal(8L * GuestClient.MaxSessionBufferedBytes, GuestSessionTable.MaxBufferedBytesPerOwner);
        Assert.Equal(60_000, BrokerServer.MaxGuestReadMs);
        Assert.Equal(64 * 1024, BrokerServer.MaxRequestChars);
    }

    // These are real processes: a slow machine can have 64 of them still running, which is the other limit.
    private static void StartWhenThereIsRoom(GuestSessionTable table, long session, string[] command)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                table.Start("owner", GuestExec, session, command, null, null);
                return;
            }
            catch (HyperWardException ex) when (ex.Message.Contains("run in one guest session") && waited.Elapsed < TimeSpan.FromMinutes(1))
            {
                Thread.Sleep(20);
            }
        }
    }

    [Fact]
    public void ASessionTracksTwoHundredAndFiftySixProcessesNeverReadAndRefusesTheNext()
    {
        using var table = new GuestSessionTable((_, _) => Loopback());
        var session = table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        var exit = new[] { "cmd.exe", "/c", "exit" };
        Parallel.For(0, GuestSessionTable.MaxTrackedChannelsPerSession, new ParallelOptions { MaxDegreeOfParallelism = 16 }, _ =>
            StartWhenThereIsRoom(table, session, exit));
        var ex = Assert.Throws<HyperWardException>(() => table.Start("owner", GuestExec, session, exit, null, null));
        Assert.Equal(ErrorCode.InvalidState, ex.Code);
        Assert.Contains("256 processes whose results were never read", ex.Message);
    }

    [Fact]
    public void AWriteIsCheckedAgainstThePolicyOfTheCallNotOfTheOpen()
    {
        using var table = new GuestSessionTable((_, _) => Loopback());
        var session = table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        var channel = table.Start("owner", GuestExec, session, Silent, null, null);
        var narrowed = GuestExec.Narrow([Tier.Read], null);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => table.Write("owner", narrowed, session, channel, [1, 2])));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => table.Write("owner", narrowed, session, channel, [])));
        table.Write("owner", GuestExec, session, channel, [1, 2]);
        table.Kill("owner", session, channel);
    }

    [Fact]
    public void AnIdleSessionExpiresExactlyAtTheTimeoutAndNotOneTickBefore()
    {
        var time = new ManualTime();
        using var table = new GuestSessionTable((_, _) => Loopback(), TimeSpan.FromMinutes(10), time);
        table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1));
        Assert.Equal(0, table.ExpireIdle());
        Assert.Equal(1, table.Count);
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(1, table.ExpireIdle());
        Assert.Equal(0, table.Count);
    }

    [Fact]
    public void AReadThatWaitedCountsAsATouchAtTheTimeItReturned()
    {
        var time = new ManualTime();
        using var table = new GuestSessionTable((_, _) => Loopback(), TimeSpan.FromMinutes(10), time);
        var session = table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        var channel = table.Start("owner", GuestExec, session, Silent, null, null);
        // The clock moves once the read is seen waiting, not after a guessed delay: on a busy machine the guess landed after the read
        // had returned. A thread of its own, so that a busy pool cannot hold it back past the read's timeout.
        var advancedDuringTheRead = false;
        var clockMover = new Thread(() =>
        {
            if (SpinWait.SpinUntil(() => table.ReadsWaiting(session) == 1, Wait))
            {
                time.Advance(TimeSpan.FromMinutes(11));
                advancedDuringTheRead = table.ReadsWaiting(session) == 1;
            }
        });
        clockMover.Start();
        Assert.Equal(ErrorCode.Timeout, CodeOf(() => table.Read("owner", session, channel, TimeSpan.FromSeconds(5))));
        clockMover.Join();
        Assert.True(advancedDuringTheRead, "the clock did not move while the read was waiting, so nothing was tested");
        Assert.Equal(0, table.ExpireIdle());
        table.Kill("owner", session, channel);
    }

    // ---- AuditLog -------------------------------------------------------------------------------------------------------

    private string LogPath => Path.Combine(_dir, "audit.jsonl");

    private static JsonObject Record(int pad = 0) => new() { ["op"] = "x", ["pad"] = new string('p', pad) };

    private static long LengthOf(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return stream.Length;
    }

    [Fact]
    public void ARecordThatFillsTheFileExactlyDoesNotRotateAndTheNextOneDoes()
    {
        var fixedClock = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using (var probe = new AuditLog(Path.Combine(_dir, "probe.jsonl"), clock: () => fixedClock))
        {
            Assert.True(probe.TryAppend(Record(), out _));
        }

        var bare = LengthOf(Path.Combine(_dir, "probe.jsonl"));
        var pad = (int)(128 - bare);
        Assert.True(pad >= 0);
        using var log = new AuditLog(LogPath, maxBytes: 256, clock: () => fixedClock);
        Assert.True(log.TryAppend(Record(pad), out _));
        Assert.Equal(128, LengthOf(LogPath));
        Assert.True(log.TryAppend(Record(pad), out _));
        Assert.Equal(256, LengthOf(LogPath));
        Assert.False(File.Exists(LogPath + ".1"));
        Assert.True(log.TryAppend(Record(pad), out _));
        Assert.True(File.Exists(LogPath + ".1"));
        Assert.Equal(128, LengthOf(LogPath));
    }

    [Fact]
    public void ASmallMaxBytesIsRaisedToTwoHundredAndFiftySix()
    {
        using var log = new AuditLog(LogPath, maxBytes: 1);
        Assert.True(log.TryAppend(Record(), out _));
        Assert.True(log.TryAppend(Record(), out _));
        Assert.False(File.Exists(LogPath + ".1"));
    }

    [Fact]
    public void WhileTheLogIsOpenNobodyElseMayWriteToItButAReaderMayRead()
    {
        using var log = new AuditLog(LogPath);
        Assert.True(log.TryAppend(Record(), out _));
        Assert.Throws<IOException>(() => new FileStream(LogPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
        Assert.Throws<IOException>(() => File.Delete(LogPath));
        Assert.True(LengthOf(LogPath) > 0);
    }

    [Fact]
    public void ANewLogOnAnExistingFileAppendsToItAndNeverTruncates()
    {
        using (var first = new AuditLog(LogPath))
        {
            Assert.True(first.TryAppend(Record(), out _));
        }

        using (var second = new AuditLog(LogPath))
        {
            Assert.True(second.TryAppend(Record(), out _));
        }

        Assert.Equal(2, File.ReadAllLines(LogPath).Length);
    }
}
