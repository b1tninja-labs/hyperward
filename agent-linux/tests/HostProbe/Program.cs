// Connects the repository's real GuestClient.ConnectHyperV (Windows host) to the Linux agent in WSL2 and runs `uname`.
// usage: HostProbe <vm-id> <vsock-port>     (the agent must run with --hello-version 1: GuestClient accepts only version 1,
// and a v1 Start carries Args as a Windows command line, so only a command without arguments works against this agent)
using HyperWard.Guest;

var vmId = Guid.Parse(args[0]);
var port = uint.Parse(args[1]);
var service = new Guid($"{port:x8}-facb-11e6-bd58-64006a7986d3");
Console.WriteLine($"connecting to {vmId} service {service}");
using var client = GuestClient.ConnectHyperV(vmId, TimeSpan.FromSeconds(8), service);
Console.WriteLine($"hello: agent={client.Hello.Agent} version={client.Hello.Version} os={client.Hello.Os}");
var channel = client.Start(["uname"]);
Console.WriteLine($"started pid {channel.Pid}");
while (channel.Read(TimeSpan.FromSeconds(5)) is { } ev)
{
    Console.WriteLine($"{ev.Kind}: {System.Text.Encoding.UTF8.GetString(ev.Data).TrimEnd()} {ev.ExitCode} {ev.Message}");
    if (ev.Kind is GuestEventKind.Exit or GuestEventKind.Error)
    {
        break;
    }
}
