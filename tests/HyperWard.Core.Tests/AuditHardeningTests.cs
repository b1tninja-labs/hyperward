using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Agent;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The audit file's own defences: record size, what a caller can make it say, rotation, torn lines, disk space and the guest gate.</summary>
public sealed class AuditHardeningTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private static readonly Policy Everything = Policy.Parse("read,operate,provision,guest-exec,destructive", null);

    private readonly string _dir = TestTemp.NewPath("hw-audith");
    private readonly List<string> _stderr = [];
    private DateTimeOffset _now = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    public AuditHardeningTests() => Directory.CreateDirectory(_dir);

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

    private string LogPath => Path.Combine(_dir, "audit.jsonl");

    private string[] Stderr()
    {
        lock (_stderr)
        {
            return [.. _stderr];
        }
    }

    private BrokerServer.Caller Caller(string? sid = null) => new("DOM\\agent", [sid ?? MySid, "S-1-5-32-545"], Everything);

    private BrokerServer Server(InMemoryBackend backend, AuditLog? log, BrokerConfig? config = null, GuestSessionTable? guests = null) =>
        new("unused", backend, config ?? new BrokerConfig([]), line => { lock (_stderr) { _stderr.Add(line); } }, guests, auditLog: log);

    private AuditLog Log(long maxBytes = AuditLog.DefaultMaxBytes, int keep = AuditLog.DefaultKeep, long minFree = 0, Func<string, long?>? free = null) =>
        new(LogPath, maxBytes, keep, () => _now, minFree, line => { lock (_stderr) { _stderr.Add(line); } }, free);

    private static byte[] ReadAll(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private string[] Lines(string path) => Encoding.UTF8.GetString(ReadAll(path)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static (InMemoryBackend Backend, Guid Vm) Host()
    {
        var backend = new InMemoryBackend([]);
        return (backend, backend.CreateVm(new CreateVmRequest("scratch")).Id);
    }

    // ---- (1) what a caller can make a record say ------------------------------------------------------------------------

    [Fact]
    public void AHugeNonAsciiOpIsNeverCopiedIntoARecordAStderrLineOrTheReply()
    {
        using var log = Log();
        var server = Server(Host().Backend, log);
        var op = new string('é', 60_000);

        var reply = server.Handle(Caller(), $$"""{"op":"{{op}}"}""");

        var lines = Lines(LogPath);
        Assert.All(lines, l => Assert.True(Encoding.UTF8.GetByteCount(l) < AuditLog.MaxRecordBytes, $"record of {l.Length} chars"));
        var record = (JsonObject)JsonNode.Parse(lines.Single())!;
        Assert.Equal("?", (string)record["op"]!);
        Assert.True(((string)record["op_hint"]!).Length <= 33);
        Assert.All(Stderr(), l => Assert.True(l.Length < 500, $"stderr line of {l.Length}"));
        Assert.True(reply.Length < 700, $"reply of {reply.Length}");
        Assert.DoesNotContain(new string('é', 40), reply + string.Join("", lines) + string.Join("", Stderr()), StringComparison.Ordinal);
    }

    [Fact]
    public void ManyHugeRequestsCannotRotateEarlierHistoryOut()
    {
        using var log = Log(maxBytes: 64 * 1024, keep: 5);
        var (backend, vm) = Host();
        var server = Server(backend, log, new BrokerConfig([]) { BadRequestsPerMinute = 100_000 });
        server.Handle(Caller(), $$"""{"op":"delete_vm","vm":"{{vm}}","name":"scratch"}""");
        var op = new string('é', 60_000);

        for (var i = 0; i < 120; i++)
        {
            server.Handle(Caller(), $$"""{"op":"{{op}}"}""");
        }

        // 120 requests of 60K characters used to take ~380 KB each; now the whole run is small and the delete is still in the live file.
        Assert.False(File.Exists(LogPath + ".1"));
        Assert.Contains(Lines(LogPath), l => l.Contains("delete_vm", StringComparison.Ordinal) && l.Contains("started", StringComparison.Ordinal));
    }

    [Fact]
    public void AnyRecordIsBoundedInSizeWhateverItsFieldsAndStaysOneJsonLine()
    {
        using var log = Log();
        var wide = new JsonObject { ["phase"] = "outcome", ["op"] = "x" };
        for (var i = 0; i < 200; i++)
        {
            wide["f" + i] = new string('€', 5000);
        }

        Assert.True(log.TryAppend(wide, out var error), error);
        Assert.True(log.TryAppend(new JsonObject { ["op"] = new string('a', 100_000), ["ids"] = new JsonObject { ["vm"] = new string('b', 100_000) } }, out error), error);

        var lines = Lines(LogPath);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, l => Assert.True(Encoding.UTF8.GetByteCount(l) < AuditLog.MaxRecordBytes));
        var first = (JsonObject)JsonNode.Parse(lines[0])!;
        Assert.True((bool)first["truncated"]!);
        Assert.Equal("outcome", (string)first["phase"]!);
        Assert.Equal(1L, (long)first["seq"]!);
        var second = (JsonObject)JsonNode.Parse(lines[1])!;
        Assert.True(((string)second["op"]!).Length <= AuditLog.MaxFieldChars);
        Assert.EndsWith("~", (string)second["op"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void IdsAreGuidsOrShortTokensAndNothingElseIsCopied()
    {
        using var log = Log();
        var (backend, vm) = Host();
        var server = Server(backend, log);

        server.Handle(Caller(), $$"""{"op":"delete_vm","vm":"{{vm:B}}","name":"scratch","checkpoint":"{{new string('x', 60_000)}}","nic":"{{new string('é', 30)}}","disk":"Microsoft:ABC\\1","session":12,"channel":"oops\u0007"}""");

        var started = (JsonObject)JsonNode.Parse(Lines(LogPath)[0])!;
        var ids = (JsonObject)started["ids"]!;
        Assert.Equal(vm.ToString(), (string)ids["vm"]!);
        Assert.Equal("?", (string)ids["checkpoint"]!);
        Assert.Equal("?", (string)ids["nic"]!);
        Assert.Equal("Microsoft:ABC\\1", (string)ids["disk"]!);
        Assert.Equal("12", (string)ids["session"]!);
        Assert.Equal("?", (string)ids["channel"]!);
        Assert.All(Lines(LogPath), l => Assert.True(l.Length < 1000));
    }

    [Fact]
    public void EveryKnownOpIsServedAndAnUnknownOneIsNot()
    {
        using var log = Log();
        var server = Server(Host().Backend, log);
        foreach (var op in BrokerServer.KnownOps)
        {
            var reply = server.Handle(Caller(), $$"""{"op":"{{op}}"}""");
            Assert.DoesNotContain("Unknown op", reply, StringComparison.Ordinal);
        }

        Assert.Contains("Unknown op", server.Handle(Caller(), """{"op":"frobnicate"}"""), StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownAndMalformedRequestsAreRateLimitedPerCallerAndAKnownOpIsNot()
    {
        using var log = Log();
        var (backend, vm) = Host();
        var server = Server(backend, log, new BrokerConfig([]) { BadRequestsPerMinute = 5 });

        for (var i = 0; i < 40; i++)
        {
            Assert.Contains("\"ok\":false", server.Handle(Caller(), i % 2 == 0 ? "not json" : """{"op":"nope"}"""), StringComparison.Ordinal);
        }

        Assert.Equal(5, Lines(LogPath).Length);
        Assert.Single(Stderr(), l => l.Contains("suppressed", StringComparison.Ordinal));

        // Another caller has its own allowance, and a request for an op the broker serves is never counted.
        server.Handle(Caller("S-1-5-21-1-2-3-1001"), """{"op":"nope"}""");
        server.Handle(Caller(), """{"op":"list_vms"}""");
        server.Handle(Caller(), $$"""{"op":"delete_vm","vm":"{{vm}}","name":"scratch"}""");
        var ops = Lines(LogPath).Select(l => (string)JsonNode.Parse(l)!["op"]!).ToList();
        Assert.Equal(5 + 1 + 1 + 2, ops.Count);
        Assert.Empty(backend.ListVms());
    }

    [Fact]
    public void TheLimiterRefillsOverTimeAndReportsWhatItSkipped()
    {
        var time = new ManualTime();
        var limiter = new BadRequestLimiter(60, time);
        for (var i = 0; i < 60; i++)
        {
            Assert.True(limiter.TryTake("a", out _));
        }

        Assert.False(limiter.TryTake("a", out var first));
        Assert.False(limiter.TryTake("a", out var second));
        Assert.Equal((1, 2), (first, second));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(limiter.TryTake("a", out var skipped));
        Assert.Equal(2, skipped);
    }

    [Fact]
    public void TheConfigNamesTheLimitsAndRefusesNonsense()
    {
        var config = BrokerConfig.Parse($$"""{"audit_min_free_mb":64,"bad_requests_per_minute":7,"callers":[{"sid":"{{MySid}}"}]}""");
        Assert.Equal(64, config.AuditMinFreeMb);
        Assert.Equal(7, config.BadRequestsPerMinute);
        Assert.Throws<HyperWardException>(() => BrokerConfig.Parse($$"""{"bad_requests_per_minute":0,"callers":[{"sid":"{{MySid}}"}]}"""));
        Assert.Throws<HyperWardException>(() => BrokerConfig.Parse($$"""{"audit_min_free_mb":-1,"callers":[{"sid":"{{MySid}}"}]}"""));
    }

    // ---- (2) rotation ---------------------------------------------------------------------------------------------------

    private void Fill(AuditLog log, int count, int start = 0)
    {
        for (var i = start; i < start + count; i++)
        {
            Assert.True(log.TryAppend(new JsonObject { ["op"] = "x", ["i"] = i }, out var error), error);
        }
    }

    [Fact]
    public void AFailedMoveLeavesEveryFileAndKeepsAppendingWithOneWarningAMinute()
    {
        using var log = Log(maxBytes: 400, keep: 2);
        Fill(log, 40);
        Assert.True(File.Exists(LogPath + ".1") && File.Exists(LogPath + ".2"));
        var before1 = ReadAll(LogPath + ".1");
        var before2 = ReadAll(LogPath + ".2");

        // A reader that does not share delete makes renaming file.1 fail.
        using var held = new FileStream(LogPath + ".1", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var liveBefore = ReadAll(LogPath).Length;
        Fill(log, 30, 100);

        Assert.Equal(before1, ReadAll(LogPath + ".1"));
        Assert.Equal(before2, ReadAll(LogPath + ".2"));
        Assert.False(File.Exists(LogPath + ".2.drop"));
        Assert.True(ReadAll(LogPath).Length > liveBefore);
        Assert.True(ReadAll(LogPath).Length > 400, "the live file grows past the cap instead of refusing records");
        Assert.Single(Stderr(), l => l.Contains("cannot be rotated", StringComparison.Ordinal));

        // A minute later it tries again, still deletes nothing, and warns again.
        _now += TimeSpan.FromMinutes(2);
        Fill(log, 5, 200);
        Assert.Equal(before1, ReadAll(LogPath + ".1"));
        Assert.Equal(before2, ReadAll(LogPath + ".2"));
        Assert.Equal(2, Stderr().Count(l => l.Contains("cannot be rotated", StringComparison.Ordinal)));
        var seqs = Lines(LogPath).Select(l => (long)JsonNode.Parse(l)!["seq"]!).ToList();
        Assert.Equal(seqs.OrderBy(x => x), seqs);
    }

    [Fact]
    public void RotationWorksAgainOnceTheObstacleIsGone()
    {
        using var log = Log(maxBytes: 400, keep: 2);
        Fill(log, 40);
        var held = new FileStream(LogPath + ".1", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Fill(log, 20, 100);
        held.Dispose();
        _now += TimeSpan.FromMinutes(2);
        Fill(log, 20, 200);

        Assert.True(new FileInfo(LogPath).Length <= 400);
        var all = new[] { LogPath + ".2", LogPath + ".1", LogPath }.SelectMany(Lines).Select(l => (long)JsonNode.Parse(l)!["seq"]!).ToList();
        Assert.Equal(all.OrderBy(x => x), all);
        Assert.Equal(80, all[^1]);
        Assert.False(File.Exists(LogPath + ".3"));
        Assert.False(File.Exists(LogPath + ".2.drop"));
    }

    // ---- (3) torn lines and disk space ----------------------------------------------------------------------------------

    [Fact]
    public void ATornLastLineNeverGetsGluedToTheNextRecord()
    {
        using (var first = Log())
        {
            Fill(first, 3);
        }

        // Cut the file in the middle of the third line, as a crash during a write would.
        var bytes = ReadAll(LogPath);
        File.WriteAllBytes(LogPath, bytes[..^12]);
        Assert.NotEqual((byte)'\n', File.ReadAllBytes(LogPath)[^1]);

        using var second = Log();
        Fill(second, 2, 10);

        var lines = Lines(LogPath);
        Assert.Equal(5, lines.Length);
        Assert.ThrowsAny<Exception>(() => JsonNode.Parse(lines[2]));
        Assert.All(lines.Where((_, i) => i != 2), l => Assert.NotNull(JsonNode.Parse(l)));
        Assert.Equal(11L, (long)JsonNode.Parse(lines[4])!["i"]!);
    }

    [Fact]
    public void AWriteThatFailedHalfwayIsFollowedByANewlineWhenTheDiskComesBack()
    {
        using var log = Log();
        Fill(log, 1);
        log.Dispose();
        File.AppendAllText(LogPath, "{\"half\":");
        Fill(log, 1, 5);

        var lines = Lines(LogPath);
        Assert.Equal(3, lines.Length);
        Assert.Equal("{\"half\":", lines[1]);
        Assert.NotNull(JsonNode.Parse(lines[2]));
    }

    [Fact]
    public void GatedOpsAreRefusedBeforeTheVolumeIsFullAndRunOnceThereIsRoom()
    {
        long free = 4L * 1024 * 1024;
        using var log = Log(minFree: 16L * 1024 * 1024, free: _ => free);
        var (backend, vm) = Host();
        var server = Server(backend, log);

        var refused = JsonNode.Parse(server.Handle(Caller(), $$"""{"op":"delete_vm","vm":"{{vm}}","name":"scratch"}"""))!;

        Assert.False((bool)refused["ok"]!);
        var text = (string)refused["error"]!;
        Assert.Contains("audit", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MiB", text, StringComparison.Ordinal);
        Assert.Single(backend.ListVms());
        Assert.True((bool)JsonNode.Parse(server.Handle(Caller(), """{"op":"list_vms"}"""))!["ok"]!);

        free = 64L * 1024 * 1024;
        Assert.True((bool)JsonNode.Parse(server.Handle(Caller(), $$"""{"op":"delete_vm","vm":"{{vm}}","name":"scratch"}"""))!["ok"]!);
        Assert.Empty(backend.ListVms());
    }

    // ---- (4) guest sessions follow the audit file -----------------------------------------------------------------------

    private readonly List<TcpListener> _listeners = [];

    private GuestClient Loopback(Guid vm, TimeSpan timeout)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _listeners.Add(listener);
        _ = Task.Run(async () =>
        {
            using var side = await listener.AcceptTcpClientAsync();
            await new Session(side.GetStream(), _ => { }).RunAsync();
        });
        var tcp = new TcpClient();
        tcp.Connect((IPEndPoint)listener.LocalEndpoint);
        return GuestClient.FromStream(tcp.GetStream(), TimeSpan.FromSeconds(30));
    }

    private (BrokerServer Server, GuestSessionTable Table, AuditLog Log, long Session, uint Channel, InMemoryBackend Backend) OpenedSession()
    {
        var table = new GuestSessionTable(Loopback, TimeSpan.FromSeconds(4));
        var log = Log();
        var (backend, vm) = Host();
        var server = Server(backend, log, guests: table);
        var opened = JsonNode.Parse(server.Handle(Caller(), $$"""{"op":"guest_open","vm":"{{vm}}"}"""))!;
        Assert.True((bool)opened["ok"]!, opened.ToJsonString());
        var session = (long)opened["result"]!["session"]!;
        var started = JsonNode.Parse(server.Handle(Caller(), $$$"""{"op":"guest_start","session":{{{session}}},"request":{"argv":["cmd","/c","ping -n 30 127.0.0.1"]}}"""))!;
        Assert.True((bool)started["ok"]!, started.ToJsonString());
        return (server, table, log, session, (uint)started["result"]!["channel"]!, backend);
    }

    [Fact]
    public void WhenTheAuditFileStopsBeingWritableGuestWriteIsRefusedAndEverySessionIsClosed()
    {
        var (server, table, log, session, channel, _) = OpenedSession();
        using var _l = log;
        using var _t = table;
        var write = $$"""{"op":"guest_write","session":{{session}},"channel":{{channel}},"data":"eA=="}""";
        Assert.True((bool)JsonNode.Parse(server.Handle(Caller(), write))!["ok"]!);
        Assert.Equal(1, table.Count);

        // Another process takes the file with no sharing, so the broker's handle is gone and nothing can be written.
        log.Dispose();
        using var held = new FileStream(LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        _now += TimeSpan.FromSeconds(30);

        var refused = JsonNode.Parse(server.Handle(Caller(), write))!;

        Assert.False((bool)refused["ok"]!);
        Assert.Contains("audit", (string)refused["error"]!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, table.Count);
        Assert.Contains(Stderr(), l => l.Contains("closed 1 guest session", StringComparison.Ordinal));

        // A kill only reduces risk, so it is not refused for the audit file; here the session is simply gone.
        var kill = (string)JsonNode.Parse(server.Handle(Caller(), $$"""{"op":"guest_kill","session":{{session}},"channel":{{channel}}}"""))!["error"]!;
        Assert.DoesNotContain("audit", kill, StringComparison.OrdinalIgnoreCase);
        var open = JsonNode.Parse(server.Handle(Caller(), """{"op":"guest_open","vm":"00000000-0000-0000-0000-000000000001"}"""))!;
        Assert.False((bool)open["ok"]!);
        Assert.Equal(0, table.Count);
    }

    [Fact]
    public void AFailedOutcomeRecordAlsoClosesTheSessions()
    {
        var (server, table, log, session, channel, _) = OpenedSession();
        using var _l = log;
        using var _t = table;
        log.Dispose();
        using var held = new FileStream(LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        // The write is reported as it was, but the failed outcome record closes everything.
        server.Handle(Caller(), $$"""{"op":"guest_hello","session":{{session}}}""");
        server.Handle(Caller(), """{"op":"list_vms"}""");

        Assert.Equal(0, table.Count);
        Assert.Contains(Stderr(), l => l.Contains("AUDIT FILE WRITE FAILED", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePeriodicProbeClosesSessionsEvenWhenNobodyCallsTheBroker()
    {
        var (_, table, log, _, _, backend) = OpenedSession();
        using var _l = log;
        using var _t = table;
        var server = new BrokerServer("hw-probe-" + Guid.NewGuid().ToString("N"), backend, new BrokerConfig([new(MySid, Everything)]), null, table, auditLog: log);
        using var cancel = new CancellationTokenSource();
        var run = Task.Run(() => server.RunAsync(cancel.Token));
        log.Dispose();
        using var held = new FileStream(LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        _now += TimeSpan.FromSeconds(30);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (table.Count > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);
        }

        await cancel.CancelAsync();
        await Task.WhenAny(run, Task.Delay(2000));
        Assert.Equal(0, table.Count);
    }
}
