using System.IO.Pipes;
using System.Security.Principal;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public class BrokerTests : IAsyncLifetime
{
    private static readonly Guid VmA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly string MySid = WindowsIdentity.GetCurrent().User!.Value;
    private static readonly string OtherSid = "S-1-5-21-1-2-3-4242";

    private readonly string _pipe = "hw-test-" + Guid.NewGuid().ToString("N");
    private readonly List<string> _audit = [];
    private readonly CancellationTokenSource _stop = new();
    private Task _server = Task.CompletedTask;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAny(_server, Task.Delay(2000));
        _stop.Dispose();
    }

    private void Start(string json, IDiskOwnership? ownership = null)
    {
        var backend = new InMemoryBackend([new VmInfo(VmA, "vm-a", VmState.Running, 2, 512, 7)]) { PlannedMemoryMb = 2048, PlannedProcessors = 2 };
        var server = new BrokerServer(_pipe, backend, BrokerConfig.Parse(json), line => { lock (_audit) { _audit.Add(line); } }, diskOwnership: ownership);
        _server = Task.Run(() => server.RunAsync(_stop.Token));
    }

    private string Config(string tiers, string? vms = null) =>
        $$"""{"callers":[{"sid":"{{MySid}}","tiers":[{{tiers}}]{{(vms is null ? "" : $$""","vms":["{{vms}}"]""")}}}]}""";

    [Fact]
    public void ListVms_ReachesTheBackendForAGrantedCaller()
    {
        Start(Config("\"read\""));
        using var client = BrokerClient.Connect(_pipe);
        var vms = client.Call("list_vms")!.AsArray();
        Assert.Equal("vm-a", (string?)vms[0]!["name"]);
        var who = client.Call("whoami")!;
        Assert.Equal(WindowsIdentity.GetCurrent().Name, (string?)who["caller"]);
    }

    private static string State(BrokerClient client) => (string)client.Call("list_vms")!.AsArray()[0]!["state"]!;

    [Fact]
    public void PolicyIsCheckedBeforeTheBackendOnEveryCall()
    {
        Start(Config("\"read\""));
        using var client = BrokerClient.Connect(_pipe);
        var ex = Assert.ThrowsAny<HyperWardException>(() => client.Call("vm_power", VmA, "turn_off"));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("operate", ex.Message);
        // Nothing happened to the VM, and the connection survives the refusal.
        Assert.Equal("Running", State(client));
    }

    [Fact]
    public void AGrantedTierRunsThePowerActionAndTheStateFollows()
    {
        Start(Config("\"read\",\"operate\""));
        using var client = BrokerClient.Connect(_pipe);
        client.Call("vm_power", VmA, "pause");
        Assert.Equal("Paused", State(client));
        client.Call("vm_power", VmA, "resume");
        client.Call("vm_power", VmA, "save");
        Assert.Equal("Saved", State(client));
        client.Call("vm_power", VmA, "start");
        Assert.Equal("Running", State(client));
        // A running VM can't be started again: the backend's refusal comes back with its own code.
        Assert.Equal(ErrorCode.InvalidState, Assert.ThrowsAny<HyperWardException>(() => client.Call("vm_power", VmA, "start")).Code);
    }

    [Fact]
    public void CheckpointOperationsNeedTheirOwnTiers()
    {
        // Operate may create and revert but not delete; read may list but not create.
        Start(Config("\"read\",\"operate\""));
        using var client = BrokerClient.Connect(_pipe);
        var created = client.Call("create_checkpoint", VmA, name: "before")!;
        var id = Guid.Parse((string)created["id"]!);
        Assert.Equal("before", (string?)created["name"]);
        Assert.Single(client.Call("list_checkpoints", VmA)!.AsArray());
        client.Call("apply_checkpoint", VmA, checkpoint: id);
        var denied = Assert.ThrowsAny<HyperWardException>(() => client.Call("delete_checkpoint", VmA, checkpoint: id));
        Assert.Equal(ErrorCode.PolicyDenied, denied.Code);
        Assert.Contains("destructive", denied.Message);
        Assert.Single(client.Call("list_checkpoints", VmA)!.AsArray());
    }

    [Fact]
    public void ReadOnlyCannotCreateCheckpointsButCanList()
    {
        Start(Config("\"read\""));
        using var client = BrokerClient.Connect(_pipe);
        Assert.Empty(client.Call("list_checkpoints", VmA)!.AsArray());
        Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call("create_checkpoint", VmA)).Code);
        Assert.Empty(client.Call("list_checkpoints", VmA)!.AsArray());
    }

    [Fact]
    public void DestructiveTierDeletesAndABadNameIsRefused()
    {
        Start(Config("\"read\",\"operate\",\"destructive\""));
        using var client = BrokerClient.Connect(_pipe);
        var id = Guid.Parse((string)client.Call("create_checkpoint", VmA)!["id"]!);
        client.Call("delete_checkpoint", VmA, checkpoint: id);
        Assert.Empty(client.Call("list_checkpoints", VmA)!.AsArray());
        Assert.Equal(ErrorCode.NotFound, Assert.ThrowsAny<HyperWardException>(() => client.Call("delete_checkpoint", VmA, checkpoint: id)).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call("create_checkpoint", VmA, name: "bad" + (char)10 + "name")).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call("delete_checkpoint", VmA)).Code);
    }

    [Fact]
    public void VmScopeApplies()
    {
        Start(Config("\"read\",\"operate\"", VmA.ToString()));
        using var client = BrokerClient.Connect(_pipe);
        var other = Guid.Parse("00000000-0000-0000-0000-00000000000b");
        Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call("vm_power", other, "pause")).Code);
        client.Call("vm_power", VmA, "pause");
        Assert.Equal("Paused", State(client));
    }

    [Fact]
    public void PolicyIsCheckedBeforeTheVmIsLookedUp()
    {
        var unknown = Guid.Parse("00000000-0000-0000-0000-0000000000ff");
        Start(Config("\"read\""));
        using var client = BrokerClient.Connect(_pipe);
        Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call("vm_power", unknown, "pause")).Code);
    }

    [Fact]
    public void MalformedRequestsAreRefusedNotFatal()
    {
        // A caller that holds the tier: a caller that does not is refused for that before its request's shape is looked at.
        Start(Config("\"read\", \"operate\""));
        using var client = BrokerClient.Connect(_pipe);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call("nope")).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call("vm_power")).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call("vm_power", VmA, "explode")).Code);
        Assert.NotNull(client.Call("list_vms"));
    }

    [Fact]
    public void CreatingAVmNeedsProvisionAndIsCheckedAgainstTheCallersLimits()
    {
        Start($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","provision"],"limits":"memory_mb=1024"}]}""");
        using var client = BrokerClient.Connect(_pipe);
        var body = System.Text.Json.Nodes.JsonNode.Parse("""{"name":"made","memory_mb":512}""");
        var made = client.Call("create_vm", body: body)!;
        Assert.Equal("made", (string?)made["name"]);
        var id = Guid.Parse((string)made["id"]!);
        Assert.Equal(512, (long)client.Call("get_vm_settings", id)!["memory_mb"]!);

        var over = Assert.ThrowsAny<HyperWardException>(() =>
            client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"big","memory_mb":2048}""")));
        Assert.Equal(ErrorCode.PolicyDenied, over.Code);
        var unknown = Assert.ThrowsAny<HyperWardException>(() =>
            client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"x","secureboot":true}""")));
        Assert.Equal(ErrorCode.InvalidArgument, unknown.Code);
        Assert.Equal(ErrorCode.AlreadyExists, Assert.ThrowsAny<HyperWardException>(() => client.Call("create_vm", body: body)).Code);
    }

    [Fact]
    public void CreatingAVmIsRefusedWithoutProvisionAndUnderAVmScope()
    {
        Start(Config("\"read\""));
        using (var client = BrokerClient.Connect(_pipe))
        {
            var body = System.Text.Json.Nodes.JsonNode.Parse("""{"name":"made"}""");
            Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call("create_vm", body: body)).Code);
            Assert.Single(client.Call("list_vms")!.AsArray());
        }
    }

    [Fact]
    public void ACallerWithAVmScopeCannotCreateAVm()
    {
        Start(Config("\"read\",\"provision\"", VmA.ToString()));
        using var client = BrokerClient.Connect(_pipe);
        var ex = Assert.ThrowsAny<HyperWardException>(() =>
            client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"made"}""")));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("names none", ex.Message);
    }

    [Fact]
    public void DeletingAVmNeedsTheDestructiveTierAndItsName()
    {
        Start($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","provision","destructive"]}]}""");
        using var client = BrokerClient.Connect(_pipe);
        var vm = Guid.Parse((string)client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"gone"}"""))!["id"]!);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call("delete_vm", vm, name: "Gone")).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call("delete_vm", vm)).Code);
        client.Call("delete_vm", vm, name: "gone");
        Assert.Equal(ErrorCode.NotFound, Assert.ThrowsAny<HyperWardException>(() => client.Call("delete_vm", vm, name: "gone")).Code);
    }

    [Fact]
    public void ExportAndImportUseTheCallersOwnDirectories()
    {
        var root = TestTemp.NewPath("hw-broker");
        var exports = root + "-exports";
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(exports);
        try
        {
            Start($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","provision"],"paths":{{System.Text.Json.JsonSerializer.Serialize(root)}},"export_paths":{{System.Text.Json.JsonSerializer.Serialize(exports)}}}]}""");
            using var client = BrokerClient.Connect(_pipe);
            var vm = Guid.Parse((string)client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"t"}"""))!["id"]!);
            var target = Path.Combine(exports, "out");
            var info = client.Call("export_vm", vm, body: System.Text.Json.Nodes.JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(new { directory = target })))!;
            Assert.Equal(target, (string?)info["directory"]);

            var definition = Path.Combine(root, "def.xml");
            File.WriteAllText(definition, "<x/>");
            var imported = client.Call("import_vm", body: System.Text.Json.Nodes.JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(new { definition_path = definition })))!;
            Assert.NotEqual(vm, Guid.Parse((string)imported["id"]!));

            Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call(
                "export_vm", vm, body: System.Text.Json.Nodes.JsonNode.Parse(
                    System.Text.Json.JsonSerializer.Serialize(new { directory = Path.Combine(Path.GetTempPath(), "elsewhere") })))).Code);
            Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call(
                "import_vm", body: System.Text.Json.Nodes.JsonNode.Parse(
                    System.Text.Json.JsonSerializer.Serialize(new { definition_path = definition, generate_new_system_identifier = false })))).Code);
        }
        finally
        {
            TestTemp.Delete(root);
            TestTemp.Delete(exports);
        }
    }

    [Fact]
    public void DiskOperationsUseTheCallersOwnDirectories()
    {
        var root = TestTemp.NewPath("hw-broker");
        Directory.CreateDirectory(root);
        try
        {
            Start($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","provision"],"paths":{{System.Text.Json.JsonSerializer.Serialize(root)}}}]}""");
            using var client = BrokerClient.Connect(_pipe);
            var vm = Guid.Parse((string)client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"d"}"""))!["id"]!);
            var path = Path.Combine(root, "a.vhdx");
            var made = client.Call("create_vhd", body: System.Text.Json.Nodes.JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(new { path, size_gb = 1 })))!;
            Assert.Equal(path, (string?)made["path"]);

            var attached = client.Call("attach_vm_disk", vm, body: System.Text.Json.Nodes.JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(new { path = Path.Combine(root, "b.vhdx"), create = new { size_gb = 1 } })))!;
            Assert.Equal("scsi", (string?)attached["controller"]);
            Assert.Single(client.Call("list_vm_disks", vm)!.AsArray());
            client.Call("detach_vm_disk", vm, disk: (string)attached["id"]!);
            Assert.Empty(client.Call("list_vm_disks", vm)!.AsArray());

            var outside = Assert.ThrowsAny<HyperWardException>(() => client.Call("create_vhd", body: System.Text.Json.Nodes.JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(new { path = Path.Combine(Path.GetTempPath(), "elsewhere.vhdx"), size_gb = 1 }))));
            Assert.Equal(ErrorCode.PolicyDenied, outside.Code);
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    [Fact]
    public void TheBrokerRecordsDiskOwnershipDurablyAndRefusesASecondVm()
    {
        var root = TestTemp.NewPath("hw-broker");
        Directory.CreateDirectory(root);
        try
        {
            var storePath = Path.Combine(root, "own.jsonl");
            var attachRoot = Path.Combine(root, "disks");
            Directory.CreateDirectory(attachRoot);
            using var store = new JsonLinesDiskOwnership(storePath);
            Start($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","provision"],"paths":{{System.Text.Json.JsonSerializer.Serialize(attachRoot)}},"trust_existing_disks":true}]}""", store);
            using var client = BrokerClient.Connect(_pipe);
            var one = Guid.Parse((string)client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"one"}"""))!["id"]!);
            var two = Guid.Parse((string)client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"two"}"""))!["id"]!);
            var path = Path.Combine(attachRoot, "a.vhdx");
            client.Call("create_vhd", body: System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new { path, size_gb = 1 })));
            File.WriteAllBytes(path, [0]);
            var body = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new { path }));
            client.Call("attach_vm_disk", one, body: body);
            Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call("attach_vm_disk", two, body: body)).Code);

            var record = store.Get(path)!;
            Assert.Equal((one, MySid), (record.Vm, record.Owner));
            using var reader = new StreamReader(new FileStream(storePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            Assert.Equal(2, reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    [Fact]
    public void SettingsAndHostChangesUseTheCallersTiersAndLimits()
    {
        Start($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","provision"],"limits":"memory_mb=4096"}]}""");
        using var client = BrokerClient.Connect(_pipe);
        var vm = Guid.Parse((string)client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"c"}"""))!["id"]!);
        var after = client.Call("modify_vm", vm, body: System.Text.Json.Nodes.JsonNode.Parse(
            """{"memory_mb":4096,"enhanced_session_transport":"hvsocket"}"""))!;
        Assert.Equal(4096, (long)after["memory_mb"]!);
        Assert.Equal("hvsocket", (string?)after["enhanced_session_transport"]);
        Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call(
            "modify_vm", vm, body: System.Text.Json.Nodes.JsonNode.Parse("""{"memory_mb":4097}"""))).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call(
            "modify_vm", vm, body: System.Text.Json.Nodes.JsonNode.Parse("""{"debug_port":1}"""))).Code);

        Assert.False((bool)client.Call("get_host_settings")!["enhanced_session_mode"]!);
        Assert.True((bool)client.Call("set_host_settings", body: System.Text.Json.Nodes.JsonNode.Parse("""{"enhanced_session_mode":true}"""))!["enhanced_session_mode"]!);
    }

    [Fact]
    public void BootSettingsGoThroughModifyVmUnderTheCallersTierAndExpectState()
    {
        Start($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","provision"]}]}""");
        using var client = BrokerClient.Connect(_pipe);
        var gen1 = Guid.Parse((string)client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"g1","generation":1}"""))!["id"]!);
        var gen2 = Guid.Parse((string)client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"g2"}"""))!["id"]!);

        var order = client.Call("modify_vm", gen1, body: System.Text.Json.Nodes.JsonNode.Parse("""{"boot_order":["network"]}"""))!;
        Assert.Equal(["pxe", "floppy", "cd", "ide"], order["boot_order"]!.AsArray().Select(n => (string)n!).ToArray());
        var protocol = client.Call("modify_vm", gen2, body: System.Text.Json.Nodes.JsonNode.Parse("""{"network_boot_protocol":"ipv6"}"""))!;
        Assert.Equal("ipv6", (string?)protocol["network_boot_protocol"]);

        Assert.Equal(ErrorCode.NotImplemented, Assert.ThrowsAny<HyperWardException>(() => client.Call(
            "modify_vm", gen2, body: System.Text.Json.Nodes.JsonNode.Parse("""{"boot_order":["pxe"]}"""))).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call(
            "modify_vm", gen1, body: System.Text.Json.Nodes.JsonNode.Parse("""{"boot_order":["pxe","network"]}"""))).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call(
            "modify_vm", gen1, body: System.Text.Json.Nodes.JsonNode.Parse("""{"network_boot_protocol":"ipv6"}"""))).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call(
            "modify_vm", gen1, body: System.Text.Json.Nodes.JsonNode.Parse("""{"boot_source_order":["x"]}"""))).Code);
    }

    [Fact]
    public void BootSettingsAreRefusedToAReadOnlyCaller()
    {
        Start(Config("\"read\""));
        using var client = BrokerClient.Connect(_pipe);
        Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call(
            "modify_vm", VmA, body: System.Text.Json.Nodes.JsonNode.Parse("""{"boot_order":["pxe"]}"""))).Code);
    }

    [Fact]
    public void NetworkOperationsUseTheCallersOwnSwitchPolicy()
    {
        Start($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","provision"]}]}""");
        using var client = BrokerClient.Connect(_pipe);
        var vm = Guid.Parse((string)client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"n"}"""))!["id"]!);
        var sw = Guid.Parse((string)client.Call("create_vswitch", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"lab"}"""))!["id"]!);
        Assert.Single(client.Call("list_vswitches")!.AsArray());
        var nic = client.Call("add_vm_nic", vm, body: System.Text.Json.Nodes.JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(new { name = "net0", switch_id = sw })))!;
        Assert.Equal(sw.ToString(), (string?)nic["switch_id"]);
        client.Call("connect_vm_nic", vm, nic: (string)nic["id"]!, disconnect: true);
        Assert.Null((string?)client.Call("list_vm_nics", vm)!.AsArray()[0]!["switch_id"]);
        client.Call("connect_vm_nic", vm, nic: (string)nic["id"]!, sw: sw);
        client.Call("remove_vm_nic", vm, nic: (string)nic["id"]!);
        Assert.Empty(client.Call("list_vm_nics", vm)!.AsArray());

        // The default VM is generation 2, which has no legacy adapter, and a bad kind word is refused; the kind shows in the listing.
        Assert.Equal("synthetic", (string?)client.Call("add_vm_nic", vm, body: System.Text.Json.Nodes.JsonNode.Parse("""{"adapter_kind":"synthetic"}"""))!["kind"]);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call(
            "add_vm_nic", vm, body: System.Text.Json.Nodes.JsonNode.Parse("""{"adapter_kind":"legacy"}"""))).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Call(
            "add_vm_nic", vm, body: System.Text.Json.Nodes.JsonNode.Parse("""{"adapter_kind":"emulated"}"""))).Code);
        Assert.Equal("synthetic", (string?)client.Call("list_vm_nics", vm)!.AsArray().Single()!["kind"]);
        var gen1 = Guid.Parse((string)client.Call("create_vm", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"n1","generation":1}"""))!["id"]!);
        Assert.Equal("legacy", (string?)client.Call("add_vm_nic", gen1, body: System.Text.Json.Nodes.JsonNode.Parse("""{"adapter_kind":"legacy"}"""))!["kind"]);

        // Not destructive-tier, so deleting the switch is refused; and an internal switch cannot be made without the policy.
        Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call("delete_vswitch", sw: sw)).Code);
        var denied = Assert.ThrowsAny<HyperWardException>(() => client.Call(
            "create_vswitch", body: System.Text.Json.Nodes.JsonNode.Parse("""{"name":"lan","type":"internal"}""")));
        Assert.Equal(ErrorCode.PolicyDenied, denied.Code);
        Assert.Contains("HYPERWARD_POLICY_SWITCHES", denied.Message);
    }

    [Fact]
    public void DiskOperationsAreRefusedWhenTheCallerHasNoDirectories()
    {
        Start(Config("\"read\",\"provision\""));
        using var client = BrokerClient.Connect(_pipe);
        var denied = Assert.ThrowsAny<HyperWardException>(() => client.Call("create_vhd", body: System.Text.Json.Nodes.JsonNode.Parse(
            """{"path":"C:\\vm\\a.vhdx","size_gb":1}""")));
        Assert.Equal(ErrorCode.PolicyDenied, denied.Code);
        Assert.Contains("HYPERWARD_POLICY_PATHS", denied.Message);
    }

    [Fact]
    public void ACallerNotInTheConfigIsRefusedBeforeAnyRequestRuns()
    {
        Start($$"""{"callers":[{"sid":"{{OtherSid}}","tiers":["read"]}]}""");
        // The server account always keeps access to its own pipe, and this test runs as that account,
        // so the operating system lets it connect. The second layer still refuses it. Refusal by the
        // pipe's access list needs a second account; scripts/verify-broker.ps1 covers that.
        using var client = BrokerClient.Connect(_pipe);
        Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call("list_vms")).Code);
        lock (_audit)
        {
            Assert.Contains(_audit, l => l.Contains("refused caller"));
        }
    }

    [Fact]
    public void TheAccessListDeniesTheNetworkAndNamesOnlyTheCallers()
    {
        var security = BrokerServer.BuildSecurity([OtherSid]);
        var rules = security.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-2" && r.AccessControlType == System.Security.AccessControl.AccessControlType.Deny);
        Assert.Contains(rules, r => r.IdentityReference.Value == OtherSid && r.AccessControlType == System.Security.AccessControl.AccessControlType.Allow);
        Assert.DoesNotContain(rules, r => r.IdentityReference.Value is "S-1-1-0" or "S-1-5-11");
    }

    [Fact]
    public void ADenialIsAudited()
    {
        Start(Config("\"read\""));
        using (var client = BrokerClient.Connect(_pipe))
        {
            Assert.ThrowsAny<HyperWardException>(() => client.Call("vm_power", VmA, "turn_off"));
        }

        lock (_audit)
        {
            Assert.Contains(_audit, l => l.Contains("turn_off") && l.Contains("PolicyDenied"));
        }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"callers":[{"sid":"nope"}]}""")]
    [InlineData("""{"callers":[{"sid":"S-1-5-18","tiers":["root"]}]}""")]
    [InlineData("""{"callers":[{"sid":"S-1-5-18","vms":["x"]}]}""")]
    public void MalformedConfigFailsClosed(string json)
    {
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => BrokerConfig.Parse(json)).Code);
    }

    [Fact]
    public void AllMatchingEntriesAreIntersectedAndAnEmptyTierListIsReadOnly()
    {
        var config = BrokerConfig.Parse("""{"callers":[{"sid":"S-1-5-32-578"},{"sid":"S-1-5-18","tiers":["read","destructive"]}]}""");
        var both = config.PolicyFor(["S-1-5-18", "S-1-5-32-578"])!;
        Assert.Equal([Tier.Read], both.Granted);
        Assert.Null(config.PolicyFor(["S-1-5-19"]));
    }
}
