using HyperWard.Guest;
using System.Net;
using System.Net.Sockets;
using HyperWard.Agent;

// hyperward-agent: runs inside a guest and serves the host over a Hyper-V socket.
//
//   hyperward-agent --hvsocket [service-guid]   listen for the VM's host (default service id below)
//   hyperward-agent --tcp-loopback [port]       tests only: 127.0.0.1, port 0 picks one
//
// Hyper-V sockets need no guest credentials: only the host partition can connect, and on the
// host only callers with Hyper-V rights can. The TCP mode has no authentication at all, which is
// why it binds loopback only and exists for the test suite.

const string DefaultServiceId = "91546693-5ed0-457d-a6fb-eb9646751e08";

var mode = args.Length > 0 ? args[0] : "--hvsocket";
Socket listener;
switch (mode)
{
    case "--hvsocket":
        var serviceId = Guid.Parse(args.Length > 1 ? args[1] : DefaultServiceId);
        // HV_GUID_PARENT, not the wildcard: inside a VM it accepts only the VM's own host.
        // "wildcard" exists to exercise the socket path on a host through HV_GUID_LOOPBACK.
        var partition = args.Length > 2 && args[2] == "wildcard" ? HvSocketEndPoint.Wildcard : HvSocketEndPoint.Parent;
        listener = await ListenHvSocketAsync(new HvSocketEndPoint(partition, serviceId));
        break;
    case "--tcp-loopback":
        var port = args.Length > 1 ? int.Parse(args[1]) : 0;
        listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
        listener.Listen(8);
        break;
    default:
        Console.Error.WriteLine("usage: hyperward-agent --hvsocket [service-guid] | --tcp-loopback [port]");
        return 2;
}

// Tests read this line to find the port.
Console.WriteLine($"LISTENING {listener.LocalEndPoint}");
Console.Out.Flush();

while (true)
{
    var connection = await listener.AcceptAsync();
    _ = Task.Run(async () =>
    {
        using (connection)
        await using (var stream = new NetworkStream(connection, ownsSocket: false))
        {
            Log($"connected: {connection.RemoteEndPoint}");
            await new Session(stream, Log).RunAsync();
            Log("disconnected");
        }
    });
}

// At boot the agent can start before the VM bus transport is ready, so keep trying for a while.
static async Task<Socket> ListenHvSocketAsync(HvSocketEndPoint endPoint)
{
    var deadline = DateTime.UtcNow.AddMinutes(5);
    while (true)
    {
        var socket = new Socket(HvSocketEndPoint.HyperV, SocketType.Stream, HvSocketEndPoint.RawProtocol);
        try
        {
            socket.Bind(endPoint);
            socket.Listen(8);
            return socket;
        }
        catch (SocketException ex) when (DateTime.UtcNow < deadline)
        {
            socket.Dispose();
            Log($"listen on {endPoint} failed ({ex.SocketErrorCode}); retrying");
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }
}

static void Log(string message) => Console.Error.WriteLine($"{DateTime.UtcNow:O} {message}");
