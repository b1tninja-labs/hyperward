using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The operations the management GUI needs (docs/gui-design.md, section 5): richer whoami, capabilities and audit_tail.</summary>
public sealed class BrokerGuiOpsTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private const string OtherSid = "S-1-5-21-111-222-333-4242";
    private static readonly Policy Everything = Policy.Parse("read,operate,provision,destructive", null);

    private readonly string _dir = TestTemp.NewPath("hw-gui");

    public BrokerGuiOpsTests() => Directory.CreateDirectory(_dir);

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

    private static BrokerServer.Caller Me(Policy? policy = null, int matched = 1) => new("DOM\\me", [MySid, "S-1-5-32-545"], policy ?? Everything, matched);

    private static BrokerServer.Caller Other(Policy? policy = null) => new("DOM\\other", [OtherSid], policy ?? Everything);

    private static BrokerServer Server(AuditLog? log, BrokerConfig? config = null, IVhdInspector? inspector = null, InMemoryBackend? backend = null) =>
        new("unused", backend ?? new InMemoryBackend([]), config ?? new BrokerConfig([]), auditLog: log, vhdInspector: inspector);

    private static JsonNode Ok(string reply)
    {
        var node = JsonNode.Parse(reply)!;
        Assert.True((bool)node["ok"]!, reply);
        return node["result"]!;
    }

    private static ErrorCode Code(string reply)
    {
        var node = JsonNode.Parse(reply)!;
        Assert.False((bool)node["ok"]!, reply);
        return (ErrorCode)(int)node["code"]!;
    }

    private sealed class StubInspector : IVhdInspector
    {
        public VhdInfo Inspect(string canonicalPath) => throw new VhdFormatException("stub");
    }

    // ---- whoami ----------------------------------------------------------------------------------------

    [Fact]
    public void WhoamiReturnsTheCallersWholePolicy()
    {
        var vm = Guid.NewGuid();
        var sw = Guid.NewGuid();
        var policy = Policy.Parse(
            "read,provision", vm.ToString(), "memory_mb=4096,processors=2,vms=5,disk_gb=64", @"C:\HwRoot;D:\Other", $"private,{sw}", "1");
        using var log = new AuditLog(LogPath);
        var server = Server(log, inspector: new StubInspector());

        var who = Ok(server.Handle(Me(policy, matched: 3), """{"op":"whoami"}"""));

        Assert.Equal("DOM\\me", (string)who["caller"]!);
        Assert.NotNull(who["server"]);
        Assert.Equal(["provision", "read"], who["tiers"]!.AsArray().Select(t => (string)t!).Order());
        Assert.Equal(vm.ToString(), (string)who["vms"]!.AsArray()[0]!);
        Assert.Equal(3, (int)who["matched"]!);
        Assert.Equal(4096, (long)who["limits"]!["memory_mb"]!);
        Assert.Equal(2, (int)who["limits"]!["processors"]!);
        Assert.Equal(5, (int)who["limits"]!["vms"]!);
        Assert.Equal(64, (long)who["limits"]!["disk_gb"]!);
        Assert.True((bool)who["limits"]!["fixed_disks"]!);
        Assert.Equal(policy.Paths.Roots, who["paths"]!.AsArray().Select(p => (string)p!));
        Assert.Equal(["private"], who["switches"]!["types"]!.AsArray().Select(t => (string)t!));
        Assert.Equal([sw.ToString()], who["switches"]!["ids"]!.AsArray().Select(t => (string)t!));
        Assert.True((bool)who["trust_existing_disks"]!);
        Assert.True((bool)who["vhd_inspector"]!);
        Assert.Equal(BrokerServer.BrokerVersion, (string)who["broker_version"]!);
        Assert.Equal(OpCatalog.ProtocolVersion, (int)who["protocol_version"]!);
    }

    [Fact]
    public void WhoamiDefaultsReportTheBuiltInLimitsNoPathsAndNoInspector()
    {
        var server = Server(null);
        var who = Ok(server.Handle(Me(Policy.ReadOnly), """{"op":"whoami"}"""));

        Assert.Null(who["vms"]);
        Assert.Equal(1, (int)who["matched"]!);
        Assert.Equal(8192, (long)who["limits"]!["memory_mb"]!);
        Assert.False((bool)who["limits"]!["fixed_disks"]!);
        Assert.Empty(who["paths"]!.AsArray());
        Assert.Equal(["private"], who["switches"]!["types"]!.AsArray().Select(t => (string)t!));
        Assert.False((bool)who["trust_existing_disks"]!);
        Assert.False((bool)who["vhd_inspector"]!);
    }

    [Fact]
    public void WhoamiReportsTheExportRootsAndTheOpsThatWaitForApproval()
    {
        var export = @"C:\HwExport";
        var policy = new Policy([Tier.Read, Tier.Operate], exportPaths: new PathPolicy([export], PathPolicy.ExportSetting));
        var config = new BrokerConfig([(MySid, policy)])
        {
            ApprovalEntries = [(MySid, new HashSet<string> { "delete_vm", "vm_power" }), (OtherSid, new HashSet<string> { "create_vm" })],
        };
        using var log = new AuditLog(LogPath);
        var server = Server(log, config);

        var who = Ok(server.Handle(Me(policy), """{"op":"whoami"}"""));

        Assert.Equal(policy.ExportPaths.Roots, who["export_paths"]!.AsArray().Select(p => (string)p!));
        Assert.Equal(["delete_vm", "vm_power"], who["approval_ops"]!.AsArray().Select(o => (string)o!));
    }

    [Fact]
    public void WhoamiListsNoApprovalOpsWhenTheConfigHoldsNone()
    {
        var who = Ok(Server(null).Handle(Me(Policy.ReadOnly), """{"op":"whoami"}"""));
        Assert.Empty(who["approval_ops"]!.AsArray());
        Assert.Empty(who["export_paths"]!.AsArray());
    }

    [Fact]
    public void WhoamiAndCapabilitiesNeedNoTier()
    {
        var server = Server(null);
        var nothing = new Policy([]);
        Assert.NotNull(Ok(server.Handle(Me(nothing), """{"op":"whoami"}""")));
        Assert.NotNull(Ok(server.Handle(Me(nothing), """{"op":"capabilities"}""")));
        Assert.Equal(ErrorCode.PolicyDenied, Code(server.Handle(Me(nothing), """{"op":"audit_tail"}""")));
    }

    [Fact]
    public void WhoamiRevealsNothingOfOtherCallersTheConfigFileOrTheInspectorPath()
    {
        var config = new BrokerConfig(
            [(MySid, Everything), (OtherSid, Policy.Parse("destructive", null, null, @"C:\OthersSecretRoot"))],
            vhdkitCli: @"C:\SecretTools\vhdkit-cli.exe") { AuditFile = @"C:\SecretLogs\audit.jsonl" };
        var server = Server(null, config, inspector: new StubInspector());

        var text = server.Handle(Me(), """{"op":"whoami"}""");

        Assert.DoesNotContain(OtherSid, text, StringComparison.Ordinal);
        Assert.DoesNotContain("OthersSecretRoot", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretTools", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretLogs", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DOM\\other", text, StringComparison.Ordinal);
        Assert.DoesNotContain(MySid, text, StringComparison.Ordinal);
    }

    // ---- capabilities and the table --------------------------------------------------------------------

    [Fact]
    public void CapabilitiesListsEveryOpWithTierNamesVmAndStatus()
    {
        var server = Server(null);
        var reply = Ok(server.Handle(Me(), """{"op":"capabilities"}"""));

        Assert.Equal(OpCatalog.ProtocolVersion, (int)reply["protocol_version"]!);
        var ops = reply["ops"]!.AsArray().ToDictionary(o => (string)o!["op"]!, o => o!);
        Assert.Equal(OpCatalog.All.Select(o => o.Op).Order(), ops.Keys.Order());

        Assert.Equal("read", (string)ops["list_vms"]["tier"]!);
        Assert.Equal("operate", (string)ops["vm_power"]["tier"]!);
        Assert.True((bool)ops["vm_power"]["names_vm"]!);
        Assert.Equal("provision", (string)ops["create_vm"]["tier"]!);
        Assert.False((bool)ops["create_vm"]["names_vm"]!);
        Assert.Equal("destructive", (string)ops["delete_vswitch"]["tier"]!);
        Assert.Equal("guest-exec", (string)ops["guest_open"]["tier"]!);
        Assert.Null(ops["whoami"]["tier"]);
        Assert.Equal("read", (string)ops["audit_tail"]["tier"]!);
    }

    [Fact]
    public void TheStatusTableSaysWhatThePlanSaysIsVerifiedWrittenAndNotImplemented()
    {
        string[] Names(OpStatus s) => [.. OpCatalog.All.Where(o => o.Status == s).Select(o => o.Op).Order()];

        // docs/phase0.md and docs/real-host-verification.md: these are the operations not (or not in every part) run on a real
        // host. Everything else is verified.
        Assert.Equal(
            ["audit_tail", "capabilities", "click_mouse", "create_vswitch", "delete_vswitch", "get_host_settings", "get_screen_size",
             "list_vswitches", "modify_vm", "move_mouse", "press_ctrl_alt_del", "press_keys", "scroll_mouse", "set_host_settings",
             "subscribe", "type_scancodes", "type_text", "whoami"],
            Names(OpStatus.Written));

        // No operation refuses as a whole any more (import_vm is implemented). The sub-features that refuse are on the ops below.
        Assert.Empty(Names(OpStatus.NotImplemented));
        Assert.Equal(["read_only"], OpCatalog.Find("attach_vm_disk")!.Unimplemented);
        Assert.Empty(OpCatalog.Find("create_vhd")!.Unimplemented);
        Assert.Contains("secure_boot_template", OpCatalog.Find("modify_vm")!.Unimplemented);
        Assert.Empty(OpCatalog.Find("create_vswitch")!.Unimplemented);
    }

    [Fact]
    public void TheTableHasNoDuplicatesAndKnownOpsOnly()
    {
        Assert.Equal(OpCatalog.All.Count, OpCatalog.All.Select(o => o.Op).Distinct(StringComparer.Ordinal).Count());
        Assert.Null(OpCatalog.Find("no_such_op"));
        Assert.Equal(ErrorCode.InvalidArgument, Code(Server(null).Handle(Me(), """{"op":"no_such_op"}""")));
    }

    [Fact]
    public void TheCatalogAndTheBrokersKnownOpsAreTheSameSet()
    {
        Assert.True(HyperWard.Broker.BrokerServer.KnownOps.SetEquals(OpCatalog.All.Select(o => o.Op)));
    }

    private static string BrokerSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "HyperWard.Broker", "BrokerServer.cs");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }
        }

        throw new FileNotFoundException("BrokerServer.cs was not found above the test assembly.");
    }

    [Fact]
    public void EveryCaseInTheBrokersSwitchIsInTheTableAndEveryTableOpHasACase()
    {
        // The table cannot rot: a case added to BrokerServer.Handle without a table row fails here (and is unreachable anyway,
        // since the broker refuses an op the table lacks), and a row without a case fails here too.
        var source = BrokerSource();
        var start = source.IndexOf("switch (op)", StringComparison.Ordinal);
        var end = source.IndexOf("default:", start, StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var cases = Regex.Matches(source[start..end], "case \"([a-z_]+)\":").Select(m => m.Groups[1].Value).Order().ToArray();

        Assert.Equal(OpCatalog.All.Select(o => o.Op).Order(), cases);
    }

    [Fact]
    public void NoTableOpIsUnknownToTheBroker()
    {
        var server = Server(null);
        foreach (var op in OpCatalog.All)
        {
            var reply = JsonNode.Parse(server.Handle(Me(), $$"""{"op":"{{op.Op}}"}"""))!;
            if (!(bool)reply["ok"]!)
            {
                Assert.DoesNotContain("Unknown op", (string)reply["error"]!, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void EveryOpsTierInTheTableIsTheTierTheBrokerRefusesWithout()
    {
        var vm = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString();
        var all = new[] { Tier.Read, Tier.Operate, Tier.Provision, Tier.GuestExec, Tier.Destructive };
        var server = Server(null);

        // guest_start and guest_write look the session up before they check the tier (the check is on the session's VM), so with no
        // open session they answer NOT_FOUND; BrokerGuestTests covers their tier on a real session.
        foreach (var op in OpCatalog.All.Where(o => o.Tier is not null && o.Op is not ("guest_start" or "guest_write")))
        {
            var without = new Policy(all.Where(t => t != op.Tier));
            var request = $$$"""
                {"op":"{{{op.Op}}}","vm":"{{{vm}}}","checkpoint":"{{{other}}}","switch":"{{{other}}}","nic":"n","disk":"d","name":"x","action":"start",
                 "session":1,"channel":1,"request":{"name":"x","argv":["a"]}}
                """;
            var reply = JsonNode.Parse(server.Handle(Me(without), request))!;
            Assert.False((bool)reply["ok"]!, op.Op);
            Assert.True((int)ErrorCode.PolicyDenied == (int)reply["code"]!, op.Op + ": " + reply.ToJsonString());
            Assert.Contains(TierNames.ToName(op.Tier!.Value), (string)reply["error"]!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OpsWithNoTierInTheTableAreNeverRefusedForTier()
    {
        var server = Server(null);
        foreach (var op in OpCatalog.All.Where(o => o.Tier is null))
        {
            var reply = JsonNode.Parse(server.Handle(Me(new Policy([])), $$"""{"op":"{{op.Op}}","session":1,"channel":1}"""))!;
            if (!(bool)reply["ok"]!)
            {
                Assert.NotEqual((int)ErrorCode.PolicyDenied, (int)reply["code"]!);
            }
        }
    }

    [Fact]
    public void AnOpThatNamesNoVmAboveReadIsRefusedUnderAVmScope()
    {
        // names_vm is what lets a GUI hide an op from a scoped caller. Check the table against the broker for the provision ops.
        var scoped = Policy.Parse("read,provision,destructive", Guid.NewGuid().ToString());
        var server = Server(null);
        foreach (var op in OpCatalog.All.Where(o => o.Tier is Tier.Provision or Tier.Destructive && !o.NamesVm))
        {
            var reply = JsonNode.Parse(server.Handle(Me(scoped), $$$"""{"op":"{{{op.Op}}}","switch":"{{{Guid.NewGuid()}}}","request":{"name":"x"}}"""))!;
            Assert.False((bool)reply["ok"]!, op.Op);
            Assert.Equal((int)ErrorCode.PolicyDenied, (int)reply["code"]!);
            Assert.Contains("limited to specific VMs", (string)reply["error"]!, StringComparison.Ordinal);
        }
    }

    // ---- audit_tail ------------------------------------------------------------------------------------

    private static long[] Seqs(JsonNode result) => [.. result["records"]!.AsArray().Select(r => (long)r!["seq"]!)];

    private static void Fill(BrokerServer server, BrokerServer.Caller caller, int count)
    {
        for (var i = 0; i < count; i++)
        {
            server.Handle(caller, """{"op":"list_vms"}""");
        }
    }

    [Fact]
    public void AuditTailReturnsTheCallersOwnRecordsNewestFirstWithOnlyWhitelistedFields()
    {
        using var log = new AuditLog(LogPath);
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("v")).Id;
        var server = Server(log, backend: backend);
        server.Handle(Me(), """{"op":"list_vms"}""");
        server.Handle(Me(), $$"""{"op":"vm_power","vm":"{{vm}}","action":"start"}""");

        var tail = Ok(server.Handle(Me(), """{"op":"audit_tail"}"""));

        Assert.True((bool)tail["enabled"]!);
        var seqs = Seqs(tail);
        Assert.Equal(seqs.OrderByDescending(s => s), seqs);
        Assert.Equal(3, seqs.Length);
        var records = tail["records"]!.AsArray();
        Assert.Equal(["vm_power", "vm_power", "list_vms"], records.Select(r => (string)r!["op"]!));
        Assert.Equal("outcome", (string)records[0]!["phase"]!);
        Assert.Equal(vm.ToString(), (string)records[1]!["ids"]!["vm"]!);
        Assert.Null(tail["next_before"]);
        Assert.Equal(0, (int)tail["corrupt_lines"]!);
        Assert.All(records, r =>
        {
            Assert.Null(r!["caller"]);
            Assert.Null(r["sid"]);
            Assert.All(r.AsObject().Select(kv => kv.Key), key => Assert.Contains(key, new[] { "ts", "seq", "phase", "rid", "op", "ids", "code", "outcome", "result_id" }));
        });
        Assert.DoesNotContain(MySid, tail.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AuditTailNeverShowsAnotherCallersRecordsOrTheBrokersOwn()
    {
        using var log = new AuditLog(LogPath);
        var server = Server(log);
        Assert.True(log.TryAppend(new JsonObject { ["phase"] = "start", ["op"] = "broker_start", ["caller"] = "svc", ["config"] = @"C:\secret\broker.json" }, out _));
        Assert.True(log.TryAppend(new JsonObject { ["phase"] = "warning", ["op"] = "broker_start", ["message"] = "WARNING something" }, out _));
        Fill(server, Me(), 2);
        Fill(server, Other(), 3);
        server.Handle(Other(), """{"op":"create_vm","request":{"name":"theirs"}}""");

        var mine = Ok(server.Handle(Me(), """{"op":"audit_tail","limit":200}"""));
        var theirs = Ok(server.Handle(Other(), """{"op":"audit_tail","limit":200}"""));

        // Mine: two list_vms. Theirs: three list_vms, then create_vm's started and outcome. The start and warning lines are nobody's.
        Assert.Equal(2, mine["records"]!.AsArray().Count);
        Assert.Equal(5, theirs["records"]!.AsArray().Count);
        var text = mine.ToJsonString() + theirs.ToJsonString();
        Assert.DoesNotContain("broker_start", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("WARNING", text, StringComparison.Ordinal);
        Assert.Empty(Seqs(mine).Intersect(Seqs(theirs)));
    }

    [Fact]
    public void AuditTailPagesWithLimitAndBeforeWithoutGapsOrRepeats()
    {
        using var log = new AuditLog(LogPath);
        var server = Server(log);
        Fill(server, Me(), 7);
        Fill(server, Other(), 4);
        Fill(server, Me(), 6);

        var seen = new List<long>();
        long? before = null;
        var pages = 0;
        do
        {
            var request = before is null ? """{"op":"audit_tail","limit":5}""" : $$"""{"op":"audit_tail","limit":5,"before":{{before}}}""";
            var page = Ok(server.Handle(Me(), request));
            seen.AddRange(Seqs(page));
            before = (long?)page["next_before"];
            pages++;
            Assert.True(pages < 20);
        }
        while (before is not null);

        // Each audit_tail call writes its own outcome record, but only after it answers and with a higher seq than the cursor,
        // so the pages see exactly the 13 records that were there: no gap, no repeat.
        Assert.Equal(13, seen.Count);
        Assert.Equal(seen.Distinct().Count(), seen.Count);
        Assert.Equal(seen.OrderByDescending(x => x), seen);
        Assert.Equal(3, pages);
    }

    [Fact]
    public void AuditTailBeforeIsExclusiveAndLimitIsBounded()
    {
        using var log = new AuditLog(LogPath);
        var server = Server(log);
        Fill(server, Me(), 10);

        var all = Seqs(Ok(server.Handle(Me(), """{"op":"audit_tail","limit":200}""")));
        Assert.Equal(10, all.Length);
        var older = Seqs(Ok(server.Handle(Me(), $$"""{"op":"audit_tail","limit":200,"before":{{all[3]}}}""")));
        Assert.Equal(all.Skip(4), older);

        var clamped = Ok(server.Handle(Me(), """{"op":"audit_tail","limit":100000}"""));
        Assert.True(clamped["records"]!.AsArray().Count <= BrokerServer.MaxAuditTail);
        Assert.Single(Seqs(Ok(server.Handle(Me(), """{"op":"audit_tail","limit":1}"""))));
    }

    [Theory]
    [InlineData("""{"op":"audit_tail","limit":0}""")]
    [InlineData("""{"op":"audit_tail","limit":-3}""")]
    [InlineData("""{"op":"audit_tail","limit":"ten"}""")]
    [InlineData("""{"op":"audit_tail","before":0}""")]
    [InlineData("""{"op":"audit_tail","before":"x"}""")]
    public void AuditTailRefusesAMalformedLimitOrCursor(string request)
    {
        using var log = new AuditLog(LogPath);
        Assert.Equal(ErrorCode.InvalidArgument, Code(Server(log).Handle(Me(), request)));
    }

    [Fact]
    public void AuditTailDefaultsToFiftyRecords()
    {
        using var log = new AuditLog(LogPath);
        var server = Server(log);
        Fill(server, Me(), 80);
        var tail = Ok(server.Handle(Me(), """{"op":"audit_tail"}"""));
        Assert.Equal(BrokerServer.DefaultAuditTail, tail["records"]!.AsArray().Count);
        Assert.NotNull(tail["next_before"]);
    }

    [Fact]
    public void AuditTailIgnoresCorruptLinesCountsThemAndSkipsATornLastLine()
    {
        using var log = new AuditLog(LogPath);
        var server = Server(log);
        Fill(server, Me(), 2);
        log.Dispose();
        // A garbage line, a line that is JSON but not an object, and a torn last line with no newline (an append in progress).
        File.AppendAllText(LogPath, "this is not json\n[1,2,3]\n{\"phase\":\"outcome\",\"sid\":\"" + MySid + "\",\"op\":\"lis");
        using var reopened = new AuditLog(LogPath);
        var server2 = Server(reopened);

        var tail = Ok(server2.Handle(Me(), """{"op":"audit_tail"}"""));

        Assert.Equal(2, tail["records"]!.AsArray().Count);
        // The torn line is not counted; the two whole bad lines are.
        Assert.Equal(2, (int)tail["corrupt_lines"]!);
    }

    [Fact]
    public void AReaderCanReadWhileTheBrokerHoldsTheFileAndANewRecordIsNotGluedToATornLine()
    {
        using var log = new AuditLog(LogPath);
        var server = Server(log);
        Fill(server, Me(), 1);
        log.Dispose();
        File.AppendAllText(LogPath, "{\"phase\":\"outcome\",\"sid\":\"x");

        using var again = new AuditLog(LogPath);
        var server2 = Server(again);
        server2.Handle(Me(), """{"op":"list_vms"}""");
        var tail = Ok(server2.Handle(Me(), """{"op":"audit_tail","limit":200}"""));

        // The new record starts on its own line, so both of mine are readable and the torn line is the only bad one.
        Assert.Equal(2, tail["records"]!.AsArray().Count);
        Assert.Equal(1, (int)tail["corrupt_lines"]!);
    }

    [Fact]
    public void TheSequenceContinuesAcrossARestartSoItCanPageAcrossRuns()
    {
        using (var first = new AuditLog(LogPath))
        {
            Fill(Server(first), Me(), 3);
        }

        using var second = new AuditLog(LogPath);
        var server = Server(second);
        Fill(server, Me(), 2);
        var seqs = Seqs(Ok(server.Handle(Me(), """{"op":"audit_tail","limit":200}""")));

        Assert.Equal(5, seqs.Length);
        Assert.Equal(seqs.OrderByDescending(s => s), seqs);
        Assert.Equal(5, seqs.Distinct().Count());
    }

    [Fact]
    public void AuditTailReadsAcrossTheRotationSet()
    {
        using var log = new AuditLog(LogPath, maxBytes: 600, keep: 3);
        var server = Server(log);
        Fill(server, Me(), 25);

        Assert.True(File.Exists(LogPath + ".1"));
        var tail = Ok(server.Handle(Me(), """{"op":"audit_tail","limit":200}"""));
        var seqs = Seqs(tail);

        // Whatever the rotation dropped is gone, but what is left comes back newest first with no gap between the files.
        Assert.True(seqs.Length > 5);
        Assert.Equal(seqs.OrderByDescending(s => s), seqs);
        Assert.Equal(seqs.Max() - seqs.Length + 1, seqs.Min());
    }

    [Fact]
    public void AuditTailWithNoAuditFileSaysSoAndNeedsTheReadTier()
    {
        var server = Server(null);
        var tail = Ok(server.Handle(Me(), """{"op":"audit_tail"}"""));
        Assert.False((bool)tail["enabled"]!);
        Assert.Empty(tail["records"]!.AsArray());

        using var log = new AuditLog(LogPath);
        Assert.Equal(ErrorCode.PolicyDenied, Code(Server(log).Handle(Me(Policy.Parse("operate", null)), """{"op":"audit_tail"}""")));
    }

    [Fact]
    public void AuditTailIsNotLimitedByAVmScope()
    {
        using var log = new AuditLog(LogPath);
        var server = Server(log);
        var scoped = Policy.Parse("read", Guid.NewGuid().ToString());
        Fill(server, Me(scoped), 1);
        Assert.Single(Ok(server.Handle(Me(scoped), """{"op":"audit_tail"}""" ))["records"]!.AsArray());
    }
}
