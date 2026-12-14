using System.IO.Pipes;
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

/// <summary>Tests added by the mutation sweep (docs/mutation-sweep.md) that need a real pipe connection, plus session-table tests that need a clock.</summary>
public sealed class SweepPipeTests : IAsyncLifetime
{
    private static readonly string MySid = WindowsIdentity.GetCurrent().User!.Value;

    private readonly string _pipe = "hw-sweep-" + Guid.NewGuid().ToString("N");
    private readonly string _dir = TestTemp.NewPath("hw-sweeppipe");
    private readonly List<string> _audit = [];
    private readonly CancellationTokenSource _stop = new();
    private Task _server = Task.CompletedTask;
    private AuditLog? _log;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAny(_server, Task.Delay(2000));
        _log?.Dispose();
        _stop.Dispose();
        try
        {
            TestTemp.Delete(_dir);
        }
        catch (IOException)
        {
        }
    }

    private string LogPath => Path.Combine(_dir, "audit.jsonl");

    private void Start(string callersJson, bool withLog = false)
    {
        _log = withLog ? new AuditLog(LogPath) : null;
        var server = new BrokerServer(_pipe, new InMemoryBackend([]), BrokerConfig.Parse(callersJson), l => { lock (_audit) { _audit.Add(l); } }, auditLog: _log);
        _server = Task.Run(() => server.RunAsync(_stop.Token));
    }

    private static string Entry(string sid) => $$"""{"sid":"{{sid}}","tiers":["read"]}""";

    [Fact]
    public void ACallerMatchingExactlyTwoEntriesIsWarnedAboutAndOneEntryIsNot()
    {
        // Everyone (S-1-1-0) is in every token, so this caller matches both entries.
        Start($$"""{"callers":[{{Entry(MySid)}},{{Entry("S-1-1-0")}}]}""");
        using (var client = BrokerClient.Connect(_pipe))
        {
            client.Call("whoami");
        }

        Assert.Contains(_audit.ToArray(), l => l.Contains("WARNING") && l.Contains("matches 2 config entries"));
    }

    [Fact]
    public void ACallerMatchingOneEntryIsNotWarned()
    {
        Start($$"""{"callers":[{{Entry(MySid)}}]}""");
        using (var client = BrokerClient.Connect(_pipe))
        {
            client.Call("whoami");
        }

        Assert.DoesNotContain(_audit.ToArray(), l => l.Contains("WARNING"));
    }

    [Fact]
    public async Task ACallerNotInTheConfigGetsAConnectRecordAndItsConnectionIsClosedAfterTheRefusal()
    {
        Start($$"""{"callers":[{{Entry("S-1-5-21-1-2-3-4242")}}]}""", withLog: true);
        await using var client = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        await client.WriteAsync(Encoding.UTF8.GetBytes("{\"op\":\"list_vms\"}\n"));
        var buffer = new byte[4096];
        var read = await client.ReadAsync(buffer);
        var reply = JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, read))!;
        Assert.Equal((int)ErrorCode.PolicyDenied, (int)reply["code"]!);
        // The server hangs up: the next read sees the end of the stream, not a wait for another request.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await client.ReadAsync(buffer, timeout.Token));

        using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        var record = JsonNode.Parse(reader.ReadLine()!)!;
        Assert.Equal("connect", (string)record["op"]!);
        Assert.Equal((int)ErrorCode.PolicyDenied, (int)record["code"]!);
    }

    [Fact]
    public async Task ARequestLineOverSixtyFourKibIsNotAnsweredAndTheConnectionEnds()
    {
        Start($$"""{"callers":[{{Entry(MySid)}}]}""");
        await using var client = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        await client.WriteAsync(Encoding.UTF8.GetBytes(new string('a', BrokerServer.MaxRequestChars + 10) + "\n"));
        var buffer = new byte[4096];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int read;
        try
        {
            read = await client.ReadAsync(buffer, timeout.Token);
        }
        catch (IOException)
        {
            read = 0;
        }

        Assert.Equal(0, read);
    }

    // ---- GuestSessionTable ----------------------------------------------------------------------------------------------

    private static readonly Guid Vm = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Policy GuestExec = Policy.Parse("read,guest-exec", null);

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
        return GuestClient.FromStream(tcp.GetStream(), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ExpiredSessionsAreSweptBeforeAnOpenIsRefusedForBeingFull()
    {
        var time = new ManualTime();
        using var table = new GuestSessionTable((_, _) => Loopback(), TimeSpan.FromMinutes(10), time);
        for (var i = 0; i < GuestSessionTable.MaxPerOwner; i++)
        {
            table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        }

        Assert.Equal(ErrorCode.InvalidState, Assert.ThrowsAny<HyperWardException>(() => table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5))).Code);
        time.Advance(TimeSpan.FromMinutes(11));
        table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        Assert.Equal(1, table.Count);
    }

    [Fact]
    public void ClosingOrExpiringASessionDisposesItsConnection()
    {
        var time = new ManualTime();
        var clients = new List<GuestClient>();
        using var table = new GuestSessionTable((_, _) =>
        {
            var client = Loopback();
            clients.Add(client);
            return client;
        }, TimeSpan.FromMinutes(10), time);
        var closed = table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        var expired = table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        table.Close("owner", closed);
        Assert.True(clients[0].IsClosed);
        Assert.False(clients[1].IsClosed);
        time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(1, table.ExpireIdle());
        Assert.True(clients[1].IsClosed);
        Assert.NotEqual(closed, expired);
    }

    [Fact]
    public void AnotherOwnersCloseIsIgnored()
    {
        using var table = new GuestSessionTable((_, _) => Loopback());
        var session = table.Open("owner", GuestExec, Vm, TimeSpan.FromSeconds(5));
        table.Close("intruder", session);
        Assert.Equal(1, table.Count);
        table.Close("owner", session);
        Assert.Equal(0, table.Count);
    }
}
