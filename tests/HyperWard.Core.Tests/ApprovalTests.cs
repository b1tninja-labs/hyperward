using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>R10: an operator's approval, out of band, for the destructive tier and for chosen provision operations.</summary>
public sealed class ApprovalTests : IDisposable
{
    private static readonly string MySid = WindowsIdentity.GetCurrent().User!.Value;
    private static readonly string AgentSid = "S-1-5-21-1-2-3-2001";
    private static readonly string OtherAgentSid = "S-1-5-21-1-2-3-2002";
    private static readonly string AdminsSid = "S-1-5-32-544";
    private static readonly IReadOnlyDictionary<string, string> NoIds = new Dictionary<string, string>();

    private readonly string _dir = TestTemp.NewPath("hw-appr");
    private readonly List<AuditLog> _logs = [];
    private DateTimeOffset _now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    public ApprovalTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        // Close every audit log first: an open handle is what made the directory undeletable (about 12,600 leftovers).
        foreach (var log in _logs)
        {
            log.Dispose();
        }

        try
        {
            TestTemp.Delete(_dir);
        }
        catch (IOException)
        {
        }
    }

    // ---- The store: logic with fake callers and a fake clock ----------------------------------------------------------------

    private (ApprovalStore Store, List<ApprovalEvent> Journal) NewStore(int max = 5, bool journalWorks = true, TimeSpan? ttl = null)
    {
        var journal = new List<ApprovalEvent>();
        var store = new ApprovalStore(ttl ?? TimeSpan.FromMinutes(5), max, e =>
        {
            if (!journalWorks)
            {
                return false;
            }

            journal.Add(e);
            return true;
        }, () => _now);
        return (store, journal);
    }

    private static GateResult Gate(ApprovalStore store, string sid, string hash, string op = "delete_vm") =>
        store.Gate(sid, "DOM\\" + sid, op, hash, () => "summary", NoIds);

    [Fact]
    public void TheSameRequestHashesTheSameInAnyKeyOrderAndAnyChangeChangesIt()
    {
        var a = (JsonObject)JsonNode.Parse("""{"op":"delete_vm","vm":"x","name":"n","request":{"b":1,"a":[2,{"z":1,"y":2}]}}""")!;
        var b = (JsonObject)JsonNode.Parse("""{"request":{"a":[2,{"y":2,"z":1}],"b":1},"name":"n","vm":"x","op":"delete_vm"}""")!;
        var c = (JsonObject)JsonNode.Parse("""{"op":"delete_vm","vm":"x","name":"N","request":{"b":1,"a":[2,{"z":1,"y":2}]}}""")!;
        var d = (JsonObject)JsonNode.Parse("""{"op":"delete_vm","vm":"x","name":"n","request":{"b":1,"a":[{"z":1,"y":2},2]}}""")!;
        Assert.Equal(ApprovalStore.HashRequest(a), ApprovalStore.HashRequest(b));
        Assert.NotEqual(ApprovalStore.HashRequest(a), ApprovalStore.HashRequest(c));
        Assert.NotEqual(ApprovalStore.HashRequest(a), ApprovalStore.HashRequest(d));
        Assert.Equal(64, ApprovalStore.HashRequest(a).Length);
    }

    [Fact]
    public void ARequestIsHeldWithABrokerMadeIdAndAskingAgainReturnsTheSameEntry()
    {
        var (store, journal) = NewStore();
        var first = Gate(store, AgentSid, "h1");
        Assert.Equal(GateKind.Pending, first.Kind);
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", first.Entry!.Id);
        Assert.DoesNotContain(first.Entry.Id, "01IOLU");
        Assert.Equal(GateKind.Pending, Gate(store, AgentSid, "h1").Kind);
        Assert.Equal(first.Entry.Id, Gate(store, AgentSid, "h1").Entry!.Id);
        Assert.Equal([ApprovalEventKind.Requested], journal.Select(e => e.Kind));
    }

    [Fact]
    public void AnApprovedRequestRunsOnceForTheSameCallerAndThenNeedsApprovalAgain()
    {
        var (store, journal) = NewStore();
        var id = Gate(store, AgentSid, "h1").Entry!.Id;
        Assert.Equal(DecisionKind.Done, store.Approve(id.ToLowerInvariant().Replace("-", ""), "DOM\\op", "S-1-5-21-9", out _));

        var used = Gate(store, AgentSid, "h1");
        Assert.Equal(GateKind.Proceed, used.Kind);
        Assert.Equal(id, used.Entry!.Id);
        Assert.Equal("DOM\\op", used.Entry.DeciderName);

        var again = Gate(store, AgentSid, "h1");
        Assert.Equal(GateKind.Pending, again.Kind);
        Assert.NotEqual(id, again.Entry!.Id);
        Assert.Equal([ApprovalEventKind.Requested, ApprovalEventKind.Approved, ApprovalEventKind.Consumed, ApprovalEventKind.Requested], journal.Select(e => e.Kind));
    }

    [Fact]
    public void AnApprovalDoesNotServeADifferentRequestOrADifferentCaller()
    {
        var (store, _) = NewStore();
        var id = Gate(store, AgentSid, "h1").Entry!.Id;
        store.Approve(id, "op", "S-1-5-21-9", out _);

        var other = Gate(store, AgentSid, "h2");
        Assert.Equal(GateKind.Pending, other.Kind);
        Assert.NotEqual(id, other.Entry!.Id);

        var stranger = Gate(store, OtherAgentSid, "h1");
        Assert.Equal(GateKind.Pending, stranger.Kind);
        Assert.NotEqual(id, stranger.Entry!.Id);

        // The approved entry is still there for its own caller and request.
        Assert.Equal(GateKind.Proceed, Gate(store, AgentSid, "h1").Kind);
    }

    [Fact]
    public void ARequestNobodyApprovedLapsesAfterTheLifetimeAndIsJournalledAsExpired()
    {
        var (store, journal) = NewStore();
        var id = Gate(store, AgentSid, "h1").Entry!.Id;
        _now += TimeSpan.FromMinutes(5);
        Assert.Equal(DecisionKind.NotFound, store.Approve(id, "op", "S-1-5-21-9", out _));
        Assert.Contains(journal, e => e.Kind == ApprovalEventKind.Expired && e.Entry.Id == id);
        Assert.Empty(store.Pending());
        Assert.NotEqual(id, Gate(store, AgentSid, "h1").Entry!.Id);
    }

    [Fact]
    public void AnApprovalThatIsNotUsedInTimeLapsesAndTheLifetimeRunsFromTheApproval()
    {
        var (store, journal) = NewStore();
        var id = Gate(store, AgentSid, "h1").Entry!.Id;
        _now += TimeSpan.FromMinutes(4);
        store.Approve(id, "op", "S-1-5-21-9", out var approved);
        Assert.Equal(_now + TimeSpan.FromMinutes(5), approved!.ExpiresAt);

        _now += TimeSpan.FromMinutes(4.9);
        Assert.Equal(GateKind.Proceed, Gate(store, AgentSid, "h1").Kind);

        var second = Gate(store, AgentSid, "h2").Entry!.Id;
        store.Approve(second, "op", "S-1-5-21-9", out _);
        _now += TimeSpan.FromMinutes(5.1);
        Assert.Equal(GateKind.Pending, Gate(store, AgentSid, "h2").Kind);
        Assert.Contains(journal, e => e.Kind == ApprovalEventKind.Expired && e.Entry.Id == second);
    }

    [Fact]
    public void ADeniedRequestIsRefusedUntilItLapsesAndThenCanBeAskedAgain()
    {
        var (store, journal) = NewStore();
        var id = Gate(store, AgentSid, "h1").Entry!.Id;
        Assert.Equal(DecisionKind.Done, store.Deny(id, "DOM\\op", "S-1-5-21-9", out _));
        Assert.Equal(DecisionKind.WrongState, store.Approve(id, "op", "S-1-5-21-9", out _));
        Assert.Equal(GateKind.Denied, Gate(store, AgentSid, "h1").Kind);
        Assert.Equal(GateKind.Denied, Gate(store, AgentSid, "h1").Kind);
        Assert.Equal(DecisionKind.WrongState, store.Deny(id, "op", "S-1-5-21-9", out _));
        Assert.Equal("S-1-5-21-9", journal.Single(e => e.Kind == ApprovalEventKind.Denied).ApproverSid);

        _now += TimeSpan.FromMinutes(5);
        Assert.Equal(GateKind.Pending, Gate(store, AgentSid, "h1").Kind);
    }

    [Fact]
    public void AnApprovedButUnusedEntryCanBeRevokedByADenial()
    {
        var (store, _) = NewStore();
        var id = Gate(store, AgentSid, "h1").Entry!.Id;
        store.Approve(id, "op", "S-1-5-21-9", out _);
        Assert.Equal(DecisionKind.Done, store.Deny(id, "op", "S-1-5-21-9", out _));
        Assert.Equal(GateKind.Denied, Gate(store, AgentSid, "h1").Kind);
    }

    [Fact]
    public void ACallerIsCappedAndTheCapIsPerCaller()
    {
        var (store, _) = NewStore(max: 2);
        Assert.Equal(GateKind.Pending, Gate(store, AgentSid, "h1").Kind);
        Assert.Equal(GateKind.Pending, Gate(store, AgentSid, "h2").Kind);
        Assert.Equal(GateKind.TooMany, Gate(store, AgentSid, "h3").Kind);
        // Asking again about one already held is not a new entry.
        Assert.Equal(GateKind.Pending, Gate(store, AgentSid, "h2").Kind);
        Assert.Equal(GateKind.Pending, Gate(store, OtherAgentSid, "h3").Kind);

        _now += TimeSpan.FromMinutes(5);
        Assert.Equal(GateKind.Pending, Gate(store, AgentSid, "h3").Kind);
    }

    [Fact]
    public void NothingChangesWhenTheJournalCannotBeWritten()
    {
        var (store, _) = NewStore(journalWorks: false);
        Assert.Throws<ApprovalJournalException>(() => Gate(store, AgentSid, "h1"));
        Assert.Empty(store.Pending());

        var working = false;
        var seen = new List<ApprovalEventKind>();
        var flaky = new ApprovalStore(TimeSpan.FromMinutes(5), 5, e =>
        {
            seen.Add(e.Kind);
            return working;
        }, () => _now);
        working = true;
        var id = Gate(flaky, AgentSid, "h1").Entry!.Id;

        working = false;
        Assert.Throws<ApprovalJournalException>(() => flaky.Approve(id, "op", "S-1-5-21-9", out _));
        Assert.Equal(ApprovalState.Pending, flaky.Pending().Single().State);

        working = true;
        flaky.Approve(id, "op", "S-1-5-21-9", out _);
        working = false;
        // The use of an approval is journalled before it is used: if that fails the entry stays and the request does not run.
        Assert.Throws<ApprovalJournalException>(() => Gate(flaky, AgentSid, "h1"));
        Assert.Equal(ApprovalState.Approved, flaky.Pending().Single().State);
        working = true;
        Assert.Equal(GateKind.Proceed, Gate(flaky, AgentSid, "h1").Kind);
    }

    [Fact]
    public void AnUnknownIdIsNotFoundAndEveryDecisionNamesTheApprover()
    {
        var (store, journal) = NewStore();
        Assert.Equal(DecisionKind.NotFound, store.Approve("ZZZZ-ZZZZ", "op", "S-1-5-21-9", out _));
        var id = Gate(store, AgentSid, "h1").Entry!.Id;
        store.Approve(id, "DOM\\boss", "S-1-5-21-77", out _);
        var approved = journal.Single(e => e.Kind == ApprovalEventKind.Approved);
        Assert.Equal("DOM\\boss", approved.ApproverName);
        Assert.Equal("S-1-5-21-77", approved.ApproverSid);
    }

    // ---- The config ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void WithoutAnApprovalFieldNothingNeedsApprovalAndTheDefaultsHold()
    {
        var config = BrokerConfig.Parse($$"""{"callers":[{"sid":"{{AgentSid}}","tiers":["read","destructive"]}]}""");
        Assert.False(config.UsesApproval);
        Assert.False(config.NeedsApproval([AgentSid], "delete_vm"));
        Assert.Equal(TimeSpan.FromMinutes(5), config.ApprovalLifetime);
        Assert.Equal(5, config.ApprovalMaxPending);
    }

    [Fact]
    public void TheApprovalFieldTakesTiersAndOperationsAndRefusesAnythingElse()
    {
        var config = BrokerConfig.Parse($$"""
            {"approval_ttl_seconds":60,"approval_max_pending":3,
             "callers":[{"sid":"{{AgentSid}}","tiers":["read"],"approval":["destructive","create_vm"]}]}
            """);
        Assert.True(config.UsesApproval);
        foreach (var op in new[] { "delete_vm", "delete_checkpoint", "delete_vswitch", "create_vm" })
        {
            Assert.True(config.NeedsApproval([AgentSid], op), op);
        }

        Assert.False(config.NeedsApproval([AgentSid], "modify_vm"));
        Assert.False(config.NeedsApproval([AgentSid], "vm_power"));
        Assert.False(config.NeedsApproval([OtherAgentSid], "delete_vm"));
        Assert.Equal(TimeSpan.FromSeconds(60), config.ApprovalLifetime);
        Assert.Equal(3, config.ApprovalMaxPending);

        foreach (var bad in new[] { "\"read\"", "\"guest-exec\"", "\"guest_start\"", "\"list_vms\"", "\"everything\"" })
        {
            var ex = Assert.ThrowsAny<HyperWardException>(() => BrokerConfig.Parse($$"""{"callers":[{"sid":"{{AgentSid}}","approval":[{{bad}}]}]}"""));
            Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
        }

        Assert.ThrowsAny<HyperWardException>(() => BrokerConfig.Parse($$"""{"approval_ttl_seconds":1,"callers":[]}"""));
        Assert.ThrowsAny<HyperWardException>(() => BrokerConfig.Parse($$"""{"approval_max_pending":0,"callers":[]}"""));
    }

    [Fact]
    public void AnyMatchingEntryThatListsAnOperationPutsItBehindApproval()
    {
        var config = BrokerConfig.Parse($$"""
            {"callers":[{"sid":"{{AgentSid}}","tiers":["read","destructive"]},
                        {"sid":"S-1-5-32-545","tiers":["read","destructive"],"approval":["destructive"]}]}
            """);
        Assert.True(config.NeedsApproval([AgentSid, "S-1-5-32-545"], "delete_vm"));
        Assert.False(config.NeedsApproval([AgentSid], "delete_vm"));
    }

    [Fact]
    public void ABrokerThatNeedsApprovalWillNotStartWithoutAnAuditFile()
    {
        var config = BrokerConfig.Parse($$"""{"callers":[{"sid":"{{AgentSid}}","approval":["destructive"]}]}""");
        var ex = Assert.ThrowsAny<HyperWardException>(() => new BrokerServer("unused", new InMemoryBackend([]), config));
        Assert.Contains("audit", ex.Message);
    }

    // ---- The broker: a request that needs approval --------------------------------------------------------------------------

    private sealed class FailableLog(string path, Func<DateTimeOffset> clock) : AuditLog(path, clock: clock)
    {
        public bool Down { get; set; }

        /// <summary>Unhealthy by the probe (low headroom, say) while appends still succeed.</summary>
        public bool Unhealthy { get; set; }

        public override bool IsHealthy(out string? reason, bool force = false)
        {
            reason = Unhealthy ? "only 1 MiB is free on the audit volume" : null;
            return !Unhealthy;
        }

        public override bool TryAppend(JsonObject record, out string? error)
        {
            if (Down)
            {
                error = "disk full";
                return false;
            }

            return base.TryAppend(record, out error);
        }
    }

    private sealed class Rig
    {
        public required InMemoryBackend Backend { get; init; }
        public required BrokerServer Server { get; init; }
        public required FailableLog Log { get; init; }
        public required Guid Vm { get; init; }
        public required string LogPath { get; init; }

        public List<JsonObject> Records()
        {
            using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();
        }

        public IEnumerable<JsonObject> Approvals() => Records().Where(r => (string?)r["phase"] == "approval");
    }

    private Rig NewRig(string approval = "\"destructive\"", string tiers = "\"read\",\"operate\",\"provision\",\"destructive\"", string vmName = "scratch")
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest(vmName)).Id;
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".jsonl");
        var log = new FailableLog(path, () => _now);
        _logs.Add(log);
        var approvalField = approval.Length == 0 ? "" : $$""","approval":[{{approval}}]""";
        var entry = (string sid) => $$"""{"sid":"{{sid}}","tiers":[{{tiers}}]{{approvalField}},"limits":"memory_mb=8192"}""";
        var config = BrokerConfig.Parse($$"""{"callers":[{{entry(AgentSid)}},{{entry(OtherAgentSid)}}]}""");
        var server = new BrokerServer("unused", backend, config, auditLog: log, approvalClock: () => _now);
        return new Rig { Backend = backend, Server = server, Log = log, Vm = vm, LogPath = path };
    }

    private static BrokerServer.Caller Agent(string sid = "", string name = "DOM\\agent") =>
        new(name, [sid.Length == 0 ? AgentSid : sid, "S-1-5-32-545"], Policy.Parse("read,operate,provision,destructive", null));

    private static BrokerServer.Operator Operator(string name = "DOM\\boss", string sid = "S-1-5-21-1-2-3-9001", params string[] groups) =>
        new(name, sid, [sid, .. groups]);

    private static string Delete(Guid vm, string name = "scratch") =>
        new JsonObject { ["op"] = "delete_vm", ["vm"] = vm.ToString(), ["name"] = name }.ToJsonString();

    private static JsonObject Parse(string reply) => (JsonObject)JsonNode.Parse(reply)!;

    private static string Approve(Rig rig, string id, string verb = "approve") =>
        rig.Server.HandleAdmin(Operator(groups: AdminsSid), $$"""{"op":"{{verb}}","id":"{{id}}"}""");

    [Fact]
    public void WithApprovalNotConfiguredADestructiveRequestRunsAsBefore()
    {
        var rig = NewRig(approval: "");
        var reply = Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)));
        Assert.True((bool)reply["ok"]!);
        Assert.Empty(rig.Backend.ListVms());
        Assert.Empty(rig.Approvals());
    }

    [Fact]
    public void ADestructiveRequestIsHeldNotRunAndTheReplyCarriesAnIdAndWhatWouldRun()
    {
        var rig = NewRig();
        var reply = Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)));

        Assert.False((bool)reply["ok"]!);
        Assert.Equal(11, (int)reply["code"]!);
        var id = (string)reply["approval_id"]!;
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", id);
        var summary = (string)reply["summary"]!;
        Assert.Contains("delete_vm", summary);
        Assert.Contains(rig.Vm.ToString(), summary);
        Assert.Contains("'scratch'", summary);
        Assert.Contains(id, (string)reply["error"]!);
        Assert.Contains("--approve", (string)reply["error"]!);

        Assert.Single(rig.Backend.ListVms());

        // Asking again changes nothing and returns the same id; no "started" record exists because nothing started.
        Assert.Equal(id, (string)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["approval_id"]!);
        Assert.DoesNotContain(rig.Records(), r => (string?)r["phase"] == "started");
        Assert.Equal(["requested"], rig.Approvals().Select(r => (string)r["event"]!));
        Assert.Equal(11, (int)rig.Records().Last()["code"]!);
    }

    [Fact]
    public void ApprovalLetsTheSameCallersIdenticalRetryRunOnceAndEveryStepIsAudited()
    {
        var rig = NewRig();
        var id = (string)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["approval_id"]!;

        var approved = Parse(Approve(rig, id));
        Assert.True((bool)approved["ok"]!);
        Assert.Single(rig.Backend.ListVms());

        // Same request, different key order: the same request.
        var reply = Parse(rig.Server.Handle(Agent(), $$"""{"name":"scratch","vm":"{{rig.Vm}}","op":"delete_vm"}"""));
        Assert.True((bool)reply["ok"]!);
        Assert.Empty(rig.Backend.ListVms());

        var events = rig.Approvals().ToList();
        Assert.Equal(["requested", "approved", "consumed"], events.Select(r => (string)r["event"]!));
        Assert.All(events, r => Assert.Equal(id, (string)r["approval_id"]!));
        Assert.Equal(AgentSid, (string)events[0]["sid"]!);
        Assert.Equal("DOM\\boss", (string)events[1]["approver"]!);
        Assert.Equal("S-1-5-21-1-2-3-9001", (string)events[1]["approver_sid"]!);
        Assert.Equal("DOM\\boss", (string)events[2]["approver"]!);
        Assert.Equal(64, ((string)events[0]["request_sha256"]!).Length);
        var started = rig.Records().Single(r => (string?)r["phase"] == "started");
        Assert.Equal(id, (string)started["approval_id"]!);
        Assert.Equal(id, (string)rig.Records().Last()["approval_id"]!);
    }

    [Fact]
    public void AnApprovalIsSingleUse()
    {
        var rig = NewRig();
        var id = (string)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["approval_id"]!;
        Approve(rig, id);
        Assert.True((bool)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["ok"]!);

        // The same request again (the VM is back, say) is held afresh, with a new id.
        var again = Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)));
        Assert.Equal(11, (int)again["code"]!);
        Assert.NotEqual(id, (string)again["approval_id"]!);
    }

    [Fact]
    public void ARetryOfADifferentRequestOrByADifferentCallerOrAfterExpiryOrADenyIsRefused()
    {
        var rig = NewRig();
        var id = (string)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["approval_id"]!;
        Approve(rig, id);

        // A different request: the confirmation name differs. It is held, not run.
        var different = Parse(rig.Server.Handle(Agent(), Delete(rig.Vm, "other")));
        Assert.Equal(11, (int)different["code"]!);
        Assert.NotEqual(id, (string)different["approval_id"]!);
        Assert.Single(rig.Backend.ListVms());

        // A different caller (also in the config, same grant) with the same request needs its own approval.
        var other = Parse(rig.Server.Handle(Agent(OtherAgentSid, "DOM\\other"), Delete(rig.Vm)));
        Assert.Equal(11, (int)other["code"]!);
        Assert.NotEqual(id, (string)other["approval_id"]!);
        Assert.Single(rig.Backend.ListVms());

        // Expiry: the approved entry lapses unused.
        _now += TimeSpan.FromMinutes(6);
        var expired = Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)));
        Assert.Equal(11, (int)expired["code"]!);
        Assert.NotEqual(id, (string)expired["approval_id"]!);
        Assert.Single(rig.Backend.ListVms());
        Assert.Contains(rig.Approvals(), r => (string?)r["event"] == "expired" && (string?)r["approval_id"] == id);
    }

    [Fact]
    public void ADenialRefusesTheIdenticalRequestAndIsAudited()
    {
        var rig = NewRig();
        var id = (string)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["approval_id"]!;
        Assert.True((bool)Parse(Approve(rig, id, "deny"))["ok"]!);

        var retry = Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)));
        Assert.Equal((int)ErrorCode.PolicyDenied, (int)retry["code"]!);
        Assert.Contains("denied", (string)retry["error"]!);
        Assert.Single(rig.Backend.ListVms());
        var denied = rig.Approvals().Single(r => (string?)r["event"] == "denied");
        Assert.Equal("DOM\\boss", (string)denied["approver"]!);
        Assert.Equal("S-1-5-21-1-2-3-9001", (string)denied["approver_sid"]!);
    }

    [Fact]
    public void ACallerIsCappedOnHeldRequests()
    {
        var backend = new InMemoryBackend([]);
        var vms = Enumerable.Range(0, 3).Select(i => backend.CreateVm(new CreateVmRequest("vm" + i)).Id).ToList();
        var path = Path.Combine(_dir, "cap.jsonl");
        using var log = new AuditLog(path);
        var config = BrokerConfig.Parse($$"""{"approval_max_pending":2,"callers":[{"sid":"{{AgentSid}}","tiers":["read","destructive"],"approval":["destructive"]}]}""");
        var server = new BrokerServer("unused", backend, config, auditLog: log);
        var caller = new BrokerServer.Caller("DOM\\agent", [AgentSid], Policy.Parse("read,destructive", null));
        Assert.Equal(11, (int)Parse(server.Handle(caller, Delete(vms[0], "vm0")))["code"]!);
        Assert.Equal(11, (int)Parse(server.Handle(caller, Delete(vms[1], "vm1")))["code"]!);
        var third = Parse(server.Handle(caller, Delete(vms[2], "vm2")));
        Assert.Equal((int)ErrorCode.PolicyDenied, (int)third["code"]!);
        Assert.Contains("2 approvals", (string)third["error"]!);
    }

    [Fact]
    public void TheCallersOwnPolicyIsCheckedBeforeAnyApprovalIsOffered()
    {
        var rig = NewRig(tiers: "\"read\"");
        var reply = Parse(rig.Server.Handle(
            new BrokerServer.Caller("DOM\\agent", [AgentSid], Policy.Parse("read", null)), Delete(rig.Vm)));
        Assert.Equal((int)ErrorCode.PolicyDenied, (int)reply["code"]!);
        Assert.Null(reply["approval_id"]);
        Assert.Empty(rig.Approvals());
    }

    [Fact]
    public void ProvisionOperationsCanBeChosenOneByOne()
    {
        var rig = NewRig(approval: "\"create_vm\"");
        var created = Parse(rig.Server.Handle(Agent(), """{"op":"create_vm","request":{"name":"fresh"}}"""));
        Assert.Equal(11, (int)created["code"]!);
        Assert.Contains("name='fresh'", (string)created["summary"]!);
        Assert.Single(rig.Backend.ListVms());

        // Everything else is unchanged: other provision ops, operate, and delete (destructive is not listed here).
        var vswitch = Parse(rig.Server.Handle(Agent(), """{"op":"create_vswitch","request":{"name":"s","type":"private"}}"""));
        Assert.NotEqual(11, (int)(vswitch["code"] ?? 0));
        Assert.True((bool)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["ok"]!);

        Approve(rig, (string)created["approval_id"]!);
        Assert.True((bool)Parse(rig.Server.Handle(Agent(), """{"op":"create_vm","request":{"name":"fresh"}}"""))["ok"]!);
        Assert.Contains(rig.Backend.ListVms(), v => v.Name == "fresh");
    }

    [Fact]
    public void TheSummaryEscapesNamesAndLeavesOutSecrets()
    {
        var rig = NewRig(vmName: "evil\nname‮");
        var reply = Parse(rig.Server.Handle(Agent(), Delete(rig.Vm, "evil\nname‮")));
        var summary = (string)reply["summary"]!;
        Assert.DoesNotContain('\n', summary);
        Assert.DoesNotContain('‮', summary);
        Assert.Contains("\\u000A", summary);

        var text = ApprovalSummary.Build("create_vm", (JsonObject)JsonNode.Parse("""{"op":"create_vm","password":"hunter2","request":{"name":"x","admin_token":"t0k"}}""")!, null);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("t0k", text);
        Assert.Contains("name='x'", text);
    }

    // ---- Fail closed on the audit file --------------------------------------------------------------------------------------

    [Fact]
    public void AnUnhealthyAuditFileRefusesAnApprovalRequestAndADecisionEvenWhileAppendsWork()
    {
        var rig = NewRig();
        var id = (string)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["approval_id"]!;
        rig.Log.Unhealthy = true;

        var again = Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)));
        Assert.Equal((int)ErrorCode.BackendFailure, (int)again["code"]!);
        Assert.Equal((int)ErrorCode.BackendFailure, (int)Parse(Approve(rig, id))["code"]!);
        Assert.Single(rig.Backend.ListVms());

        rig.Log.Unhealthy = false;
        Assert.Equal("ok", Parse(Approve(rig, id))["ok"]!.GetValue<bool>() ? "ok" : "no");
    }

    [Fact]
    public void WhenTheAuditFileCannotBeWrittenARequestThatNeedsApprovalIsRefusedAndNothingIsHeld()
    {
        var rig = NewRig();
        rig.Log.Down = true;
        var reply = Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)));
        Assert.Equal((int)ErrorCode.BackendFailure, (int)reply["code"]!);
        Assert.Contains("audit", (string)reply["error"]!);
        Assert.Single(rig.Backend.ListVms());

        rig.Log.Down = false;
        // Nothing was held while the log was down: the next request is a fresh one.
        Assert.Equal(11, (int)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["code"]!);
        Assert.Single(rig.Approvals());
    }

    [Fact]
    public void WhenTheAuditFileCannotBeWrittenAnApprovalDoesNotHappen()
    {
        var rig = NewRig();
        var id = (string)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["approval_id"]!;
        rig.Log.Down = true;
        var failed = Parse(Approve(rig, id));
        Assert.Equal((int)ErrorCode.BackendFailure, (int)failed["code"]!);
        rig.Log.Down = false;
        // Still pending: the retry is held, not run.
        Assert.Equal(11, (int)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["code"]!);

        Approve(rig, id);
        rig.Log.Down = true;
        // Approved, but the use cannot be recorded, so the operation does not run.
        Assert.Equal((int)ErrorCode.BackendFailure, (int)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["code"]!);
        Assert.Single(rig.Backend.ListVms());
        rig.Log.Down = false;
        Assert.True((bool)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["ok"]!);
    }

    // ---- The operator's side -------------------------------------------------------------------------------------------------

    [Fact]
    public void OnlyAnAdministratorOrTheServiceAccountMayUseTheAdminOperations()
    {
        var rig = NewRig();
        var id = (string)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["approval_id"]!;
        var approve = $$"""{"op":"approve","id":"{{id}}"}""";

        // The agent itself, a plain user, a user whose Administrators group is not enabled (not in EnabledSids): all refused.
        foreach (var who in new[] { Operator("DOM\\agent", AgentSid, "S-1-5-32-545"), Operator("DOM\\user"), Operator("DOM\\filtered", "S-1-5-21-1-2-3-9002") })
        {
            Assert.Equal((int)ErrorCode.PolicyDenied, (int)Parse(rig.Server.HandleAdmin(who, approve))["code"]!);
            Assert.Equal((int)ErrorCode.PolicyDenied, (int)Parse(rig.Server.HandleAdmin(who, """{"op":"pending"}"""))["code"]!);
        }

        Assert.Equal(11, (int)Parse(rig.Server.Handle(Agent(), Delete(rig.Vm)))["code"]!);

        var admin = Parse(rig.Server.HandleAdmin(Operator(groups: AdminsSid), approve));
        Assert.True((bool)admin["ok"]!);
        var service = Parse(rig.Server.HandleAdmin(Operator("DOM\\svc", MySid), """{"op":"pending"}"""));
        Assert.True((bool)service["ok"]!);
    }

    [Fact]
    public void PendingListsWhatIsWaitingWithWhoAskedAndWhatWouldRun()
    {
        var rig = NewRig();
        rig.Server.Handle(Agent(), Delete(rig.Vm));
        var list = Parse(rig.Server.HandleAdmin(Operator(groups: AdminsSid), """{"op":"pending"}"""))["result"]!.AsArray();
        var row = Assert.Single(list)!;
        Assert.Equal("DOM\\agent", (string)row["caller"]!);
        Assert.Equal(AgentSid, (string)row["sid"]!);
        Assert.Equal("pending", (string)row["state"]!);
        Assert.Equal(300, (int)row["seconds_left"]!);
        Assert.Contains("delete_vm", (string)row["summary"]!);

        var unknown = Parse(Approve(rig, "NOPE-NOPE"));
        Assert.Equal((int)ErrorCode.NotFound, (int)unknown["code"]!);
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)Parse(rig.Server.HandleAdmin(Operator(groups: AdminsSid), """{"op":"approve"}"""))["code"]!);
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)Parse(rig.Server.HandleAdmin(Operator(groups: AdminsSid), """{"op":"delete_vm"}"""))["code"]!);
    }

    [Fact]
    public void TheAdminPipeAccessListHoldsOnlyTheNetworkDenyTheServiceAndAdministrators()
    {
        var security = BrokerServer.BuildAdminSecurity();
        // Read the descriptor back through its SDDL form, as the kernel would see it.
        var copy = new PipeSecurity();
        copy.SetSecurityDescriptorSddlForm(security.GetSecurityDescriptorSddlForm(AccessControlSections.Access), AccessControlSections.Access);
        var rules = copy.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();

        Assert.Equal(3, rules.Count);
        var deny = Assert.Single(rules, r => r.AccessControlType == AccessControlType.Deny);
        Assert.Equal("S-1-5-2", deny.IdentityReference.Value);
        Assert.Equal(AccessControlType.Deny, rules[0].AccessControlType);

        var service = Assert.Single(rules, r => r.IdentityReference.Value == MySid);
        Assert.Equal(PipeAccessRights.FullControl, service.PipeAccessRights);
        var admins = Assert.Single(rules, r => r.IdentityReference.Value == AdminsSid);
        Assert.Equal(AccessControlType.Allow, admins.AccessControlType);
        Assert.Equal(PipeAccessRights.ReadWrite, admins.PipeAccessRights & ~PipeAccessRights.Synchronize);

        // Nobody else: not Everyone, Users, Authenticated Users, Interactive, and not a caller from the broker's config.
        var allowed = rules.Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => r.IdentityReference.Value).ToHashSet();
        Assert.Equal(new HashSet<string> { MySid, AdminsSid }, allowed);
        Assert.DoesNotContain(AgentSid, allowed);
        var callerPipe = BrokerServer.BuildSecurity([AgentSid]).GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().Select(r => r.IdentityReference.Value);
        Assert.DoesNotContain(AdminsSid, callerPipe);
    }

    // ---- End to end over real pipes ------------------------------------------------------------------------------------------
    // The test process is one identity, which is the service account and so may open both pipes. What the two-identity split
    // gives is tested above (the store, the operator check, the descriptors); this checks the wiring over the pipes themselves.

    [Fact]
    public async Task ApprovalWorksEndToEndOverTheTwoPipes()
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("scratch")).Id;
        var pipe = "hw-appr-" + Guid.NewGuid().ToString("N");
        using var log = new AuditLog(Path.Combine(_dir, "e2e.jsonl"));
        var config = BrokerConfig.Parse($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","destructive"],"approval":["destructive"]}]}""");
        var server = new BrokerServer(pipe, backend, config, auditLog: log);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            using var agent = BrokerClient.Connect(pipe);
            var held = Assert.ThrowsAny<HyperWardException>(() => agent.Call("delete_vm", vm, name: "scratch"));
            Assert.Equal(ErrorCode.ApprovalRequired, held.Code);
            Assert.Single(backend.ListVms());

            using var operatorClient = BrokerClient.Connect(pipe + BrokerServer.AdminPipeSuffix);
            var pending = operatorClient.Send(new JsonObject { ["op"] = "pending" })!.AsArray();
            var id = (string)Assert.Single(pending)!["id"]!;
            Assert.Contains(id, held.Message);

            operatorClient.Send(new JsonObject { ["op"] = "approve", ["id"] = id });
            agent.Call("delete_vm", vm, name: "scratch");
            Assert.Empty(backend.ListVms());

            // The agent's pipe does not understand the operator's operations.
            Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => agent.Send(new JsonObject { ["op"] = "approve", ["id"] = id })).Code);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAny(running, Task.Delay(2000));
        }
    }

    [Fact]
    public async Task WithoutApprovalConfiguredThereIsNoAdminPipe()
    {
        var pipe = "hw-appr-" + Guid.NewGuid().ToString("N");
        var config = BrokerConfig.Parse($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read"]}]}""");
        var server = new BrokerServer(pipe, new InMemoryBackend([]), config);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            using (BrokerClient.Connect(pipe))
            {
            }

            Assert.ThrowsAny<Exception>(() => BrokerClient.Connect(pipe + BrokerServer.AdminPipeSuffix, 300));
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAny(running, Task.Delay(2000));
        }
    }
}
