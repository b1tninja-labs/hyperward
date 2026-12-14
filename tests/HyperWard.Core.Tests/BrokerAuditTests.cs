using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public sealed class BrokerAuditTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private static readonly Policy Everything = Policy.Parse("read,operate,provision,destructive", null);

    private readonly string _dir = TestTemp.NewPath("hw-audit");
    private readonly List<string> _stderr = [];

    public BrokerAuditTests() => Directory.CreateDirectory(_dir);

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

    private BrokerServer.Caller Caller(Policy? policy = null) => new("DOM\\agent", [MySid, "S-1-5-32-545"], policy ?? Everything);

    private BrokerServer Server(InMemoryBackend backend, AuditLog? log) =>
        new("unused", backend, new BrokerConfig([]), line => { lock (_stderr) { _stderr.Add(line); } }, auditLog: log);

    // The broker keeps the file open for writing, so a reader has to share write access, as Get-Content and Notepad do.
    private static string[] Lines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private List<JsonObject> Records() => Lines(LogPath).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();

    private static (InMemoryBackend Backend, Guid Vm) Host(string name = "scratch")
    {
        var backend = new InMemoryBackend([]);
        return (backend, backend.CreateVm(new CreateVmRequest(name)).Id);
    }

    private static string Delete(Guid vm, string name = "scratch") => $$"""{"op":"delete_vm","vm":"{{vm}}","name":"{{name}}"}""";

    [Fact]
    public void EveryRequestGetsARecordWithTimeCallerSidOpIdsAndOutcome()
    {
        var clock = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(2));
        using var log = new AuditLog(LogPath, clock: () => clock);
        var (backend, vm) = Host();
        var server = Server(backend, log);

        server.Handle(Caller(), """{"op":"list_vms"}""");
        server.Handle(Caller(), $$"""{"op":"vm_power","vm":"{{vm}}","action":"start"}""");
        server.Handle(Caller(), $$"""{"op":"vm_power","vm":"{{vm}}","action":"start"}""");

        var records = Records();
        Assert.Equal(["outcome", "started", "outcome", "started", "outcome"], records.Select(r => (string)r["phase"]!));
        Assert.All(records, r =>
        {
            Assert.Equal("2026-03-04T03:06:07.000Z", (string)r["ts"]!);
            Assert.Equal("DOM\\agent", (string)r["caller"]!);
            Assert.Equal(MySid, (string)r["sid"]!);
        });
        Assert.Equal(["list_vms", "vm_power", "vm_power", "vm_power", "vm_power"], records.Select(r => (string)r["op"]!));
        Assert.Equal(vm.ToString(), (string)records[1]["ids"]!["vm"]!);
        Assert.Equal(0, (int)records[2]["code"]!);
        Assert.Equal("Ok", (string)records[2]["outcome"]!);
        Assert.Equal((int)ErrorCode.InvalidState, (int)records[4]["code"]!);
        Assert.Equal(records[1]["rid"]!.ToString(), records[2]["rid"]!.ToString());
        Assert.NotEqual(records[1]["rid"]!.ToString(), records[3]["rid"]!.ToString());
        Assert.Equal([1L, 2, 3, 4, 5], records.Select(r => (long)r["seq"]!));
        Assert.DoesNotContain(_stderr, l => l.Contains("FAILED", StringComparison.Ordinal));
    }

    [Fact]
    public void ARefusalAndABadLineAreRecordedToo()
    {
        using var log = new AuditLog(LogPath);
        var (backend, vm) = Host();
        var server = Server(backend, log);

        server.Handle(Caller(Policy.ReadOnly), $$"""{"op":"vm_power","vm":"{{vm}}","action":"start"}""");
        server.Handle(Caller(), "not json");

        var records = Records();
        Assert.Equal((int)ErrorCode.PolicyDenied, (int)records[1]["code"]!);
        Assert.Equal("?", (string)records[2]["op"]!);
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)records[2]["code"]!);
    }

    [Fact]
    public void ACreatedObjectsIdIsRecordedButNoNamesPathsOrOtherArguments()
    {
        using var log = new AuditLog(LogPath);
        var (backend, _) = Host();
        var server = Server(backend, log);
        var policy = Policy.Parse("read,provision,destructive", null);

        var reply = JsonNode.Parse(server.Handle(Caller(policy), """{"op":"create_vm","request":{"name":"TopSecretName-9f3"}}"""))!;
        Assert.True((bool)reply["ok"]!);
        server.Handle(Caller(policy), """{"op":"create_vhd","request":{"path":"C:\\TopSecretDir\\disk.vhdx","size_gb":1}}""");
        server.Handle(Caller(policy), """{"op":"guest_start","session":1,"request":{"argv":["cmd","/c","password=hunter2"]}}""");
        server.Handle(Caller(policy), """{"op":"guest_write","session":1,"channel":1,"data":"aHVudGVyMg=="}""");

        var text = string.Join("\n", Lines(LogPath));
        Assert.DoesNotContain("TopSecret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("aHVudGVyMg", text, StringComparison.Ordinal);
        Assert.DoesNotContain("password", text, StringComparison.Ordinal);
        var outcome = Records().First(r => (string)r["op"]! == "create_vm" && (string)r["phase"]! == "outcome");
        Assert.Equal((string)reply["result"]!["id"]!, (string)outcome["result_id"]!);
        var write = Records().Last(r => (string)r["op"]! == "guest_write");
        Assert.Equal("1", (string)write["ids"]!["session"]!);
    }

    private sealed class SpyLog(string path, Func<string, bool> allow, Action<string> seen) : AuditLog(path)
    {
        public override bool TryAppend(JsonObject record, out string? error)
        {
            var phase = (string)record["phase"]!;
            seen(phase);
            if (!allow(phase))
            {
                error = "simulated";
                return false;
            }

            return base.TryAppend(record, out error);
        }
    }

    [Fact]
    public void TheStartedRecordIsWrittenBeforeTheBackendRunsAndTheOutcomeAfter()
    {
        var (backend, vm) = Host();
        var seen = new List<(string Phase, int Vms)>();
        using var log = new SpyLog(LogPath, _ => true, phase => seen.Add((phase, backend.ListVms().Count)));
        var server = Server(backend, log);

        server.Handle(Caller(), Delete(vm));

        Assert.Equal([("started", 1), ("outcome", 0)], seen);
    }

    [Fact]
    public void ACrashMidOperationLeavesAStartedRecordWithNoOutcome()
    {
        var (backend, vm) = Host();
        using var log = new SpyLog(LogPath, phase => phase != "outcome", _ => { });
        var server = Server(backend, log);

        server.Handle(Caller(), Delete(vm));

        var records = Records();
        var only = Assert.Single(records);
        Assert.Equal("started", (string)only["phase"]!);
        Assert.Equal("delete_vm", (string)only["op"]!);
        Assert.Equal(vm.ToString(), (string)only["ids"]!["vm"]!);
    }

    [Fact]
    public void WithoutAWritableLogDestructiveAndProvisionOpsAreRefusedAndReadsContinue()
    {
        var (backend, vm) = Host();
        using var log = new AuditLog(LogPath);
        var server = Server(backend, log);
        server.Handle(Caller(), """{"op":"list_vms"}""");

        // Another process holding the file with no sharing makes every write fail. Drop the broker's own handle first.
        log.Dispose();
        using var held = new FileStream(LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var denied = JsonNode.Parse(server.Handle(Caller(), Delete(vm)))!;
        Assert.False((bool)denied["ok"]!);
        Assert.Equal((int)ErrorCode.BackendFailure, (int)denied["code"]!);
        Assert.Contains("audit", (string)denied["error"]!, StringComparison.OrdinalIgnoreCase);
        var create = JsonNode.Parse(server.Handle(Caller(), """{"op":"create_vm","request":{"name":"x"}}"""))!;
        Assert.False((bool)create["ok"]!);
        Assert.Single(backend.ListVms());

        var read = JsonNode.Parse(server.Handle(Caller(), """{"op":"list_vms"}"""))!;
        Assert.True((bool)read["ok"]!);
        Assert.Contains(_stderr, l => l.Contains("AUDIT FILE WRITE FAILED", StringComparison.Ordinal));

        held.Dispose();
        Assert.True((bool)JsonNode.Parse(server.Handle(Caller(), Delete(vm)))!["ok"]!);
        Assert.Empty(backend.ListVms());
    }

    [Fact]
    public void TheFileRotatesAtTheSizeCapAndKeepsOnlyTheNewestFiles()
    {
        var n = 0;
        using var log = new AuditLog(LogPath, maxBytes: 400, keep: 2, clock: () => DateTimeOffset.UnixEpoch.AddSeconds(n++));
        for (var i = 0; i < 40; i++)
        {
            Assert.True(log.TryAppend(new JsonObject { ["op"] = "x", ["i"] = i }, out var error), error);
        }

        Assert.True(File.Exists(LogPath + ".1"));
        Assert.True(File.Exists(LogPath + ".2"));
        Assert.False(File.Exists(LogPath + ".3"));
        Assert.All([LogPath, LogPath + ".1", LogPath + ".2"], f => Assert.True(new FileInfo(f).Length <= 400));

        // Whole lines only, newest in the live file, in order across the files.
        var all = new[] { LogPath + ".2", LogPath + ".1", LogPath }.SelectMany(Lines).Select(l => (long)JsonNode.Parse(l)!["seq"]!).ToList();
        Assert.Equal(all.OrderBy(x => x), all);
        Assert.Equal(40, all[^1]);
    }

    [Fact]
    public void AConfigNamesTheAuditFile()
    {
        var config = BrokerConfig.Parse($$"""{"audit_file":"D:\\logs\\hw.jsonl","callers":[{"sid":"{{MySid}}"}]}""");
        Assert.Equal("D:\\logs\\hw.jsonl", config.AuditFile);
        Assert.Null(BrokerConfig.Parse($$"""{"callers":[{"sid":"{{MySid}}"}]}""").AuditFile);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => BrokerConfig.Parse($$"""{"audit_flie":"x","callers":[{"sid":"{{MySid}}"}]}""")).Code);
    }
}
