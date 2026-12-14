using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Agent;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The typed broker client against an in-process broker on a real pipe with the in-memory backend.</summary>
public sealed class BrokerClientTests : IAsyncLifetime
{
    private static readonly string MySid = WindowsIdentity.GetCurrent().User!.Value;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _pipe = "hw-bc-" + Guid.NewGuid().ToString("N");
    private readonly string _dir = TestTemp.NewPath("hw-bc");
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpListener> _listeners = [];
    private readonly List<IDisposable> _owned = [];
    private readonly List<Task> _servers = [];
    private InMemoryBackend _backend = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "disks"));
        Directory.CreateDirectory(Path.Combine(_dir, "exports"));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_servers.Select(s => Task.WhenAny(s, Task.Delay(2000))));
        foreach (var l in _listeners)
        {
            l.Stop();
        }

        foreach (var o in _owned)
        {
            o.Dispose();
        }

        _stop.Dispose();
        try
        {
            TestTemp.Delete(_dir);
        }
        catch (IOException)
        {
        }
    }

    private string Disks => Path.Combine(_dir, "disks");

    private string Exports => Path.Combine(_dir, "exports");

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
        return GuestClient.FromStream(tcp.GetStream(), Wait);
    }

    /// <summary>Starts a broker for the test process's account. Returns the pipe name; the backend is <c>_backend</c>.</summary>
    private string Start(string tiers = "\"read\",\"operate\",\"provision\",\"destructive\",\"guest-exec\"", string? approval = null, string? vms = null)
    {
        _backend = new InMemoryBackend([]);
        var json = $$"""
            {"callers":[{"sid":"{{MySid}}","tiers":[{{tiers}}],"paths":{{System.Text.Json.JsonSerializer.Serialize(Disks)}},"export_paths":{{System.Text.Json.JsonSerializer.Serialize(Exports)}}{{(approval is null ? "" : $$""","approval":[{{approval}}]""")}}{{(vms is null ? "" : $$""","vms":["{{vms}}"]""")}}}]}
            """;
        var log = new AuditLog(Path.Combine(_dir, "audit.jsonl"));
        var table = new GuestSessionTable(Loopback);
        _owned.Add(log);
        _owned.Add(table);
        var server = new BrokerServer(_pipe, _backend, BrokerConfig.Parse(json), null, table, auditLog: log);
        _servers.Add(Task.Run(() => server.RunAsync(_stop.Token)));
        return _pipe;
    }

    private BrokerClient Client()
    {
        var client = BrokerClient.ConnectAsync(new BrokerClientOptions(_pipe)).GetAwaiter().GetResult();
        _owned.Add(client);
        return client;
    }

    // ---- The broker's own operations -------------------------------------------------------------------------------------------

    [Fact]
    public async Task WhoAmIReturnsTheCallersWholePolicy()
    {
        Start();
        var client = Client();
        var who = await client.WhoAmIAsync();

        Assert.Equal(WindowsIdentity.GetCurrent().Name, who.Caller);
        Assert.Equal(["destructive", "guest-exec", "operate", "provision", "read"], who.Tiers.Order());
        Assert.True(who.Has(Tier.Provision));
        Assert.True(who.InScope(Guid.NewGuid()));
        Assert.Null(who.Vms);
        Assert.Equal(1, who.Matched);
        Assert.Equal(8192, who.Limits.MemoryMb);
        Assert.Equal([Disks], who.Paths.Select(p => p.TrimEnd('\\')));
        Assert.Equal(["private"], who.Switches.Types);
        Assert.Equal(OpCatalog.ProtocolVersion, who.ProtocolVersion);
        Assert.Equal(BrokerServer.BrokerVersion, who.BrokerVersion);
        Assert.False(who.VhdInspector);
    }

    [Fact]
    public async Task WhoAmIShowsAVmScopeAndLetsACallerWithNoGrantLearnIt()
    {
        var vm = Guid.NewGuid();
        Start("\"read\"", vms: vm.ToString());
        var who = await Client().WhoAmIAsync();
        Assert.Equal([vm], who.Vms);
        Assert.True(who.InScope(vm));
        Assert.False(who.InScope(Guid.NewGuid()));
        Assert.False(who.Has(Tier.Operate));
    }

    [Fact]
    public async Task ExpectStateOverloadsAndTheAsyncEventReader()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("web"))).Id;

        Assert.Equal(ErrorCode.InvalidState, (await Assert.ThrowsAsync<BrokerException>(() => client.VmPowerAsync(vm, PowerAction.Start, VmState.Saved))).Code);
        var events = Client();
        await events.SubscribeAsync();
        await client.VmPowerAsync(vm, PowerAction.Start, VmState.Off);
        var line = await events.ReadEventAsync().WaitAsync(Wait);
        Assert.Equal("Running", line!["state"]!.GetValue<string>());

        // A cancelled read returns, so a GUI can end its subscription without waiting for the next change.
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.ReadEventAsync(cancel.Token).WaitAsync(Wait));

        Assert.Equal(ErrorCode.InvalidState, (await Assert.ThrowsAsync<BrokerException>(() => client.DeleteVmAsync(vm, "web", VmState.Off))).Code);
        await client.VmPowerAsync(vm, PowerAction.TurnOff, VmState.Running);
        await client.DeleteVmAsync(vm, "web", VmState.Off);
        Assert.Empty(await client.ListVmsAsync());
    }

    [Fact]
    public async Task CapabilitiesMatchTheOpCatalogRowForRow()
    {
        Start();
        var caps = await Client().CapabilitiesAsync();

        Assert.Equal(OpCatalog.ProtocolVersion, caps.ProtocolVersion);
        Assert.Equal(OpCatalog.All.Count, caps.Ops.Count);
        foreach (var expected in OpCatalog.All)
        {
            var got = caps.Find(expected.Op);
            Assert.NotNull(got);
            Assert.Equal(expected.Tier, got.Tier);
            Assert.Equal(expected.NamesVm, got.NamesVm);
            Assert.Equal(expected.Status, got.Status);
            Assert.Equal(expected.Unimplemented, got.Unimplemented);
        }

        Assert.Null(caps.Find("no_such_op"));
    }

    [Fact]
    public async Task AuditTailReturnsTheCallersOwnRecordsNewestFirstAndPages()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("scratch"))).Id;
        await client.VmPowerAsync(vm, PowerAction.Start);
        await client.VmPowerAsync(vm, PowerAction.TurnOff);

        var page = await client.AuditTailAsync(limit: 2);
        Assert.True(page.Enabled);
        Assert.Equal(2, page.Records.Count);
        Assert.True(page.Records[0].Seq > page.Records[1].Seq);
        Assert.Equal("vm_power", page.Records[0].Op);
        Assert.Equal(vm.ToString(), page.Records[0].Ids["vm"]);
        Assert.NotNull(page.NextBefore);

        var older = await client.AuditTailAsync(limit: 200, before: page.NextBefore);
        Assert.All(older.Records, r => Assert.True(r.Seq < page.NextBefore));
        Assert.Contains(older.Records, r => r.Op == "create_vm");
        Assert.Equal(0, older.CorruptLines);

        var bad = await Assert.ThrowsAsync<BrokerException>(() => client.AuditTailAsync(limit: 0));
        Assert.Equal(ErrorCode.InvalidArgument, bad.Code);
    }

    // ---- Typed operations ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ProvisionRoundTripUsesTheCoreRecords()
    {
        Start();
        var client = Client();

        var created = await client.CreateVmAsync(new CreateVmRequest("scratch", MemoryMb: 1024, ProcessorCount: 1));
        Assert.Equal("scratch", created.Name);
        Assert.Equal(VmState.Off, created.State);
        Assert.Contains(await client.ListVmsAsync(), v => v.Id == created.Id);

        var settings = await client.GetVmSettingsAsync(created.Id);
        Assert.Equal(1024, settings.MemoryMb);
        var modified = await client.ModifyVmAsync(created.Id, new VmPatch(MemoryMb: 2048, Processors: 2));
        Assert.Equal(2048, modified.MemoryMb);
        Assert.Equal(2, modified.ProcessorCount);

        var host = await client.SetHostSettingsAsync(new HostPatch(EnhancedSessionMode: true));
        Assert.True(host.EnhancedSessionMode);
        Assert.True((await client.GetHostSettingsAsync()).EnhancedSessionMode);

        var disk = await client.CreateVhdAsync(new CreateVhdRequest(Path.Combine(Disks, "a.vhdx"), 1));
        Assert.Equal(1, disk.SizeGb);
        // The in-memory backend makes no file, so an attach of "a.vhdx" would find none: attach creates its own.
        var attached = await client.AttachVmDiskAsync(created.Id, new AttachDiskRequest(Path.Combine(Disks, "att.vhdx"), new NewDisk(1)));
        Assert.NotNull(attached.Id);
        Assert.Single(await client.ListVmDisksAsync(created.Id));
        await client.DetachVmDiskAsync(created.Id, attached.Id!);
        Assert.Empty(await client.ListVmDisksAsync(created.Id));

        var sw = await client.CreateVSwitchAsync(new CreateSwitchRequest("lab"));
        Assert.Contains(await client.ListVSwitchesAsync(), s => s.Id == sw.Id);
        var nic = await client.AddVmNicAsync(created.Id, new AddNicRequest("net", sw.Id));
        Assert.Equal(sw.Id, nic.SwitchId);
        await client.ConnectVmNicAsync(created.Id, nic.Id, null);
        Assert.Null(Assert.Single(await client.ListVmNicsAsync(created.Id)).SwitchId);
        await client.ConnectVmNicAsync(created.Id, nic.Id, sw.Id);
        Assert.Equal(sw.Id, Assert.Single(await client.ListVmNicsAsync(created.Id)).SwitchId);
        await client.RemoveVmNicAsync(created.Id, nic.Id);
        Assert.Empty(await client.ListVmNicsAsync(created.Id));
        await client.DeleteVSwitchAsync(sw.Id);
        Assert.Empty(await client.ListVSwitchesAsync());

        var export = await client.ExportVmAsync(created.Id, new ExportRequest(Path.Combine(Exports, "one")));
        Assert.Equal(created.Id, export.VmId);

        await client.DeleteVmAsync(created.Id, "scratch");
        Assert.DoesNotContain(await client.ListVmsAsync(), v => v.Id == created.Id);
    }

    [Fact]
    public async Task PowerAndCheckpointsRoundTrip()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("p"))).Id;

        await client.VmPowerAsync(vm, PowerAction.Start);
        Assert.Equal(VmState.Running, Assert.Single(await client.ListVmsAsync()).State);
        var cp = await client.CreateCheckpointAsync(vm, "before");
        Assert.Equal("before", cp.Name);
        Assert.Equal(cp.Id, Assert.Single(await client.ListCheckpointsAsync(vm)).Id);
        await client.ApplyCheckpointAsync(vm, cp.Id);
        await client.DeleteCheckpointAsync(vm, cp.Id);
        Assert.Empty(await client.ListCheckpointsAsync(vm));
    }

    [Fact]
    public async Task GuestAddressesReachTheTypedClient()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("ip"))).Id;
        var nic = await client.AddVmNicAsync(vm, new AddNicRequest());
        await client.VmPowerAsync(vm, PowerAction.Start);
        _backend.ReportGuestAddresses(vm, nic.Id, "10.0.0.5", "not an address", "2001:db8::5");
        Assert.Equal(["10.0.0.5", "2001:db8::5"], Assert.Single(await client.ListVmNicsAsync(vm)).IpAddresses);

        // A reply from a broker that has no such member reads as no addresses, not null.
        var old = System.Text.Json.JsonSerializer.Deserialize($$"""{"id":"a","vm_id":"{{vm}}","name":"n","switch_id":null,"mac_address":null}""", HyperWardJsonContext.Default.NicInfo)!;
        Assert.Empty(old.IpAddresses);
    }

    [Fact]
    public async Task AThumbnailComesBackAsAPngOfTheSizeAskedFor()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("shot"))).Id;
        var small = await client.GetThumbnailAsync(vm, 8, 4);
        Assert.Equal((vm, 8, 4, "png"), (small.VmId, small.Width, small.Height, small.Format));
        Assert.StartsWith("iVBORw0KGgo", small.Data); // base64 of the PNG signature
        var normal = await client.GetThumbnailAsync(vm);
        Assert.Equal((ThumbnailOperations.DefaultWidth, ThumbnailOperations.DefaultHeight), (normal.Width, normal.Height));
        var refused = await Assert.ThrowsAsync<BrokerException>(() => client.GetThumbnailAsync(vm, 9999, 1));
        Assert.Equal(ErrorCode.InvalidArgument, refused.Code);
    }

    [Fact]
    public async Task EveryOperationInTheCatalogIsReachedByATypedMethod()
    {
        Start();
        var client = Client();
        var seen = new HashSet<string>();
        client.Observer = op => seen.Add(op);

        await Try(client.WhoAmIAsync());
        await Try(client.CapabilitiesAsync());
        await Try(client.AuditTailAsync());
        await Try(client.ListVmsAsync());
        await Try(client.SubscribeAsync());
        var vm = (await client.CreateVmAsync(new CreateVmRequest("all"))).Id;
        var cp = await client.CreateCheckpointAsync(vm);
        await Try(client.ListCheckpointsAsync(vm));
        await Try(client.GetVmSettingsAsync(vm));
        await Try(client.GetThumbnailAsync(vm, 16, 8));
        await Try(client.GetGuestInfoAsync(vm));
        await Try(client.CopyFileToGuestAsync(vm, new GuestCopyRequest(Path.Combine(Disks, "b.vhdx"), "/tmp/b")));
        await Try(client.ModifyVmAsync(vm, new VmPatch(Processors: 1)));
        await Try(client.GetHostSettingsAsync());
        await Try(client.SetHostSettingsAsync(new HostPatch(true)));
        await client.CreateVhdAsync(new CreateVhdRequest(Path.Combine(Disks, "b.vhdx"), 1));
        var attached = await client.AttachVmDiskAsync(vm, new AttachDiskRequest(Path.Combine(Disks, "c.vhdx"), new NewDisk(1)));
        await Try(client.ListVmDisksAsync(vm));
        await client.DetachVmDiskAsync(vm, attached.Id!);
        var dvd = await client.AddVmDvdDriveAsync(vm, new AddDvdDriveRequest());
        await Try(client.ListVmDvdDrivesAsync(vm));
        var iso = Path.Combine(Disks, "d.iso");
        File.WriteAllBytes(iso, [0]);
        await client.InsertVmDvdAsync(vm, dvd.Id, new InsertIsoRequest(iso));
        await client.EjectVmDvdAsync(vm, dvd.Id);
        await client.RemoveVmDvdDriveAsync(vm, dvd.Id);
        var sw = await client.CreateVSwitchAsync(new CreateSwitchRequest("s"));
        await Try(client.ListVSwitchesAsync());
        var nic = await client.AddVmNicAsync(vm, new AddNicRequest());
        await Try(client.ListVmNicsAsync(vm));
        await client.ConnectVmNicAsync(vm, nic.Id, sw.Id);
        await client.RemoveVmNicAsync(vm, nic.Id);
        await Try(client.ExportVmAsync(vm, new ExportRequest(Path.Combine(Exports, "all"))));
        await Try(client.ImportVmAsync(new ImportRequest(Path.Combine(Exports, "all", "none.xml"))));
        await client.ApplyCheckpointAsync(vm, cp.Id);
        await client.DeleteCheckpointAsync(vm, cp.Id);
        await client.VmPowerAsync(vm, PowerAction.Start);
        var screen = await client.GetScreenSizeAsync(vm);
        await client.TypeTextAsync(vm, "hello");
        await client.PressKeysAsync(vm, ["ctrl", "l"]);
        await client.PressCtrlAltDelAsync(vm);
        await client.TypeScancodesAsync(vm, new byte[] { 0x1E, 0x9E });
        Assert.Equal(screen, await client.MoveMouseAsync(vm, 10, 20));
        await client.ClickMouseAsync(vm);
        await client.ScrollMouseAsync(vm, -1);
        Assert.Equal(["text", "keys", "ctrl_alt_del", "scancodes", "move", "click", "scroll"], _backend.ConsoleEvents.Select(e => e.Kind));
        await client.DeleteVSwitchAsync(sw.Id);
        await client.VmPowerAsync(vm, PowerAction.TurnOff);

        var session = await client.GuestOpenAsync(vm);
        await Try(client.GuestHelloAsync(session));
        var channel = await client.GuestStartAsync(session, ["cmd.exe", "/c", "echo x"]);
        await Try(client.GuestReadAsync(session, channel, 100));
        await Try(client.GuestWriteAsync(session, channel, new byte[] { 65 }));
        await Try(client.GuestResizeAsync(session, channel, 80, 24));
        await Try(client.GuestKillAsync(session, channel));
        await client.GuestCloseAsync(session);

        await client.DeleteVmAsync(vm, "all");

        Assert.Equal(OpCatalog.All.Select(o => o.Op).Order(), seen.Order());
    }

    private static async Task Try(Task task)
    {
        try
        {
            await task;
        }
        catch (HyperWardException)
        {
            // The call reached the broker, which is what is checked; whether it succeeded is another test's business.
        }
    }

    // ---- Guest sessions --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AGuestProcessRunsThroughTheTypedMethods()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("g"))).Id;
        var session = await client.GuestOpenAsync(vm);

        var hello = await client.GuestHelloAsync(session);
        Assert.False(string.IsNullOrEmpty(hello.Agent));

        var channel = await client.GuestStartAsync(session, ["cmd.exe", "/c", "echo hi & exit /b 4"]);
        var stdout = new StringBuilder();
        BrokerGuestEvent? last = null;
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            var ev = await client.GuestReadAsync(session, channel, 1000);
            if (ev is null)
            {
                continue;
            }

            if (ev.Kind == BrokerGuestEventKind.Stdout)
            {
                stdout.Append(Encoding.UTF8.GetString(ev.Data));
            }

            if (ev.Kind is BrokerGuestEventKind.Exit or BrokerGuestEventKind.Error)
            {
                last = ev;
                break;
            }
        }

        Assert.Contains("hi", stdout.ToString());
        Assert.Equal(BrokerGuestEventKind.Exit, last?.Kind);
        Assert.Equal(4, last!.ExitCode);
        await client.GuestCloseAsync(session);
    }

    private async Task<(string Stdout, BrokerGuestEvent? Last)> RunToEnd(BrokerClient client, int session, int channel)
    {
        var stdout = new StringBuilder();
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            var ev = await client.GuestReadAsync(session, channel, 1000);
            if (ev is null)
            {
                continue;
            }

            if (ev.Kind == BrokerGuestEventKind.Stdout)
            {
                stdout.Append(Encoding.UTF8.GetString(ev.Data));
            }

            if (ev.Kind is BrokerGuestEventKind.Exit or BrokerGuestEventKind.Error)
            {
                return (stdout.ToString(), ev);
            }
        }

        throw new TimeoutException("The guest process never ended.");
    }

    [Fact]
    public async Task AGuestStartCarriesItsWorkingDirectoryToTheProcess()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("g"))).Id;
        var session = await client.GuestOpenAsync(vm);

        var channel = await client.GuestStartAsync(session, ["cmd.exe", "/c", "cd"], cwd: Disks);
        var (stdout, last) = await RunToEnd(client, session, channel);

        Assert.Equal(BrokerGuestEventKind.Exit, last!.Kind);
        Assert.Contains(Disks, stdout.Trim(), StringComparison.OrdinalIgnoreCase);
        await client.GuestCloseAsync(session);
    }

    [Fact]
    public async Task AGuestStartInAPseudoConsoleRunsAndReportsItsExitCode()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("g"))).Id;
        var session = await client.GuestOpenAsync(vm);

        var channel = await client.GuestStartAsync(session, ["cmd.exe", "/c", "echo ptyhello & exit /b 3"], pty: new GuestPtySize(100, 30));
        var (stdout, last) = await RunToEnd(client, session, channel);

        Assert.Contains("ptyhello", stdout);
        Assert.Equal(BrokerGuestEventKind.Exit, last!.Kind);
        Assert.Equal(3, last.ExitCode);
        await client.GuestCloseAsync(session);
    }

    [Fact]
    public async Task AGuestStartWithANonexistentWorkingDirectoryIsRefusedAtStart()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("g"))).Id;
        var session = await client.GuestOpenAsync(vm);

        var missing = Path.Combine(Disks, "no-such-dir");
        var ex = await Assert.ThrowsAsync<BrokerException>(() => client.GuestStartAsync(session, ["cmd.exe", "/c", "echo x"], cwd: missing));
        Assert.Contains("working directory", ex.Message);

        await client.GuestCloseAsync(session);
    }

    [Fact]
    public async Task AGuestReadThatTimesOutIsNullNotAnError()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("g"))).Id;
        var session = await client.GuestOpenAsync(vm);
        var channel = await client.GuestStartAsync(session, ["cmd.exe", "/c", "ping -n 20 127.0.0.1 > nul"]);

        Assert.Null(await client.GuestReadAsync(session, channel, 50));
        await client.GuestKillAsync(session, channel);
        await client.GuestCloseAsync(session);
    }

    // ---- Error mapping ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task BrokerErrorsKeepTheirCodesAndMessages()
    {
        Start("\"read\"");
        var client = Client();

        var denied = await Assert.ThrowsAsync<BrokerException>(() => client.CreateVmAsync(new CreateVmRequest("x")));
        Assert.Equal(ErrorCode.PolicyDenied, denied.Code);
        Assert.Contains("provision", denied.Message);
        Assert.False(denied.IsApprovalRequired);
        Assert.Null(denied.ApprovalId);

        // The connection survives a refusal, and the same exception type is a HyperWardException for code written against the library.
        var missing = await Assert.ThrowsAsync<BrokerException>(() => client.GetVmSettingsAsync(Guid.NewGuid()));
        Assert.IsAssignableFrom<HyperWardException>(missing);
        Assert.Equal(ErrorCode.NotFound, missing.Code);
        Assert.Equal(1, client.IdleConnections);
    }

    [Fact]
    public async Task InvalidStateAndAlreadyExistsMap()
    {
        Start();
        var client = Client();
        var vm = (await client.CreateVmAsync(new CreateVmRequest("one"))).Id;
        await client.VmPowerAsync(vm, PowerAction.Start);
        Assert.Equal(ErrorCode.InvalidState, (await Assert.ThrowsAsync<BrokerException>(() => client.VmPowerAsync(vm, PowerAction.Start))).Code);
        Assert.Equal(ErrorCode.AlreadyExists, (await Assert.ThrowsAsync<BrokerException>(() => client.CreateVmAsync(new CreateVmRequest("one")))).Code);
        Assert.Equal(ErrorCode.InvalidArgument, (await Assert.ThrowsAsync<BrokerException>(() => client.DeleteVmAsync(vm, "wrong"))).Code);
    }

    [Fact]
    public async Task ApprovalRequiredCarriesTheIdAndTheAdminPipeApprovesAndDenies()
    {
        Start("\"read\",\"destructive\"", approval: "\"destructive\"");
        var client = Client();
        var vm = _backend.CreateVm(new CreateVmRequest("held")).Id;

        var held = await Assert.ThrowsAsync<BrokerException>(() => client.DeleteVmAsync(vm, "held"));
        Assert.Equal(ErrorCode.ApprovalRequired, held.Code);
        Assert.Equal(11, (int)held.Code);
        Assert.True(held.IsApprovalRequired);
        Assert.False(string.IsNullOrEmpty(held.ApprovalId));
        Assert.False(string.IsNullOrEmpty(held.ApprovalSummary));
        Assert.Contains(held.ApprovalId!, held.Message);
        Assert.Single(_backend.ListVms());

        await using var admin = await BrokerAdminClient.ConnectAsync(new BrokerClientOptions(_pipe));
        var pending = Assert.Single(await admin.PendingAsync());
        Assert.Equal(held.ApprovalId, pending.Id);
        Assert.Equal("delete_vm", pending.Op);
        Assert.Equal(MySid, pending.Sid);
        Assert.True(pending.SecondsLeft > 0);

        var decision = await admin.ApproveAsync(pending.Id);
        Assert.Equal("approved", decision.State);
        await client.DeleteVmAsync(vm, "held");
        Assert.Empty(_backend.ListVms());

        // A second held request can be denied, and then the identical request is held afresh rather than run.
        var other = _backend.CreateVm(new CreateVmRequest("denied")).Id;
        var again = await Assert.ThrowsAsync<BrokerException>(() => client.DeleteVmAsync(other, "denied"));
        Assert.Equal("denied", (await admin.DenyAsync(again.ApprovalId!)).State);
        Assert.Equal(ErrorCode.InvalidState, (await Assert.ThrowsAsync<BrokerException>(() => admin.ApproveAsync(again.ApprovalId!))).Code);
        Assert.Equal(ErrorCode.NotFound, (await Assert.ThrowsAsync<BrokerException>(() => admin.ApproveAsync("no-such-id"))).Code);
        Assert.Single(_backend.ListVms());
    }

    [Fact]
    public async Task TheAdminPipeDoesNotExistWithoutApprovalAndTheCallerPipeIgnoresAdminOps()
    {
        Start();
        var missing = await Assert.ThrowsAsync<BrokerException>(
            () => BrokerAdminClient.ConnectAsync(new BrokerClientOptions(_pipe, TimeSpan.FromMilliseconds(300))));
        Assert.Equal(ErrorCode.Disconnected, missing.Code);

        var ex = await Assert.ThrowsAsync<BrokerException>(
            () => Client().SendAsync(new JsonObject { ["op"] = "approve", ["id"] = "x" }));
        Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
    }

    [Fact]
    public async Task ConnectingToAPipeNobodyServesIsDisconnectedNotARawTimeout()
    {
        var ex = await Assert.ThrowsAsync<BrokerException>(
            () => BrokerClient.ConnectAsync(new BrokerClientOptions("hw-nobody-" + Guid.NewGuid().ToString("N"), TimeSpan.FromMilliseconds(200))));
        Assert.Equal(ErrorCode.Disconnected, ex.Code);
        Assert.Contains("No broker is listening", ex.Message);
    }

    // ---- Connections: pooling, serialization, no retry -------------------------------------------------------------------------

    [Fact]
    public async Task SequentialCallsReuseOneConnectionAndConcurrentCallsAreNotMixedUp()
    {
        Start();
        var client = Client();
        var vms = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            vms.Add((await client.CreateVmAsync(new CreateVmRequest("vm" + i))).Id);
        }

        Assert.Equal(1, client.IdleConnections);

        var results = await Task.WhenAll(vms.Select(async (id, i) =>
        {
            var settings = await client.GetVmSettingsAsync(id);
            return (settings.Name, i);
        }));
        Assert.All(results, r => Assert.Equal("vm" + r.i, r.Name));
        Assert.InRange(client.IdleConnections, 1, BrokerTransport.MaxIdle);
    }

    [Fact]
    public async Task ABrokerThatClosesMidCallIsDisconnectedAndTheCallIsNotRepeated()
    {
        var name = "hw-fake-" + Guid.NewGuid().ToString("N");
        var requests = 0;
        var accepted = 0;
        var server = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 10, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(_stop.Token);
                Interlocked.Increment(ref accepted);
                var buffer = new byte[4096];
                var n = await pipe.ReadAsync(buffer, _stop.Token);
                if (n > 0)
                {
                    Interlocked.Increment(ref requests);
                }

                // Close without a reply.
            }
        }, _stop.Token);
        _servers.Add(server);

        await using var client = new BrokerClient(new BrokerClientOptions(name, TimeSpan.FromSeconds(2)));
        var ex = await Assert.ThrowsAsync<BrokerException>(() => client.CreateCheckpointAsync(Guid.NewGuid(), "x"));
        Assert.Equal(ErrorCode.Disconnected, ex.Code);
        Assert.Equal(1, Volatile.Read(ref requests));
        Assert.Equal(0, client.IdleConnections);
    }

    [Fact]
    public async Task AReplyOverSeveralReadsAndAnIdleConnectionPastTheLimitAreHandled()
    {
        var name = "hw-fake-" + Guid.NewGuid().ToString("N");
        var accepted = 0;
        var big = new string('x', 200_000);
        var server = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 10, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(_stop.Token);
                Interlocked.Increment(ref accepted);
                _ = Task.Run(async () =>
                {
                    await using var p = pipe;
                    using var reader = new StreamReader(p, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                    while (await reader.ReadLineAsync() is not null)
                    {
                        var reply = new JsonObject { ["ok"] = true, ["result"] = new JsonObject { ["big"] = big } }.ToJsonString() + "\n";
                        await p.WriteAsync(Encoding.UTF8.GetBytes(reply));
                        await p.FlushAsync();
                    }
                });
            }
        }, _stop.Token);
        _servers.Add(server);

        long now = 0;
        using var transport = new BrokerTransport(name, TimeSpan.FromSeconds(2), () => Interlocked.Read(ref now));
        var first = await transport.SendAsync(new JsonObject { ["op"] = "x" }, default);
        Assert.Equal(200_000, ((string)first!["big"]!).Length);
        await transport.SendAsync(new JsonObject { ["op"] = "x" }, default);
        Assert.Equal(1, Volatile.Read(ref accepted));

        // Past the idle limit the pooled connection is dropped and a new one opened, as the Python client does.
        Interlocked.Add(ref now, (long)BrokerTransport.MaxIdleAge.TotalMilliseconds + 1000);
        await transport.SendAsync(new JsonObject { ["op"] = "x" }, default);
        Assert.Equal(2, Volatile.Read(ref accepted));
    }

    [Fact]
    public async Task ACancelledCallClosesItsConnection()
    {
        Start();
        var client = Client();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListVmsAsync(cancelled.Token));
        Assert.Equal(0, client.IdleConnections);
        Assert.Empty(await client.ListVmsAsync());
    }

    [Fact]
    public async Task TheClientOpensThePipeAtTheIdentificationLevel()
    {
        var name = "hw-ident-" + Guid.NewGuid().ToString("N");
        var level = -1;
        var server = Task.Run(async () =>
        {
            await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await pipe.WaitForConnectionAsync(_stop.Token);
            pipe.RunAsClient(() =>
            {
                using var token = WindowsIdentity.GetCurrent(true)!;
                var buffer = Marshal.AllocHGlobal(4);
                try
                {
                    if (GetTokenInformation(token.AccessToken.DangerousGetHandle(), 9, buffer, 4, out _))
                    {
                        level = Marshal.ReadInt32(buffer);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            });
        }, _stop.Token);
        _servers.Add(server);

        using var client = await BrokerClient.ConnectAsync(new BrokerClientOptions(name, TimeSpan.FromSeconds(2)));
        await Task.WhenAny(server, Task.Delay(5000));

        // SecurityIdentification is 1; SecurityImpersonation, which would let the server act as this user, is 2.
        Assert.Equal(1, level);
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

    private static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "hyperward.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir!.FullName, relative);
    }

    [Fact]
    public void TheClientLibraryDeclaresItselfAotCompatibleAndReferencesOnlyCore()
    {
        var project = File.ReadAllText(RepoFile(@"src\HyperWard.Broker.Client\HyperWard.Broker.Client.csproj"));
        Assert.Contains("<IsAotCompatible>true</IsAotCompatible>", project);
        var references = System.Text.RegularExpressions.Regex.Matches(project, "ProjectReference Include=\"([^\"]+)\"");
        Assert.Equal(["..\\HyperWard.Core\\HyperWard.Core.csproj"], references.Select(m => m.Groups[1].Value));
    }
}
