using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Tests added by the mutation sweep (docs/mutation-sweep.md): checks in <see cref="BrokerServer"/> that no earlier test pinned.
/// </summary>
public sealed class SweepBrokerTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private static readonly Guid Vm = Guid.Parse("00000000-0000-0000-0000-00000000000a");

    private readonly string _dir = TestTemp.NewPath("hw-sweep");

    public SweepBrokerTests() => Directory.CreateDirectory(_dir);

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

    private static BrokerServer.Caller Caller(Policy policy) => new("DOM\\agent", [MySid, "S-1-5-32-545"], policy);

    private BrokerServer Server(AuditLog? log = null, List<string>? stderr = null) =>
        new("unused", new InMemoryBackend([new VmInfo(Vm, "vm", VmState.Off, 2, 512, 1)]), new BrokerConfig([]), stderr is null ? null : l => { lock (stderr) { stderr.Add(l); } }, auditLog: log);

    private static int Code(string reply) => (int)JsonNode.Parse(reply)!["code"]!;

    private List<JsonObject> Records(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();
    }

    /// <summary>For each op that has a tier check of its own in <c>Handle</c>: a request that is malformed in the way that op parses first.</summary>
    public static TheoryData<string, string> MalformedRequests => new()
    {
        { "create_vm", """{"op":"create_vm"}""" },
        { "create_vhd", """{"op":"create_vhd"}""" },
        { "attach_vm_disk", $$"""{"op":"attach_vm_disk","vm":"{{Vm}}"}""" },
        { "detach_vm_disk", $$"""{"op":"detach_vm_disk","vm":"{{Vm}}","disk":5}""" },
        { "modify_vm", $$"""{"op":"modify_vm","vm":"{{Vm}}"}""" },
        { "set_host_settings", """{"op":"set_host_settings"}""" },
        { "delete_vm", $$"""{"op":"delete_vm","vm":"{{Vm}}","name":5}""" },
        { "export_vm", $$"""{"op":"export_vm","vm":"{{Vm}}"}""" },
        { "import_vm", """{"op":"import_vm"}""" },
        { "create_vswitch", """{"op":"create_vswitch"}""" },
        { "delete_vswitch", """{"op":"delete_vswitch"}""" },
        { "add_vm_nic", $$"""{"op":"add_vm_nic","vm":"{{Vm}}"}""" },
        { "connect_vm_nic", $$"""{"op":"connect_vm_nic","vm":"{{Vm}}","nic":"n"}""" },
        { "remove_vm_nic", $$"""{"op":"remove_vm_nic","vm":"{{Vm}}","nic":5}""" },
    };

    [Theory]
    [MemberData(nameof(MalformedRequests))]
    public void ARefusedCallerLearnsNothingAboutTheShapeOfARequest(string op, string line)
    {
        var reply = Server().Handle(Caller(Policy.ReadOnly), line);
        Assert.Equal((int)ErrorCode.PolicyDenied, Code(reply));
        Assert.NotEqual(op, string.Empty);
    }

    public static TheoryData<string> GatedOps => new()
    {
        "vm_power", "create_checkpoint", "apply_checkpoint", "delete_checkpoint", "create_vm", "create_vhd", "attach_vm_disk",
        "detach_vm_disk", "modify_vm", "set_host_settings", "delete_vm", "export_vm", "import_vm", "create_vswitch", "delete_vswitch",
        "add_vm_nic", "connect_vm_nic", "remove_vm_nic", "guest_open", "guest_start",
    };

    [Theory]
    [MemberData(nameof(GatedOps))]
    public void EveryDestructiveOrProvisionOpIsWrittenDownBeforeItRuns(string op)
    {
        var path = Path.Combine(_dir, op + ".jsonl");
        using var log = new AuditLog(path);
        Server(log).Handle(Caller(Policy.ReadOnly), $$"""{"op":"{{op}}"}""");
        var records = Records(path);
        Assert.Equal("started", (string)records[0]["phase"]!);
        Assert.Equal(op, (string)records[0]["op"]!);
        Assert.Equal("outcome", (string)records[^1]["phase"]!);
    }

    [Fact]
    public void AReadIsNotGatedAndGetsOnlyAnOutcomeRecord()
    {
        var path = Path.Combine(_dir, "read.jsonl");
        using var log = new AuditLog(path);
        Server(log).Handle(Caller(Policy.ReadOnly), """{"op":"list_vms"}""");
        Assert.Equal(["outcome"], Records(path).Select(r => (string)r["phase"]!));
    }

    private sealed class FailingLog(string path) : AuditLog(path)
    {
        public int Attempts;

        public override bool TryAppend(JsonObject record, out string? error)
        {
            Attempts++;
            error = "disk full";
            return false;
        }
    }

    [Fact]
    public void AFailedStartedRecordRefusesTheOperationBeforeTheBackendRuns()
    {
        using var log = new FailingLog(Path.Combine(_dir, "x.jsonl"));
        var backend = new InMemoryBackend([new VmInfo(Vm, "vm", VmState.Off, 2, 512, 1)]);
        var server = new BrokerServer("unused", backend, new BrokerConfig([]), auditLog: log);
        var reply = server.Handle(Caller(Policy.Parse("read,operate", null)), $$"""{"op":"vm_power","vm":"{{Vm}}","action":"start"}""");
        Assert.Equal((int)ErrorCode.BackendFailure, Code(reply));
        Assert.Equal(VmState.Off, backend.ListVms()[0].State);
        // A read still works while the log is down.
        Assert.True((bool)JsonNode.Parse(server.Handle(Caller(Policy.ReadOnly), """{"op":"list_vms"}"""))!["ok"]!);
    }

    [Fact]
    public void ARequestWithNoPolicyIsRefusedWithPolicyDenied()
    {
        var reply = Server().Handle(new BrokerServer.Caller("x", [MySid], null), """{"op":"list_vms"}""");
        Assert.Equal((int)ErrorCode.PolicyDenied, Code(reply));
    }

    [Fact]
    public void ASessionsOwnerIsTheUserSidNotAGroup()
    {
        Assert.Equal(MySid, Caller(Policy.ReadOnly).Owner);
    }

    // ---- tiers of the read and checkpoint ops ----------------------------------------------------------------------------

    [Fact]
    public void EachOpNeedsExactlyItsOwnTier()
    {
        var server = Server();
        var checkpoint = Guid.NewGuid();
        // Read-only cannot apply a checkpoint (operate), and a caller holding only operate cannot read.
        Assert.Equal((int)ErrorCode.PolicyDenied, Code(server.Handle(Caller(Policy.ReadOnly), $$"""{"op":"apply_checkpoint","vm":"{{Vm}}","checkpoint":"{{checkpoint}}"}""")));
        var operateOnly = Policy.Parse("operate", null);
        Assert.Equal((int)ErrorCode.PolicyDenied, Code(server.Handle(Caller(operateOnly), $$"""{"op":"list_checkpoints","vm":"{{Vm}}"}""")));
        Assert.Equal((int)ErrorCode.PolicyDenied, Code(server.Handle(Caller(operateOnly), $$"""{"op":"get_vm_settings","vm":"{{Vm}}"}""")));
        Assert.Equal((int)ErrorCode.PolicyDenied, Code(server.Handle(Caller(operateOnly), """{"op":"list_vms"}""")));
        // Provision is not destructive: it cannot delete a VM, a checkpoint or a switch.
        var provision = Policy.Parse("read,operate,provision", null);
        Assert.Equal((int)ErrorCode.PolicyDenied, Code(server.Handle(Caller(provision), $$"""{"op":"delete_vm","vm":"{{Vm}}","name":"vm"}""")));
        Assert.Equal((int)ErrorCode.PolicyDenied, Code(server.Handle(Caller(provision), $$"""{"op":"delete_checkpoint","vm":"{{Vm}}","checkpoint":"{{checkpoint}}"}""")));
        Assert.Equal((int)ErrorCode.PolicyDenied, Code(server.Handle(Caller(provision), $$"""{"op":"delete_vswitch","switch":"{{checkpoint}}"}""")));
    }

    [Fact]
    public void AConnectRequestWithoutASwitchFieldIsRefusedNotTreatedAsADisconnect()
    {
        var provision = Policy.Parse("read,provision", null);
        var reply = JsonNode.Parse(Server().Handle(Caller(provision), $$"""{"op":"connect_vm_nic","vm":"{{Vm}}","nic":"n"}"""))!;
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)reply["code"]!);
        Assert.Contains("switch", (string)reply["error"]!);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(32768, 1)]
    [InlineData(1, 32768)]
    [InlineData(-1, 1)]
    public void ATerminalSizeOutsideOneToShortMaxIsRefusedBeforeTheSessionIsLookedUp(int cols, int rows)
    {
        var reply = Server().Handle(Caller(Policy.Parse("read,guest-exec", null)), $$"""{"op":"guest_resize","session":1,"channel":1,"cols":{{cols}},"rows":{{rows}}}""");
        Assert.Equal((int)ErrorCode.InvalidArgument, Code(reply));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(32767, 32767)]
    public void ATerminalSizeInsideTheRangeGetsAsFarAsTheSessionLookup(int cols, int rows)
    {
        var reply = Server().Handle(Caller(Policy.Parse("read,guest-exec", null)), $$"""{"op":"guest_resize","session":1,"channel":1,"cols":{{cols}},"rows":{{rows}}}""");
        Assert.Equal((int)ErrorCode.NotFound, Code(reply));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void ACheckpointNameMayBeAHundredCharactersAndNotMore(int length, bool allowed)
    {
        var reply = Server().Handle(Caller(Policy.Parse("read,operate", null)), $$"""{"op":"create_checkpoint","vm":"{{Vm}}","name":"{{new string('n', length)}}"}""");
        Assert.Equal(allowed ? 0 : (int)ErrorCode.InvalidArgument, allowed ? 0 : Code(reply));
        Assert.Equal(allowed, (bool)JsonNode.Parse(reply)!["ok"]!);
    }

    // ---- what the audit file records of the ids -------------------------------------------------------------------------

    private JsonObject StartedRecordOf(string line)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".jsonl");
        using var log = new AuditLog(path);
        Server(log).Handle(Caller(Policy.Parse("read,provision,destructive", null)), line);
        return Records(path)[0];
    }

    [Fact]
    public void AnIdIsRecordedUpToSixtyFourCharactersAnythingElseIsAQuestionMarkAndACheckpointIdIsRecorded()
    {
        Assert.Equal(new string('n', 64), (string)StartedRecordOf($$"""{"op":"remove_vm_nic","vm":"{{Vm}}","nic":"{{new string('n', 64)}}"}""")["ids"]!["nic"]!);
        Assert.Equal("?", (string)StartedRecordOf($$"""{"op":"remove_vm_nic","vm":"{{Vm}}","nic":"{{new string('n', 65)}}"}""")["ids"]!["nic"]!);
        Assert.Equal("?", (string)StartedRecordOf($$"""{"op":"remove_vm_nic","vm":"{{Vm}}","nic":"a\u0001b"}""")["ids"]!["nic"]!);
        Assert.Equal("?", (string)StartedRecordOf($$"""{"op":"remove_vm_nic","vm":"{{Vm}}","nic":""}""")["ids"]!["nic"]!);
        var checkpoint = Guid.NewGuid();
        Assert.Equal(checkpoint.ToString(), (string)StartedRecordOf($$"""{"op":"delete_checkpoint","vm":"{{Vm}}","checkpoint":"{{checkpoint}}"}""")["ids"]!["checkpoint"]!);
    }

    [Fact]
    public void ASuccessfulGuestReadIsNotRecordedButItsOpenAndStartAre()
    {
        var path = Path.Combine(_dir, "guest.jsonl");
        using var log = new AuditLog(path);
        using var table = new GuestSessionTable((_, _) => LoopbackClient());
        var server = new BrokerServer("unused", new InMemoryBackend([]), new BrokerConfig([]), null, table, auditLog: log);
        var caller = Caller(Policy.Parse("read,guest-exec", null));
        var session = (long)JsonNode.Parse(server.Handle(caller, $$"""{"op":"guest_open","vm":"{{Vm}}"}"""))!["result"]!["session"]!;
        var channel = (uint)JsonNode.Parse(server.Handle(caller, $$$"""{"op":"guest_start","session":{{{session}}},"request":{"argv":["cmd.exe","/c","echo hi"]}}"""))!["result"]!["channel"]!;
        var kinds = new List<string>();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !kinds.Contains("exit"))
        {
            var reply = JsonNode.Parse(server.Handle(caller, $$"""{"op":"guest_read","session":{{session}},"channel":{{channel}},"timeout_ms":500}"""))!;
            if ((bool)reply["ok"]!)
            {
                kinds.Add((string)reply["result"]!["kind"]!);
            }
        }

        Assert.Contains("exit", kinds);
        Assert.DoesNotContain(Records(path), r => (string)r["op"]! == "guest_read");
        Assert.Equal(["guest_open", "guest_open", "guest_start", "guest_start"], Records(path).Select(r => (string)r["op"]!));
    }

    private static GuestClient LoopbackClient()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            using var side = await listener.AcceptTcpClientAsync();
            try
            {
                await new HyperWard.Agent.Session(side.GetStream(), _ => { }).RunAsync();
            }
            finally
            {
                listener.Stop();
            }
        });
        var tcp = new System.Net.Sockets.TcpClient();
        tcp.Connect((System.Net.IPEndPoint)listener.LocalEndpoint);
        return GuestClient.FromStream(tcp.GetStream(), TimeSpan.FromSeconds(30));
    }
}
