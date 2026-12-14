using System.Net;
using System.Net.Sockets;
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

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualTime : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

/// <summary>Guest operations through the broker, against the agent's real Session over loopback TCP (no VM involved).</summary>
public sealed class BrokerGuestTests : IAsyncLifetime
{
    private static readonly Guid VmA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid VmB = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly string MySid = WindowsIdentity.GetCurrent().User!.Value;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _pipe = "hw-guest-test-" + Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpListener> _listeners = [];
    private readonly ManualTime _time = new();
    private readonly List<Guid> _connected = [];
    private Task _server = Task.CompletedTask;
    private GuestSessionTable _table = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAny(_server, Task.Delay(2000));
        _table.Dispose();
        foreach (var l in _listeners)
        {
            l.Stop();
        }

        _stop.Dispose();
    }

    /// <summary>The connector the table uses in place of a Hyper-V socket: one agent Session per connection.</summary>
    private GuestClient Loopback(Guid vm, TimeSpan timeout)
    {
        lock (_connected)
        {
            _connected.Add(vm);
        }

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

    private void Start(string tiers, string? vms = null, TimeSpan? idle = null)
    {
        _table = new GuestSessionTable(Loopback, idle, _time);
        var json = $$"""{"callers":[{"sid":"{{MySid}}","tiers":[{{tiers}}]{{(vms is null ? "" : $$""","vms":["{{vms}}"]""")}}}]}""";
        var backend = new InMemoryBackend([new VmInfo(VmA, "vm-a", VmState.Running, 2, 512, 7)]);
        var server = new BrokerServer(_pipe, backend, BrokerConfig.Parse(json), null, _table);
        _server = Task.Run(() => server.RunAsync(_stop.Token));
    }

    private static JsonObject Req(string op, long? session = null, uint? channel = null, Action<JsonObject>? more = null)
    {
        var r = new JsonObject { ["op"] = op };
        if (session is { } s)
        {
            r["session"] = s;
        }

        if (channel is { } c)
        {
            r["channel"] = c;
        }

        more?.Invoke(r);
        return r;
    }

    private static long Open(BrokerClient client, Guid vm) =>
        (long)client.Send(Req("guest_open", more: r => r["vm"] = vm.ToString()))!["session"]!;

    private static uint StartProcess(BrokerClient client, long session, params string[] argv) =>
        (uint)client.Send(Req("guest_start", session, more: r => r["request"] = new JsonObject { ["argv"] = new JsonArray(argv.Select(a => (JsonNode)a).ToArray()) }))!["channel"]!;

    private static (string Out, int Exit) Collect(BrokerClient client, long session, uint channel)
    {
        var stdout = new StringBuilder();
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            JsonNode? ev;
            try
            {
                ev = client.Send(Req("guest_read", session, channel, r => r["timeout_ms"] = 1000));
            }
            catch (HyperWardException ex) when (ex.Code == ErrorCode.Timeout)
            {
                continue;
            }

            switch ((string)ev!["kind"]!)
            {
                case "stdout":
                    stdout.Append(Encoding.UTF8.GetString(Convert.FromBase64String((string)ev["data"]!)));
                    break;
                case "exit":
                    return (stdout.ToString(), (int)ev["exit_code"]!);
                case "error":
                    throw new GuestException((string)ev["message"]!);
            }
        }

        throw new TimeoutException("no exit");
    }

    [Fact]
    public void ARunGoesThroughTheBrokerFromOpenToClose()
    {
        Start("\"read\",\"guest-exec\"");
        using var client = BrokerClient.Connect(_pipe);
        var session = Open(client, VmA);
        Assert.Equal("hyperward-agent", (string?)client.Send(Req("guest_hello", session))!["agent"]);
        var channel = StartProcess(client, session, "cmd.exe", "/c", "echo hi & exit /b 4");
        var (output, exit) = Collect(client, session, channel);
        Assert.Equal(("hi", 4), (output.Trim(), exit));
        // After the exit event the channel is gone.
        Assert.Equal(ErrorCode.NotFound, Assert.ThrowsAny<HyperWardException>(() => client.Send(Req("guest_read", session, channel))).Code);
        client.Send(Req("guest_close", session));
        Assert.Equal(0, _table.Count);
        Assert.Equal(ErrorCode.NotFound, Assert.ThrowsAny<HyperWardException>(() => client.Send(Req("guest_hello", session))).Code);
    }

    [Fact]
    public void StdinAndKillWorkAndAnIdleReadTimesOut()
    {
        Start("\"read\",\"guest-exec\"");
        using var client = BrokerClient.Connect(_pipe);
        var session = Open(client, VmA);
        var channel = StartProcess(client, session, "findstr.exe", "x");
        // Nothing to read yet: the broker answers Timeout, which is not a failure of the session.
        Assert.Equal(ErrorCode.Timeout, Assert.ThrowsAny<HyperWardException>(() => client.Send(Req("guest_read", session, channel, r => r["timeout_ms"] = 50))).Code);
        client.Send(Req("guest_write", session, channel, r => r["data"] = Convert.ToBase64String("axb\r\nnope\r\n"u8)));
        client.Send(Req("guest_write", session, channel));
        Assert.Equal("axb", Collect(client, session, channel).Out.Trim());

        var sleeper = StartProcess(client, session, "cmd.exe", "/c", "ping -n 30 127.0.0.1 >nul");
        client.Send(Req("guest_kill", session, sleeper));
        Collect(client, session, sleeper);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Send(Req("guest_resize", session, sleeper, r => { r["cols"] = 0; r["rows"] = 5; }))).Code);
        client.Send(Req("guest_close", session));
    }

    [Fact]
    public void GuestExecIsCheckedOnTheVmBeforeAnythingConnects()
    {
        Start("\"read\",\"guest-exec\"", VmA.ToString());
        using var client = BrokerClient.Connect(_pipe);
        var denied = Assert.ThrowsAny<HyperWardException>(() => Open(client, VmB));
        Assert.Equal(ErrorCode.PolicyDenied, denied.Code);
        Assert.Empty(_connected);
        Assert.True(Open(client, VmA) > 0);
        Assert.Equal([VmA], _connected);
    }

    [Fact]
    public void ReadOnlyCallersCannotOpenAGuestSession()
    {
        Start("\"read\",\"operate\"");
        using var client = BrokerClient.Connect(_pipe);
        var denied = Assert.ThrowsAny<HyperWardException>(() => Open(client, VmA));
        Assert.Equal(ErrorCode.PolicyDenied, denied.Code);
        Assert.Contains("guest-exec", denied.Message);
        Assert.Empty(_connected);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.ThrowsAny<HyperWardException>(() => client.Send(Req("guest_open"))).Code);
    }

    [Fact]
    public void WhoamiReportsTheVmScope()
    {
        Start("\"read\"", VmA.ToString());
        using var client = BrokerClient.Connect(_pipe);
        Assert.Equal(VmA.ToString(), (string?)client.Call("whoami")!["vms"]!.AsArray()[0]);
    }

    [Fact]
    public void WhoamiNeedsNoTierSoAGuestOnlyCallerCanReadItsOwnPolicy()
    {
        Start("\"guest-exec\"");
        using var client = BrokerClient.Connect(_pipe);
        var who = client.Call("whoami")!;
        Assert.Equal("guest-exec", (string?)who["tiers"]!.AsArray()[0]);
        Assert.Null(who["vms"]);
        Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => client.Call("list_vms")).Code);
    }

    [Fact]
    public void ASessionIsTheOwnersAloneAndAnIdleOneExpires()
    {
        Start("\"read\",\"guest-exec\"", idle: TimeSpan.FromMinutes(10));
        var policy = Policy.Parse("read,guest-exec", null);
        var mine = _table.Open("S-1-owner-a", policy, VmA, Wait);
        // Another owner sees no such session, and cannot close it either.
        Assert.Equal(ErrorCode.NotFound, Assert.ThrowsAny<HyperWardException>(() => _table.Hello("S-1-owner-b", mine)).Code);
        _table.Close("S-1-owner-b", mine);
        Assert.Equal(1, _table.Count);

        _time.Advance(TimeSpan.FromMinutes(9));
        _ = _table.Hello("S-1-owner-a", mine); // a touch resets the clock
        _time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(0, _table.ExpireIdle());
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, _table.ExpireIdle());
        Assert.Equal(0, _table.Count);
        Assert.Equal(ErrorCode.NotFound, Assert.ThrowsAny<HyperWardException>(() => _table.Hello("S-1-owner-a", mine)).Code);
    }

    [Fact]
    public void ExpiryKillsTheProcessesOfAForgottenSession()
    {
        Start("\"read\",\"guest-exec\"", idle: TimeSpan.FromMinutes(5));
        var policy = Policy.Parse("read,guest-exec", null);
        var session = _table.Open("S-1-owner-a", policy, VmA, Wait);
        var channel = _table.Start("S-1-owner-a", policy, session, ["cmd.exe", "/c", "ping -n 60 127.0.0.1 >nul"], null, null);
        _time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(1, _table.ExpireIdle());
        // The connection to the agent was closed, so the agent kills the process: the table no longer knows the session.
        Assert.Equal(ErrorCode.NotFound, Assert.ThrowsAny<HyperWardException>(() => _table.Read("S-1-owner-a", session, channel, TimeSpan.Zero)).Code);
    }

    [Fact]
    public void AnOwnerIsRefusedPastTheSessionLimitNotEvicted()
    {
        Start("\"read\",\"guest-exec\"");
        var policy = Policy.Parse("read,guest-exec", null);
        var first = _table.Open("S-1-owner-a", policy, VmA, Wait);
        for (var i = 1; i < GuestSessionTable.MaxPerOwner; i++)
        {
            _table.Open("S-1-owner-a", policy, VmA, Wait);
        }

        Assert.Equal(ErrorCode.InvalidState, Assert.ThrowsAny<HyperWardException>(() => _table.Open("S-1-owner-a", policy, VmA, Wait)).Code);
        _ = _table.Hello("S-1-owner-a", first);
        // Another owner is not affected.
        _table.Open("S-1-owner-b", policy, VmA, Wait);
    }

    [Fact]
    public void StartingIsCheckedAgainWhenThePolicyHasBeenNarrowed()
    {
        Start("\"read\",\"guest-exec\"");
        var policy = Policy.Parse("read,guest-exec", null);
        var session = _table.Open("S-1-owner-a", policy, VmA, Wait);
        var narrowed = policy.Narrow([Tier.Read], null);
        Assert.Equal(ErrorCode.PolicyDenied, Assert.ThrowsAny<HyperWardException>(() => _table.Start("S-1-owner-a", narrowed, session, ["cmd.exe"], null, null)).Code);
    }
}
